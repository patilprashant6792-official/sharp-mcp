using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using MCP.Core.Exceptions;
using Microsoft.Extensions.Logging;
using NuGet.Common;
using NuGet.Configuration;
using NuGet.Frameworks;
using NuGet.Packaging;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;
using NuGet.Versioning;
using NuGetExplorer.Extensions;

namespace NuGetExplorer.Services;

public class NuGetPackageLoader : INuGetPackageLoader
{
    private readonly IPackageMetadataCache _cache;
    private readonly INuGetXmlDocCache _xmlDocCache;
    private readonly ILogger<NuGetPackageLoader> _logger;
    private readonly string _packageCacheDirectory;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _semaphores = new();
    private readonly SourceRepository _repository;
    private readonly SourceCacheContext _sourceCacheContext;

    private static readonly HashSet<string> ExcludedMethods = new()
    {
        "GetHashCode", "ToString", "Equals", "GetType", "Finalize", "MemberwiseClone"
    };

    // Microsoft.AspNetCore.App ships as a separate shared framework from Microsoft.NETCore.App —
    // it is never restored as a NuGet dependency (consuming projects reference it via
    // <FrameworkReference>, not <PackageReference>) and RuntimeEnvironment.GetRuntimeDirectory()
    // only points at the NETCore.App shared folder. Without these paths, MetadataLoadContext
    // cannot resolve any parameter/return type that touches ASP.NET Core (IEndpointRouteBuilder,
    // IServiceCollection, IHostApplicationBuilder, etc.), which throws mid-reflection and — because
    // the catch in ExtractMetadata wraps the whole member-extraction block — silently drops
    // Methods/Properties/Fields/Events/Constructors for the *entire type*, not just the offending
    // member. This is most visible on hosting/DI extension-method classes, since those are almost
    // always the first thing in a package's API to reference ASP.NET Core builder types.
    // Lazy + cached process-wide: the shared-framework directory never changes at runtime, and
    // Directory.GetFiles over it is not free to repeat per package load.
    private static readonly Lazy<IReadOnlyList<string>> AspNetCoreSharedFrameworkAssemblies = new(() =>
    {
        try
        {
            var netCoreAppDir = RuntimeEnvironment.GetRuntimeDirectory()
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            // netCoreAppDir looks like ".../shared/Microsoft.NETCore.App/10.0.1" — the shared
            // framework root is two levels up.
            var sharedRoot = Directory.GetParent(netCoreAppDir)?.Parent?.FullName;
            if (sharedRoot == null || !Directory.Exists(sharedRoot))
            {
                return Array.Empty<string>();
            }

            var aspNetCoreAppRoot = Path.Combine(sharedRoot, "Microsoft.AspNetCore.App");
            if (!Directory.Exists(aspNetCoreAppRoot))
            {
                return Array.Empty<string>();
            }

            // Multiple side-by-side versions can be installed; take the highest so we resolve
            // against the newest available surface. Pre-release suffixes (e.g. "10.0.0-rc.1") are
            // stripped before parsing since Version.TryParse rejects them outright.
            var latestVersionDir = Directory.GetDirectories(aspNetCoreAppRoot)
                .Select(d => new DirectoryInfo(d).Name)
                .Select(name => new
                {
                    Name = name,
                    Parsed = Version.TryParse(name.Split('-', 2)[0], out var v) ? v : null
                })
                .Where(x => x.Parsed != null)
                .OrderByDescending(x => x.Parsed)
                .Select(x => x.Name)
                .FirstOrDefault();

            if (latestVersionDir == null)
            {
                return Array.Empty<string>();
            }

            return Directory.GetFiles(Path.Combine(aspNetCoreAppRoot, latestVersionDir), "*.dll");
        }
        catch (Exception)
        {
            // Best-effort only. A host without ASP.NET Core installed (e.g. a trimmed worker
            // deployment) simply gets no shared-framework paths — packages that don't touch
            // ASP.NET Core types are completely unaffected, and packages that do fall back to
            // the pre-existing (broken) behavior rather than crashing package loading entirely.
            return Array.Empty<string>();
        }
    });

    private static readonly string[] FrameworkFallbackOrder = new[]
    {
        "net10.0", "net9.0", "net8.0", "net6.0",
        "netstandard2.1", "netstandard2.0", "netstandard1.6"
    };

    public NuGetPackageLoader(
        IPackageMetadataCache cache,
        INuGetXmlDocCache xmlDocCache,
        ILogger<NuGetPackageLoader> logger,
        string? packageCacheDirectory = null)
    {
        _cache       = cache       ?? throw new ArgumentNullException(nameof(cache));
        _xmlDocCache = xmlDocCache ?? throw new ArgumentNullException(nameof(xmlDocCache));
        _logger      = logger      ?? throw new ArgumentNullException(nameof(logger));

        _packageCacheDirectory = packageCacheDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".nuget", "packages");

        try
        {
            Directory.CreateDirectory(_packageCacheDirectory);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create package cache directory: {Directory}", _packageCacheDirectory);
            throw;
        }

        var packageSource = new PackageSource("https://api.nuget.org/v3/index.json");
        _repository = Repository.Factory.GetCoreV3(packageSource);
        _sourceCacheContext = new SourceCacheContext();
    }

    public async Task<PackageMetadata> LoadPackageMetadata(
        string packageId,
        string? version = null,
        string? targetFramework = null,
        bool includePrerelease = false,
        CancellationToken cancellationToken = default,
        bool forceRefresh = false,
        IReadOnlyList<string>? additionalPackageIds = null)
    {
        if (string.IsNullOrWhiteSpace(packageId))
        {
            throw new ArgumentException("Package ID cannot be null or empty", nameof(packageId));
        }

        var cacheKey = BuildCacheKey(packageId, version, targetFramework, additionalPackageIds);

        // forceRefresh (threaded from nuget_outline's refresh=true) must bypass the metadata
        // cache entirely, not just the downstream symbol index — otherwise refresh=true silently
        // rebuilds the symbol index from the *same stale* reflection output, masking any fix to
        // the extraction logic itself (e.g. assembly resolver paths) until the entry happens to
        // expire on its own.
        //
        // LoadAndCache() below always overwrites the key it resolves against, so skipping the read
        // short-circuits is enough for THAT key. It is not enough for the "latest" alias: when a
        // caller pins an exact version and forces a refresh, LoadAndCache only ever (re)writes the
        // pinned-version key — it has no way to know whether that pinned version happens to also be
        // "latest", so it correctly leaves the alias alone. If a stale "latest" alias exists from an
        // earlier, different resolution, it would otherwise keep serving old data to every future
        // unpinned call indefinitely. Evicting (not overwriting) the alias here is the only safe
        // fix — overwriting it with the pinned version's data would be actively wrong whenever that
        // pinned version is not actually the latest. Eviction just forces the next unpinned call to
        // re-resolve and repopulate both keys correctly.
        if (forceRefresh && !string.IsNullOrWhiteSpace(version))
        {
            var latestAliasKey = BuildCacheKey(packageId, null, targetFramework);
            if (!string.Equals(latestAliasKey, cacheKey, StringComparison.Ordinal))
            {
                await _cache.RemoveAsync(latestAliasKey);
            }
        }

        if (!forceRefresh)
        {
            var cached = await _cache.TryGetAsync(cacheKey);
            if (cached != null)
            {
                return cached;
            }
        }

        var semaphore = GetOrCreateSemaphore(cacheKey);

        try
        {
            await semaphore.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Operation cancelled while waiting for semaphore for package: {PackageId}", packageId);
            throw;
        }

        try
        {
            if (!forceRefresh)
            {
                var cached = await _cache.TryGetAsync(cacheKey);
                if (cached != null)
                {
                    return cached;
                }
            }

            var metadata = await LoadAndCache(packageId, version, targetFramework, includePrerelease, cancellationToken, additionalPackageIds);
            return metadata;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load package metadata: {PackageId}@{Version}", packageId, version ?? "latest");
            throw;
        }
        finally
        {
            semaphore.Release();

            // Evict the semaphore once the cache entry exists — it will never be needed again
            // for this key. TryRemove is atomic; a racing GetOrAdd will create a fresh one.
            if (await _cache.TryGetAsync(cacheKey) != null)
            {
                if (_semaphores.TryRemove(cacheKey, out var evicted))
                    evicted.Dispose();
            }
        }
    }

    private async Task<PackageMetadata> LoadAndCache(
        string packageId,
        string? version,
        string? targetFramework,
        bool includePrerelease,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? additionalPackageIds = null)
    {
        NuGetVersion resolvedVersion;

        try
        {
            resolvedVersion = await ResolveVersion(packageId, version, includePrerelease, cancellationToken);
            _logger.LogInformation("Resolved package version: {PackageId}@{Version}", packageId, resolvedVersion);
        }
        catch (NuGetServiceException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to resolve version for package: {PackageId}", packageId);
            // A version/package that simply doesn't exist on the feed is a permanent, non-retryable
            // condition — surface it as NuGetServiceException so TryEnsureIndexedAsync's classifier
            // reports "Could not resolve" (accurate) instead of the generic "failed unexpectedly"
            // (which reads as transient and invites a pointless refresh/retry loop).
            //
            // Preserve ex.Message rather than composing a new one: ResolveVersion's own "No versions
            // found for package 'X'" (bad/unknown package id, version omitted) and a NuGetVersion
            // parse failure (malformed version string) are both already clearer and more specific
            // than anything genericized around the outer `version` parameter — which is empty/null
            // in the bad-package-id case and would otherwise render as the confusing "No version ''
            // found" instead of the accurate underlying message.
            var versionHint = string.IsNullOrWhiteSpace(version)
                ? string.Empty
                : " Verify the version on nuget.org, or omit `version` to resolve latest stable.";
            throw new NuGetServiceException($"{ex.Message}{versionHint}", ex, packageId, version);
        }

        string packagePath;

        try
        {
            packagePath = await DownloadPackage(packageId, resolvedVersion, cancellationToken);
        }
        catch (NuGetServiceException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to download package: {PackageId}@{Version}", packageId, resolvedVersion);
            // A pinned version that resolves syntactically (ResolveVersion never checks existence for
            // an explicit version — it only parses the string) but was never actually published shows
            // up here, not in ResolveVersion. NuGet.Protocol's CopyNupkgToStreamAsync returning false
            // for a nonexistent version and a genuine network/feed outage both surface as generic
            // exceptions from the same call site, so we can't perfectly distinguish them — but calling
            // out the "pinned version may not exist" possibility explicitly, alongside the feed-outage
            // possibility, is strictly more actionable than either message alone.
            throw new PackageDownloadException(
                $"Failed to download '{packageId}@{resolvedVersion}'. Either this exact version was never " +
                "published to the configured feed (check the version list on nuget.org — a .csproj can end up " +
                "pinned to a version that was skipped or never released), or the feed is temporarily unreachable.",
                packageId, resolvedVersion.ToString(), ex);
        }

        var framework = targetFramework ?? "net10.0";

        List<string> dependencyPaths;
        try
        {
            dependencyPaths = await DownloadDependencies(packagePath, resolvedVersion, framework, cancellationToken);
            _logger.LogInformation("Downloaded {Count} dependency packages for {PackageId}@{Version}",
                dependencyPaths.Count, packageId, resolvedVersion);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to download dependencies for package: {PackageId}@{Version}",
                packageId, resolvedVersion);
            dependencyPaths = new List<string>();
        }

        List<string> assemblies;
        try
        {
            assemblies = ExtractAssemblies(packagePath, framework);
            _logger.LogInformation("Found {Count} assemblies for {PackageId}@{Version}",
                assemblies.Count, packageId, resolvedVersion);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to extract assemblies from package: {PackageId}@{Version}",
                packageId, resolvedVersion);
            throw new InvalidOperationException($"Failed to extract assemblies from package '{packageId}@{resolvedVersion}'", ex);
        }

        var allDependencyAssemblies = new List<string>();
        foreach (var depPath in dependencyPaths)
        {
            try
            {
                var depAssemblies = ExtractAssemblies(depPath, framework);
                allDependencyAssemblies.AddRange(depAssemblies);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to extract assemblies from dependency: {DependencyPath}", depPath);
            }
        }

        // Agent-named transitive dependencies (from a previous MissingSiblingAssembliesException).
        // Deliberately NOT recursive — we download exactly the packages named, one level, same as
        // the primary DownloadDependencies pass. If one of THESE also has an unresolved sibling, the
        // extraction loop below surfaces a fresh MissingSiblingAssembliesException naming it, and the
        // caller adds it too. This keeps every download bounded and driven by an actual observed
        // failure instead of speculatively pulling a whole transitive graph up front.
        if (additionalPackageIds is { Count: > 0 })
        {
            foreach (var extraId in additionalPackageIds.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var extraVersion = await ResolveVersion(extraId, null, includePrerelease, cancellationToken);
                    var extraPath = await DownloadPackage(extraId, extraVersion, cancellationToken);
                    var extraAssemblies = ExtractAssemblies(extraPath, framework);
                    allDependencyAssemblies.AddRange(extraAssemblies);
                    _logger.LogInformation("Loaded {Count} assemblies from additionalPackageIds entry {PackageId}@{Version}",
                        extraAssemblies.Count, extraId, extraVersion);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to load additionalPackageIds entry: {PackageId}", extraId);
                }
            }
        }

        _logger.LogInformation("Loaded {Count} dependency assemblies for resolution", allDependencyAssemblies.Count);

        var metadata = new PackageMetadata { ResolvedVersion = resolvedVersion.ToString() };
        var missingAssemblyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var assemblyPath in assemblies)
        {
            try
            {
                // Pass ALL sibling assemblies from the same package as additional
                // resolver paths. Without this, Anthropic.dll can't resolve types
                // from Anthropic.Core.dll (same package, separate DLL), causing
                // every property whose type lives in the sibling DLL to be silently
                // skipped — resulting in 0 properties on all model types.
                var siblingAssemblies = assemblies
                    .Where(a => a != assemblyPath)
                    .Concat(allDependencyAssemblies)
                    .ToList();
                var assemblyMetadata = ExtractMetadata(assemblyPath, siblingAssemblies);

                foreach (var ns in assemblyMetadata.Keys)
                {
                    if (!metadata.Namespaces.Contains(ns))
                    {
                        metadata.Namespaces.Add(ns);
                    }

                    if (!metadata.MetadataByNamespace.ContainsKey(ns))
                    {
                        metadata.MetadataByNamespace[ns] = new NamespaceMetadata();
                    }

                    metadata.MetadataByNamespace[ns].Types.AddRange(assemblyMetadata[ns].Types);
                }
            }
            catch (MissingSiblingAssembliesException ex)
            {
                _logger.LogWarning(ex, "Assembly {AssemblyPath} has unresolved siblings: {Missing}",
                    assemblyPath, string.Join(", ", ex.MissingAssemblyNames));
                foreach (var name in ex.MissingAssemblyNames) missingAssemblyNames.Add(name);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to extract metadata from assembly: {AssemblyPath}", assemblyPath);
            }
        }

        // A resolved package with assemblies but zero extracted types is not a legitimately empty
        // package — every real case we've seen is total MetadataLoadContext resolution failure
        // (see MissingSiblingAssembliesException above) silently swallowed into a clean-looking
        // empty result. Refuse to cache/return that as success; throw with the specific missing
        // assemblies so the caller can retry with additionalPackageIds instead of getting a
        // trustworthy-looking "0 types" outline for a package that actually has hundreds.
        if (assemblies.Count > 0 && metadata.Namespaces.Count == 0 && missingAssemblyNames.Count > 0)
        {
            throw new MissingSiblingAssembliesException(packageId, resolvedVersion.ToString(), missingAssemblyNames.ToList());
        }

        // Parse XML docs from the extracted package directory and cache them
        // before CleanupPackage() deletes the files — zero extra network cost.
        try
        {
            var docMap = _xmlDocCache.ParseFromPackagePath(packagePath);
            if (docMap.Count > 0)
            {
                // Always store under the resolved version (e.g. "2.2.0")
                _xmlDocCache.Set(packageId, resolvedVersion.ToString(), docMap);
                // Also store under "latest" alias when caller did not pin a version,
                // so the tool can find it with version=null -> probes "latest".
                if (string.IsNullOrEmpty(version))
                    _xmlDocCache.Set(packageId, "latest", docMap);
            }
            else
                _logger.LogDebug("No XML doc file found in package: {PackageId}@{Version}", packageId, resolvedVersion);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse/cache XML docs for {PackageId}@{Version}", packageId, resolvedVersion);
        }

        var cacheKey = BuildCacheKey(packageId, resolvedVersion.ToString(), targetFramework, additionalPackageIds);
        await _cache.SetAsync(cacheKey, metadata);

        // When the caller did not pin a version, also store under the "latest" key
        // (e.g. "Tomlyn@latest@net10.0") so the next version=null call hits the cache
        // instead of triggering a full re-download + reflection cycle every time.
        // Skipped when additionalPackageIds was used: the bare "latest" alias must only ever
        // serve metadata extracted from the package's own declared (1-level) dependencies, never
        // a widened-resolver result — otherwise a plain nuget_outline(packageId) call could
        // silently start returning data that depended on extra assemblies it never asked for.
        if (string.IsNullOrEmpty(version) && additionalPackageIds is not { Count: > 0 })
        {
            var latestKey = BuildCacheKey(packageId, null, targetFramework);
            await _cache.SetAsync(latestKey, metadata);
            _logger.LogDebug("Stored metadata under \"latest\" alias: {Key}", latestKey);
        }

        // Clean up downloaded packages after metadata is cached
        try
        {
            CleanupPackage(packagePath, packageId, resolvedVersion);

            foreach (var depPath in dependencyPaths)
            {
                var depInfo = new DirectoryInfo(depPath);
                var depId = depInfo.Parent?.Name ?? "unknown";
                var depVersion = depInfo.Name;
                CleanupPackage(depPath, depId, new NuGetVersion(depVersion));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to cleanup packages after caching metadata for: {PackageId}@{Version}",
                packageId, resolvedVersion);
        }

        return metadata;
    }

    private void CleanupPackage(string packagePath, string packageId, NuGetVersion version)
    {
        if (!Directory.Exists(packagePath))
        {
            return;
        }

        try
        {
            Directory.Delete(packagePath, recursive: true);
            _logger.LogDebug("Deleted package directory after caching: {PackageId}@{Version}", packageId, version);

            // Clean up parent directory if empty
            var parentDir = Directory.GetParent(packagePath);
            if (parentDir != null && parentDir.Exists && !parentDir.EnumerateFileSystemInfos().Any())
            {
                parentDir.Delete();
                _logger.LogDebug("Deleted empty parent directory: {Directory}", parentDir.FullName);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete package directory: {PackagePath}", packagePath);
        }
    }

    // Reads the .nuspec that DownloadPackage already extracted to disk — zero extra network cost.
    private async Task<List<string>> DownloadDependencies(
        string packagePath,
        NuGetVersion version,
        string targetFramework,
        CancellationToken cancellationToken)
    {
        var dependencyPaths = new List<string>();

        try
        {
            // The .nuspec is always extracted alongside the .dll files by DownloadPackage.
            var nuspecFile = Directory.GetFiles(packagePath, "*.nuspec", SearchOption.TopDirectoryOnly)
                .FirstOrDefault();

            if (nuspecFile == null)
            {
                _logger.LogWarning("No .nuspec found in extracted package path: {PackagePath}", packagePath);
                return dependencyPaths;
            }

            NuspecReader nuspecReader;
            await using (var nuspecStream = File.OpenRead(nuspecFile))
            {
                nuspecReader = new NuspecReader(nuspecStream);
            }

            NuGetFramework nugetFramework;
            try
            {
                nugetFramework = NuGetFramework.Parse(targetFramework);
            }
            catch
            {
                nugetFramework = NuGetFramework.Parse("net10.0");
            }

            var dependencyGroups = nuspecReader.GetDependencyGroups().ToList();

            var reducer = new FrameworkReducer();
            var nearest = reducer.GetNearest(nugetFramework, dependencyGroups.Select(g => g.TargetFramework));

            var matchingGroup = dependencyGroups.FirstOrDefault(g => g.TargetFramework == nearest);

            if (matchingGroup == null)
            {
                _logger.LogDebug("No matching dependency group found for framework: {Framework}", targetFramework);
                return dependencyPaths;
            }

            foreach (var dependency in matchingGroup.Packages)
            {
                try
                {
                    var depVersion = await ResolveVersion(dependency.Id, dependency.VersionRange?.MinVersion?.ToString(), false, cancellationToken);
                    var depPath = await DownloadPackage(dependency.Id, depVersion, cancellationToken);
                    dependencyPaths.Add(depPath);

                    _logger.LogDebug("Downloaded dependency: {DependencyId}@{Version}", dependency.Id, depVersion);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to download dependency: {DependencyId}", dependency.Id);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to analyze dependencies from package path: {PackagePath}", packagePath);
        }

        return dependencyPaths;
    }

    /// <summary>
    /// Resolves the simple assembly name (e.g. "Azure.Storage.Common") a FileNotFoundException was
    /// thrown for, tolerating the two shapes actually observed from MetadataLoadContext:
    /// (1) ex.FileName populated with the assembly display name ("Azure.Storage.Common, Version=..."),
    /// or (2) ex.FileName null/empty with the display name only present inside ex.Message, quoted
    /// ("Could not load file or assembly 'Azure.Storage.Common, Version=...'."). Returns null only if
    /// neither source yields anything parseable, so callers can fall back to a logged-diagnostics message
    /// instead of a silent, useless "unknown".
    /// </summary>
    private static string? ExtractMissingAssemblySimpleName(FileNotFoundException ex)
    {
        var candidate = ex.FileName;

        if (string.IsNullOrWhiteSpace(candidate))
        {
            var match = System.Text.RegularExpressions.Regex.Match(ex.Message ?? string.Empty, "'([^']+)'");
            if (match.Success) candidate = match.Groups[1].Value;
        }

        if (string.IsNullOrWhiteSpace(candidate)) return null;

        try
        {
            return new AssemblyName(candidate).Name ?? candidate;
        }
        catch
        {
            // Not a parseable assembly display name (e.g. it was a bare file path) — strip a
            // trailing ".dll" if present and use it as-is rather than discarding the only lead we have.
            var simple = Path.GetFileNameWithoutExtension(candidate);
            return string.IsNullOrWhiteSpace(simple) ? candidate : simple;
        }
    }

    private Dictionary<string, NamespaceMetadata> ExtractMetadata(string assemblyPath, List<string> dependencyAssemblies)
    {
        var result = new Dictionary<string, NamespaceMetadata>();

        if (!File.Exists(assemblyPath))
        {
            _logger.LogWarning("Assembly file not found: {AssemblyPath}", assemblyPath);
            return result;
        }

        var runtimeAssemblies = Directory.GetFiles(
            RuntimeEnvironment.GetRuntimeDirectory(),
            "*.dll");

        // Priority order matters: the assembly under inspection and its actual NuGet dependencies
        // must win over generic runtime/shared-framework fallbacks if a name collides. Dedup is by
        // assembly file name (not full path) — PathAssemblyResolver throws at construction time if
        // two different paths share a simple name, so a naive path-level Distinct() is not enough
        // once ASP.NET Core shared-framework paths are added to the mix.
        var resolverPaths = new List<string>(dependencyAssemblies.Count + runtimeAssemblies.Length + 8)
        {
            assemblyPath
        };
        resolverPaths.AddRange(dependencyAssemblies);
        resolverPaths.AddRange(runtimeAssemblies);
        resolverPaths.AddRange(AspNetCoreSharedFrameworkAssemblies.Value);

        resolverPaths = resolverPaths
            .GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        var resolver = new PathAssemblyResolver(resolverPaths);

        MetadataLoadContext? mlc = null;

        try
        {
            mlc = new MetadataLoadContext(resolver);
            var assembly = mlc.LoadFromAssemblyPath(assemblyPath);

            foreach (var type in assembly.GetTypes())
            {
                if ((!type.IsPublic && !type.IsNestedPublic) || string.IsNullOrEmpty(type.Namespace))
                {
                    continue;
                }

                var ns = type.Namespace;

                if (!result.ContainsKey(ns))
                {
                    result[ns] = new NamespaceMetadata();
                }

                var typeMetadata = new TypeMetadata
                {
                    Namespace = ns,
                    // Route through SimplifyTypeName so a generic type definition's own name
                    // (e.g. reflection's raw "SyntaxList`1") renders as "SyntaxList<T>" instead
                    // of leaking the CLR arity suffix into every symbol built from this type —
                    // the Fqn, card, and search tokens all derive from TypeName.
                    TypeName = type.IsNested
                        ? $"{type.DeclaringType!.Name.SimplifyTypeName()}.{type.Name.SimplifyTypeName()}"
                        : type.Name.SimplifyTypeName(),
                    Kind = GetTypeKind(type)
                };

                try
                {
                    typeMetadata.Methods = type.GetMethods(
                        BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                        .Where(m => !ExcludedMethods.Contains(m.Name) && !m.IsSpecialName)
                        .Select(m => new MethodSignature
                        {
                            Name = m.Name,
                            ReturnType = m.ReturnType.FullName ?? m.ReturnType.Name,
                            Visibility = GetVisibility(m),
                            IsStatic = m.IsStatic,
                            Parameters = m.GetParameters().Select(p => new ParameterInfo
                            {
                                Name = p.Name ?? string.Empty,
                                ParameterType = p.ParameterType.FullName ?? p.ParameterType.Name
                            }).ToList()
                        }).ToList();

                    // Walk the full inheritance chain so properties declared on base classes
                    // are included. Stainless-generated SDK types (e.g. Anthropic's InputSchema,
                    // ToolUseBlock) extend a BaseModel parent — DeclaredOnly on the concrete
                    // type alone silently drops every inherited property.
                    // Deduplication by name: most-derived declaration wins (bottom-up traversal),
                    // matching standard C# override/hide semantics.
                    // Each level is wrapped independently: an unresolvable base type (e.g.
                    // Anthropic.Core.ModelBase from a separate assembly) should not prevent
                    // the concrete type's own properties from being captured.
                    var seenProps = new HashSet<string>(StringComparer.Ordinal);
                    var allProperties = new List<PropertySignature>();
                    for (var t = type; t != null; t = SafeGetBaseType(t))
                    {
                        try
                        {
                            foreach (var p in t.GetProperties(
                                BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                            {
                                try
                                {
                                    if (!seenProps.Add(p.Name)) continue;
                                    // MetadataLoadContext cannot resolve modreq(IsExternalInit) on
                                    // C# 9 init-only setters, so p.CanRead is unreliable for records.
                                    // Treat any property with an accessible accessor as readable.
                                    var getter = p.GetMethod;
                                    var setter = p.SetMethod;
                                    if (getter == null && setter == null) continue;
                                    allProperties.Add(new PropertySignature
                                    {
                                        Name         = p.Name,
                                        PropertyType = SafeGetTypeName(p.PropertyType),
                                        Visibility   = GetVisibility(getter ?? setter),
                                        CanRead      = getter != null || setter != null,
                                        CanWrite     = p.CanWrite || setter != null,
                                        IsStatic     = (getter?.IsStatic ?? setter?.IsStatic) ?? false
                                    });
                                }
                                catch (Exception propEx)
                                {
                                    _logger.LogDebug(propEx, "Skipping property {Type}.{Prop} — accessor unresolvable",
                                        t.Name, p.Name);
                                }
                            }
                        }
                        catch (Exception levelEx)
                        {
                            _logger.LogDebug(levelEx, "Skipping base type {Base} property scan for {Type}",
                                t.Name, type.Name);
                            break;
                        }
                    }
                    typeMetadata.Properties = allProperties;

                    typeMetadata.Fields = type.GetFields(
                        BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                        .Select(f => new FieldSignature
                        {
                            Name = f.Name,
                            FieldType = f.FieldType.FullName ?? f.FieldType.Name,
                            Visibility = GetFieldVisibility(f),
                            IsStatic = f.IsStatic,
                            IsReadOnly = f.IsInitOnly
                        }).ToList();

                    typeMetadata.Events = type.GetEvents(
                        BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                        .Select(e => new EventSignature
                        {
                            Name = e.Name,
                            EventType = e.EventHandlerType?.FullName ?? e.EventHandlerType?.Name ?? string.Empty,
                            Visibility = GetVisibility(e.AddMethod ?? e.RemoveMethod),
                            IsStatic = (e.AddMethod?.IsStatic ?? e.RemoveMethod?.IsStatic) ?? false
                        }).ToList();

                    typeMetadata.Constructors = type.GetConstructors(
                        BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
                        .Select(c => new ConstructorSignature
                        {
                            Visibility = GetVisibility(c),
                            Parameters = c.GetParameters().Select(p => new ParameterInfo
                            {
                                Name = p.Name ?? string.Empty,
                                ParameterType = p.ParameterType.FullName ?? p.ParameterType.Name
                            }).ToList()
                        }).ToList();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to extract members for type: {TypeName}", type.FullName);
                }

                result[ns].Types.Add(typeMetadata);
            }
        }
        catch (ReflectionTypeLoadException ex)
        {
            // GetTypes() fails all-or-nothing for the whole assembly the moment ANY referenced
            // type can't be resolved — a single missing transitive dependency (e.g. Azure.Storage.Blobs
            // pulling in Azure.Storage.Common, which this package's own .nuspec never lists) silently
            // zeroes out every type in this assembly, not just the ones that actually reference it.
            // Extract the concrete missing assembly *simple names* from LoaderExceptions so the caller
            // can name exactly what to fetch via additionalPackageIds, instead of guessing from a
            // generic "0 types" result.
            var missingNames = ex.LoaderExceptions
                .OfType<FileNotFoundException>()
                .Select(ExtractMissingAssemblySimpleName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList()!;

            _logger.LogError(ex, "Type load failure in {AssemblyPath} — missing: {Missing}",
                assemblyPath, string.Join(", ", missingNames));

            if (missingNames.Count > 0)
            {
                throw new MissingSiblingAssembliesException(
                    packageId: Path.GetFileNameWithoutExtension(assemblyPath),
                    version: null,
                    missingAssemblyNames: missingNames);
            }

            throw new InvalidOperationException(
                $"Failed to load types from assembly '{assemblyPath}': {ex.Message}", ex);
        }
        catch (FileNotFoundException ex)
        {
            // LoadFromAssemblyPath (not just the later GetTypes() traversal) can itself throw
            // FileNotFoundException when a directly-referenced assembly can't be resolved. ex.FileName
            // is not reliably populated on this path (observed null against Azure.AI.Projects@2.0.1 —
            // PathAssemblyResolver reports the failure without setting it), so fall back to parsing the
            // assembly display name out of ex.Message rather than reporting a useless "unknown".
            var missingName = ExtractMissingAssemblySimpleName(ex) ?? "unknown — see server logs for the full exception message";
            _logger.LogError(ex, "Missing dependency while loading assembly: {AssemblyPath} — resolved name: {Missing}",
                assemblyPath, missingName);
            throw new MissingSiblingAssembliesException(
                packageId: Path.GetFileNameWithoutExtension(assemblyPath),
                version: null,
                missingAssemblyNames: new[] { missingName });
        }
        catch (BadImageFormatException ex)
        {
            _logger.LogError(ex, "Invalid assembly format: {AssemblyPath}", assemblyPath);
            throw new InvalidOperationException($"Invalid assembly format: {assemblyPath}", ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to extract metadata from assembly: {AssemblyPath}", assemblyPath);
            throw;
        }
        finally
        {
            mlc?.Dispose();
        }

        return result;
    }

    private async Task<NuGetVersion> ResolveVersion(
        string packageId,
        string? version,
        bool includePrerelease,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(version))
        {
            try
            {
                return new NuGetVersion(version);
            }
            catch (Exception ex)
            {
                throw new ArgumentException($"Invalid version format: {version}", nameof(version), ex);
            }
        }

        var resource = await _repository.GetResourceAsync<FindPackageByIdResource>(cancellationToken);

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        IEnumerable<NuGetVersion> versions;

        try
        {
            versions = await resource.GetAllVersionsAsync(
                packageId,
                _sourceCacheContext,
                NullLogger.Instance,
                linkedCts.Token);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException($"Timeout while fetching versions for package '{packageId}'");
        }

        var latestVersion = versions
            .Where(v => includePrerelease || !v.IsPrerelease)
            .OrderByDescending(v => v)
            .FirstOrDefault();

        if (latestVersion == null)
        {
            throw new InvalidOperationException(
                $"No versions found for package '{packageId}'. " +
                $"Include prerelease: {includePrerelease}");
        }

        return latestVersion;
    }

    private async Task<string> DownloadPackage(
        string packageId,
        NuGetVersion version,
        CancellationToken cancellationToken)
    {
        var packagePath = Path.Combine(_packageCacheDirectory, packageId, version.ToString());

        // Check if package already exists with assemblies
        if (Directory.Exists(packagePath))
        {
            var existingDlls = Directory.GetFiles(packagePath, "*.dll", SearchOption.AllDirectories);
            if (existingDlls.Any())
            {
                _logger.LogDebug("Using cached package: {PackageId}@{Version}", packageId, version);
                return packagePath;
            }
        }

        try
        {
            Directory.CreateDirectory(packagePath);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to create directory: {packagePath}", ex);
        }

        var resource = await _repository.GetResourceAsync<FindPackageByIdResource>(cancellationToken);

        using var packageStream = new MemoryStream();

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            var success = await resource.CopyNupkgToStreamAsync(
                packageId,
                version,
                packageStream,
                _sourceCacheContext,
                NullLogger.Instance,
                linkedCts.Token);

            if (!success)
            {
                throw new InvalidOperationException($"Failed to download package '{packageId}@{version}'");
            }
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException($"Timeout while downloading package '{packageId}@{version}'");
        }

        packageStream.Seek(0, SeekOrigin.Begin);

        using var packageReader = new PackageArchiveReader(packageStream);
        var files = packageReader.GetFiles();

        foreach (var file in files)
        {
            try
            {
                var targetPath = Path.Combine(packagePath, file);
                var targetDir = Path.GetDirectoryName(targetPath);

                if (!string.IsNullOrEmpty(targetDir))
                {
                    Directory.CreateDirectory(targetDir);
                }

                using var fileStream = packageReader.GetStream(file);
                using var targetFileStream = File.Create(targetPath);
                await fileStream.CopyToAsync(targetFileStream, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to extract file: {File} from package: {PackageId}@{Version}",
                    file, packageId, version);
            }
        }

        return packagePath;
    }

    private List<string> ExtractAssemblies(string packagePath, string targetFramework)
    {
        var frameworks = FrameworkFallbackOrder;

        if (!string.IsNullOrEmpty(targetFramework) && !frameworks.Contains(targetFramework))
        {
            frameworks = new[] { targetFramework }.Concat(frameworks).ToArray();
        }

        var libPath = Path.Combine(packagePath, "lib");

        if (!Directory.Exists(libPath))
        {
            _logger.LogWarning("No lib folder found in package: {PackagePath}", packagePath);
            return new List<string>();
        }

        foreach (var framework in frameworks)
        {
            var frameworkPath = Path.Combine(libPath, framework);

            if (Directory.Exists(frameworkPath))
            {
                var dlls = Directory.GetFiles(frameworkPath, "*.dll", SearchOption.TopDirectoryOnly).ToList();

                if (dlls.Any())
                {
                    _logger.LogDebug("Using framework: {Framework} with {Count} assemblies", framework, dlls.Count);
                    return dlls;
                }
            }
        }

        _logger.LogDebug("No matching framework found, using all DLLs from lib folder");
        var allDlls = Directory.GetFiles(libPath, "*.dll", SearchOption.AllDirectories).ToList();
        return allDlls;
    }


    /// Returns the base type safely — returns null if the base type cannot be
    /// resolved by MetadataLoadContext (e.g. cross-assembly reference missing
    /// from the resolver paths), preventing a TypeLoadException from aborting
    /// the entire property-walk loop.
    private static Type? SafeGetBaseType(Type t)
    {
        try { return t.BaseType; }
        catch { return null; }
    }

    /// Returns the FullName of a type safely — falls back to Name when FullName
    /// throws (unresolved generic args or missing assembly references).
    private static string SafeGetTypeName(Type t)
    {
        try { return t.FullName ?? t.Name; }
        catch { return t.Name; }
    }

    private TypeKind GetTypeKind(Type type)
    {
        if (type.IsEnum) return TypeKind.Enum;
        if (type.IsInterface) return TypeKind.Interface;
        if (type.IsValueType) return TypeKind.Struct;
        if (type.BaseType?.FullName == "System.MulticastDelegate") return TypeKind.Delegate;
        return TypeKind.Class;
    }

    private string GetVisibility(MethodBase? method)
    {
        if (method == null) return "private";
        if (method.IsPublic) return "public";
        if (method.IsFamily) return "protected";
        if (method.IsAssembly) return "internal";
        if (method.IsFamilyOrAssembly) return "protected internal";
        return "private";
    }

    private string GetFieldVisibility(FieldInfo field)
    {
        if (field.IsPublic) return "public";
        if (field.IsFamily) return "protected";
        if (field.IsAssembly) return "internal";
        if (field.IsFamilyOrAssembly) return "protected internal";
        return "private";
    }

    private SemaphoreSlim GetOrCreateSemaphore(string key)
    {
        return _semaphores.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
    }

    private string BuildCacheKey(string packageId, string? version, string? targetFramework, IReadOnlyList<string>? additionalPackageIds = null)
    {
        var normalizedVersion = string.IsNullOrEmpty(version) ? "latest" : version;
        var normalizedFramework = string.IsNullOrEmpty(targetFramework) ? "net10.0" : targetFramework;
        var baseKey = $"{packageId}@{normalizedVersion}@{normalizedFramework}";

        if (additionalPackageIds is not { Count: > 0 }) return baseKey;

        // Widened-resolver results must never collide with (or be served for) a plain lookup —
        // a bare nuget_outline(packageId) call must not accidentally return metadata that was only
        // successfully extracted because extra sibling assemblies were supplied. Sorting keeps the
        // key stable regardless of the order the caller listed the extra ids in.
        var extrasTag = string.Join("+", additionalPackageIds
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase));
        return $"{baseKey}@extras:{extrasTag}";
    }

    public void Dispose()
    {
        _sourceCacheContext?.Dispose();

        foreach (var semaphore in _semaphores.Values)
        {
            semaphore?.Dispose();
        }

        _semaphores.Clear();
    }
}
