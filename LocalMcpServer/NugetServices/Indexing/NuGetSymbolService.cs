using MCP.Core.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace NuGetExplorer.Services.Indexing;

public sealed class NuGetSymbolService : INuGetSymbolService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly IReadOnlyDictionary<string, string> KindAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["class"] = "class",
            ["interface"] = "interface",
            ["enum"] = "enum",
            ["struct"] = "struct",
            ["delegate"] = "delegate",
            ["method"] = "methodgroup",
            ["methods"] = "methodgroup",
            ["methodgroup"] = "methodgroup",
            ["type"] = "class"
        };

    private readonly INuGetPackageLoader _loader;
    private readonly INuGetXmlDocCache _xmlDocCache;
    private readonly INuGetSearchService _packageSearch;
    private readonly ISymbolIndexStore _store;
    private readonly SymbolDocumentFactory _factory;
    private readonly SymbolIndexOptions _options;
    private readonly ILogger<NuGetSymbolService> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _buildGates = new(StringComparer.Ordinal);

    public NuGetSymbolService(
        INuGetPackageLoader loader,
        INuGetXmlDocCache xmlDocCache,
        INuGetSearchService packageSearch,
        ISymbolIndexStore store,
        SymbolDocumentFactory factory,
        IOptions<SymbolIndexOptions> options,
        ILogger<NuGetSymbolService> logger)
    {
        _loader = loader ?? throw new ArgumentNullException(nameof(loader));
        _xmlDocCache = xmlDocCache ?? throw new ArgumentNullException(nameof(xmlDocCache));
        _packageSearch = packageSearch ?? throw new ArgumentNullException(nameof(packageSearch));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    // ---------------------------------------------------------------------
    // packages — entry point when the package id is unknown
    // ---------------------------------------------------------------------

    public async Task<string> PackagesAsync(
        string query,
        int take = 5,
        bool includePrerelease = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);

        var effectiveTake = Math.Clamp(take <= 0 ? 5 : take, 1, _options.MaxPackageResults);
        var results = await _packageSearch
            .SearchPackagesAsync(query, effectiveTake, includePrerelease, cancellationToken)
            .ConfigureAwait(false);

        var writer = new BoundedMarkdownWriter(_options.MaxPackagesOutputChars);

        if (results.Count == 0)
        {
            writer.Line($"No packages matched '{query}' on NuGet.org. Try the exact package id or fewer keywords.");
            return writer.ToString();
        }

        writer.Line($"# NuGet packages for '{query}'");
        writer.Line();

        foreach (var package in results.Take(effectiveTake))
        {
            var downloads = package.TotalDownloads is { } d ? $" · {FormatDownloads(d)} downloads" : string.Empty;
            var description = string.IsNullOrWhiteSpace(package.Description)
                ? string.Empty
                : $" — {Flatten(package.Description, 120)}";
            if (!writer.Line($"- **{package.PackageId}** {package.LatestVersion}{downloads}{description}")) break;
        }

        writer.Line();
        writer.Line("Next: `nuget_find(packageId, query)` to search inside a package, or `nuget_outline(packageId)` to see its shape first.");

        return writer.ToString();
    }

    // ---------------------------------------------------------------------
    // find — the primary tool
    // ---------------------------------------------------------------------

    public async Task<string> FindAsync(
        string packageId,
        string query,
        string? kind = null,
        string? @namespace = null,
        string? declaringType = null,
        int limit = 10,
        string? version = null,
        string? targetFramework = null,
        bool includePrerelease = false,
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? additionalPackageIds = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);

        var (context, indexError) = await TryEnsureIndexedAsync(packageId, version, targetFramework, includePrerelease, forceRebuild: false, cancellationToken, additionalPackageIds)
            .ConfigureAwait(false);
        if (indexError is not null) return indexError;
        if (indexError is not null) return indexError;

        var effectiveLimit = Math.Clamp(limit <= 0 ? _options.DefaultFindResults : limit, 1, _options.MaxFindResults);
        var tokens = SymbolText.Tokenize(query).Take(8).ToList();

        var symbolQuery = new SymbolQuery
        {
            PkgVerTag = context.PkgVerTag,
            Tokens = tokens,
            KindTag = NormalizeKind(kind),
            NsTag = string.IsNullOrWhiteSpace(@namespace) ? null : RedisSymbolKeys.Tag(@namespace),
            DeclTag = string.IsNullOrWhiteSpace(declaringType) ? null : RedisSymbolKeys.Tag(declaringType),
            Limit = effectiveLimit,
            Candidates = Math.Min(200, effectiveLimit * Math.Max(1, _options.CandidateMultiplier))
        };

        var hits = await _store.SearchAsync(symbolQuery, cancellationToken).ConfigureAwait(false);

        var writer = new BoundedMarkdownWriter(_options.MaxFindOutputChars);
        writer.Line($"# {context.PackageId} {context.Version} ({context.TargetFramework}) — {hits.TotalResults} match(es)");

        if (hits.Symbols.Count == 0)
        {
            writer.Line();
            writer.Line("No symbols matched. Try fewer or broader terms, drop the `kind`/`namespace` filter, " +
                        "or call `nuget_outline` to see which namespaces exist.");
            return writer.ToString();
        }

        writer.Line();
        foreach (var symbol in hits.Symbols)
        {
            if (!writer.Line($"- `{symbol.Sid}` {symbol.Card}")) break;
        }

        if (hits.TotalResults > hits.Symbols.Count)
        {
            writer.Line();
            writer.Line($"Showing {hits.Symbols.Count} of {hits.TotalResults}, ranked by relevance × prominence.");

            var facets = await _store.FacetAsync(symbolQuery, cancellationToken).ConfigureAwait(false);
            if (facets.Count > 0)
            {
                var rendered = string.Join("  ", facets.Take(8).Select(f => $"{f.Namespace}({f.Count})"));
                writer.Line($"Namespaces: {rendered}");
            }

            writer.Line("Narrow with `namespace`, `declaringType`, or `kind` (class|interface|enum|struct|method).");
        }

        writer.Line();
        writer.Line("Next: `nuget_expand` with the `id` values above. Use `sections` to fetch only what you need.");

        return writer.ToString();
    }

    // ---------------------------------------------------------------------
    // expand — sectioned retrieval + hypermedia rel links
    // ---------------------------------------------------------------------

    public async Task<string> ExpandAsync(
        string packageId,
        IReadOnlyList<string> identifiers,
        string? sections = null,
        string? version = null,
        string? targetFramework = null,
        bool includePrerelease = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);

        if (identifiers is null || identifiers.Count == 0)
        {
            return "No identifiers supplied. Pass ids returned by `nuget_find`, or fully-qualified names.";
        }

        var (context, indexError) = await TryEnsureIndexedAsync(packageId, version, targetFramework, includePrerelease, forceRebuild: false, cancellationToken)
            .ConfigureAwait(false);
        if (indexError is not null) return indexError;
        // Explicit sections win; otherwise fetch everything and let kind-aware rendering decide.
        // Fetching all sections for ≤5 symbols is still one HMGET per symbol — the render filter
        // is what keeps the OUTPUT bounded; the section list is what keeps the READ bounded.
        var explicitSections = ParseSections(sections);
        var fetchSections = explicitSections ?? SymbolSections.Everything;

        var requested = identifiers
            .Where(i => !string.IsNullOrWhiteSpace(i))
            .Select(i => i.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(_options.MaxExpandSymbols)
            .ToList();

        var resolved = new List<StoredSymbol>(requested.Count);
        var unresolved = new List<string>();

        // Short lowercase hex ids come from find/rel; anything else is treated as a name.
        var sidCandidates = requested.Where(IsSid).ToArray();
        if (sidCandidates.Length > 0)
        {
            resolved.AddRange(await _store.GetBySidsAsync(sidCandidates, fetchSections, cancellationToken).ConfigureAwait(false));
        }

        foreach (var identifier in requested.Where(i => !IsSid(i) || resolved.All(r => r.Sid != i)))
        {
            var matches = await _store
                .ResolveByNameAsync(context.PkgVerTag, identifier, 2, fetchSections, cancellationToken)
                .ConfigureAwait(false);

            if (matches.Count == 0) unresolved.Add(identifier);
            else resolved.AddRange(matches.Take(1));
        }

        resolved = resolved.DistinctBy(r => r.Sid).ToList();

        var writer = new BoundedMarkdownWriter(_options.MaxExpandOutputChars);
        writer.Line($"# {context.PackageId} {context.Version} ({context.TargetFramework})");

        foreach (var symbol in resolved)
        {
            if (!WriteSymbolDetail(writer, symbol, explicitSections)) break;
        }

        if (unresolved.Count > 0)
        {
            writer.Line();
            writer.Line($"Not found: {string.Join(", ", unresolved)} — re-run `nuget_find` to get valid ids.");
        }

        if (identifiers.Count > _options.MaxExpandSymbols)
        {
            writer.Line();
            writer.Line($"Capped at {_options.MaxExpandSymbols} symbols per call to bound output size.");
        }

        return writer.ToString();
    }

    // ---------------------------------------------------------------------
    // outline — map + index administration
    // ---------------------------------------------------------------------

    public async Task<string> OutlineAsync(
        string packageId,
        string? @namespace = null,
        bool refresh = false,
        string? version = null,
        string? targetFramework = null,
        bool includePrerelease = false,
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? additionalPackageIds = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);

        var (context, indexError) = await TryEnsureIndexedAsync(packageId, version, targetFramework, includePrerelease, forceRebuild: refresh, cancellationToken, additionalPackageIds)
            .ConfigureAwait(false);
        if (indexError is not null) return indexError;
        if (indexError is not null) return indexError;
        var outline = await _store.GetOutlineAsync(context.PkgVerTag, cancellationToken).ConfigureAwait(false);
        var writer = new BoundedMarkdownWriter(_options.MaxOutlineOutputChars);

        if (outline is null)
        {
            writer.Line($"No index available for {context.PackageId}@{context.Version}.");
            return writer.ToString();
        }

        var buckets = string.IsNullOrWhiteSpace(@namespace)
            ? outline.Namespaces
            : outline.Namespaces
                .Where(n => n.Namespace.StartsWith(@namespace, StringComparison.OrdinalIgnoreCase))
                .ToList();

        var age = DateTimeOffset.UtcNow - outline.State.IndexedAtUtc;
        writer.Line($"# {context.PackageId} {context.Version} ({context.TargetFramework})");
        writer.Line($"{outline.State.TypeCount} types · {outline.State.SymbolCount} indexed symbols · {buckets.Count} namespace(s) · indexed {FormatAge(age)} ago{(refresh ? " (just rebuilt)" : string.Empty)}");
        writer.Line();

        foreach (var bucket in buckets.Take(_options.MaxOutlineNamespaces))
        {
            if (!writer.Line($"- {bucket.Namespace} ({bucket.Count} types)")) break;
        }

        if (buckets.Count > _options.MaxOutlineNamespaces)
        {
            writer.Line($"- … {buckets.Count - _options.MaxOutlineNamespaces} more (pass `namespace` as a prefix filter)");
        }

        writer.Line();
        writer.Line("This is a map, not a listing. Next: `nuget_find` to locate a specific type or method.");

        return writer.ToString();
    }

    // ---------------------------------------------------------------------
    // Indexing orchestration
    // ---------------------------------------------------------------------

    /// <summary>
    /// Wraps <see cref="EnsureIndexedAsync"/> so a bad package id, an unresolvable version, or any
    /// other NuGet-side failure becomes a short markdown message instead of an unhandled exception
    /// reaching the MCP transport. Context is meaningless when Error is non-null — callers must
    /// check Error first and return it as-is.
    /// </summary>
    private async Task<(PackageContext Context, string? Error)> TryEnsureIndexedAsync(
        string packageId, string? version, string? targetFramework, bool includePrerelease,
        bool forceRebuild, CancellationToken cancellationToken, IReadOnlyList<string>? additionalPackageIds = null)
    {
        try
        {
            var context = await EnsureIndexedAsync(
                packageId, version, targetFramework, includePrerelease, forceRebuild, cancellationToken, additionalPackageIds)
                .ConfigureAwait(false);
            return (context, null);
        }
        catch (MCP.Core.Exceptions.MissingSiblingAssembliesException ex)
        {
            // Distinct from the generic NuGetServiceException branch below: this failure is
            // actionable on its own (it names exactly which assemblies are missing), so the
            // message stands alone rather than being padded with "check the package id on
            // nuget.org" — that advice is irrelevant here since the package id/version were fine;
            // it's a transitive dependency this package doesn't declare directly.
            _logger.LogInformation(ex, "Missing sibling assemblies for {PackageId}@{Version}: {Missing}",
                packageId, version ?? "latest", string.Join(", ", ex.MissingAssemblyNames));
            return (default, ex.Message);
        }
        catch (MCP.Core.Exceptions.NuGetServiceException ex)
        {
            _logger.LogInformation(ex, "NuGet resolution failed for {PackageId}@{Version}", packageId, version ?? "latest");
            var versionPart = string.IsNullOrWhiteSpace(version) ? string.Empty : $" version '{version}'";
            return (default, $"Could not resolve '{packageId}'{versionPart}: {ex.Message}\n\n" +
                              "Check the package id on nuget.org, or use `nuget_packages` to search for the correct id.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected failure indexing {PackageId}@{Version}", packageId, version ?? "latest");
            return (default, $"Indexing '{packageId}' failed unexpectedly: {ex.Message}\n\n" +
                              "Try `nuget_outline(refresh:true)` to force a clean rebuild, or verify the package id and version.");
        }
    }

    private async Task<PackageContext> EnsureIndexedAsync(
        string packageId, string? version, string? targetFramework, bool includePrerelease,
        bool forceRebuild, CancellationToken cancellationToken, IReadOnlyList<string>? additionalPackageIds = null)
    {
        var tfm = string.IsNullOrWhiteSpace(targetFramework) ? _options.DefaultTargetFramework : targetFramework;
        var probeTag = RedisSymbolKeys.PkgVerTag(packageId, string.IsNullOrWhiteSpace(version) ? "latest" : version, tfm);

        if (!forceRebuild)
        {
            var existing = await _store.GetStateAsync(probeTag, cancellationToken).ConfigureAwait(false);
            if (IsUsable(existing))
            {
                var tag = RedisSymbolKeys.PkgVerTag(existing!.PackageId, existing.Version, existing.TargetFramework);
                return new PackageContext(tag, existing.PackageId, existing.Version, existing.TargetFramework);
            }
        }

        var gate = _buildGates.GetOrAdd(probeTag, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (!forceRebuild)
            {
                var existing = await _store.GetStateAsync(probeTag, cancellationToken).ConfigureAwait(false);
                if (IsUsable(existing))
                {
                    var tag = RedisSymbolKeys.PkgVerTag(existing!.PackageId, existing.Version, existing.TargetFramework);
                    return new PackageContext(tag, existing.PackageId, existing.Version, existing.TargetFramework);
                }
            }

            var lockAcquired = await _store.TryAcquireBuildLockAsync(probeTag, cancellationToken).ConfigureAwait(false);

            try
            {
                var metadata = await _loader
                    .LoadPackageMetadata(packageId, version, tfm, includePrerelease, cancellationToken, forceRefresh: forceRebuild, additionalPackageIds: additionalPackageIds)
                    .ConfigureAwait(false);

                var resolvedVersion = !string.IsNullOrWhiteSpace(metadata.ResolvedVersion)
                    ? metadata.ResolvedVersion
                    : (string.IsNullOrWhiteSpace(version) ? "latest" : version);

                if (string.IsNullOrWhiteSpace(metadata.ResolvedVersion))
                {
                    _logger.LogWarning(
                        "PackageMetadata.ResolvedVersion was empty for {PackageId} — index is keyed under '{Fallback}'. " +
                        "This happens only for cache entries written before the ResolvedVersion patch; they expire within the blob TTL.",
                        packageId, resolvedVersion);
                }

                _xmlDocCache.TryGet(packageId, resolvedVersion, out var docMap);
                if (docMap is null && !string.IsNullOrWhiteSpace(version))
                {
                    _xmlDocCache.TryGet(packageId, "latest", out docMap);
                }

                var payload = _factory.Build(packageId, resolvedVersion, tfm, metadata, docMap);
                var resolvedTag = RedisSymbolKeys.PkgVerTag(packageId, resolvedVersion, tfm);

                // The factory always stamps every SymbolDocument's Sid + PkgVer field against
                // resolvedTag — that stamping is baked into the document content, independent of
                // which key prefix a given ReplacePackageAsync call writes it under. So writing the
                // *same* Documents list under two different payload.PkgVerTag wrappers is safe: both
                // writes upsert identical hash content at identical Redis keys (same sid). What differs
                // per wrapper is only the sids-set/meta/facets bookkeeping keys used for existence checks.
                // Previously this used to alias sids per-tag, which desynced the indexed pkgver TAG field
                // from the tag actually queried against — silently returning zero hits under the probe
                // tag and duplicate hits once both tags happened to coincide. Never alias; always resolve.
                await _store.ReplacePackageAsync(payload with { PkgVerTag = resolvedTag }, cancellationToken).ConfigureAwait(false);

                if (!string.Equals(resolvedTag, probeTag, StringComparison.Ordinal))
                {
                    await _store.ReplacePackageAsync(payload with { PkgVerTag = probeTag }, cancellationToken).ConfigureAwait(false);
                }

                return new PackageContext(resolvedTag, packageId, resolvedVersion, tfm);
            }
            finally
            {
                if (lockAcquired) await _store.ReleaseBuildLockAsync(probeTag, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
            if (_buildGates.TryGetValue(probeTag, out var g) && g.CurrentCount == 1)
            {
                if (_buildGates.TryRemove(probeTag, out var removed)) removed.Dispose();
            }
        }
    }

    private static bool IsUsable(IndexState? state)
        => state is not null && state.SchemaVersion == SymbolIndexOptions.SchemaVersion && state.SymbolCount > 0;

    // ---------------------------------------------------------------------
    // Rendering
    // ---------------------------------------------------------------------

    /// <summary>
    /// null → caller gave no sections (kind-aware defaults apply at render time).
    /// Unknown section names are ignored; "all" expands to everything.
    /// </summary>
    private static IReadOnlyList<string>? ParseSections(string? sections)
    {
        if (string.IsNullOrWhiteSpace(sections)) return null;

        var parsed = sections
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (parsed.Contains(SymbolSections.All)) return SymbolSections.Everything;

        parsed.RemoveAll(s => !SymbolSections.Everything.Contains(s, StringComparer.Ordinal));
        return parsed.Count == 0 ? null : parsed;
    }

    /// <summary>Kind-aware defaults: method-groups are signatures+doc; enums are values; types are the full picture.</summary>
    private static IReadOnlyList<string> DefaultSectionsFor(string kind) => kind switch
    {
        "methodgroup" => new[] { SymbolSections.Sig, SymbolSections.Doc, SymbolSections.Rel },
        "enum" => new[] { SymbolSections.Data, SymbolSections.Doc },
        _ => new[] { SymbolSections.Sig, SymbolSections.Methods, SymbolSections.Props, SymbolSections.Doc, SymbolSections.Rel }
    };

    private bool WriteSymbolDetail(BoundedMarkdownWriter writer, StoredSymbol symbol, IReadOnlyList<string>? explicitSections)
    {
        var render = explicitSections ?? DefaultSectionsFor(symbol.Kind);

        if (!writer.Line()) return false;
        if (!writer.Line($"## {symbol.Fqn}")) return false;

        var doc = TryGetDoc(symbol);
        if (doc?.Summary is { Length: > 0 } summary && render.Contains(SymbolSections.Doc, StringComparer.Ordinal))
        {
            if (!writer.Line(summary)) return false;
        }

        foreach (var section in render)
        {
            switch (section)
            {
                case SymbolSections.Sig:
                    WriteCodeBlock(writer, symbol.Kind == "methodgroup" ? "Signatures" : "Constructors", GetSection(symbol, SymbolSections.Sig));
                    break;
                case SymbolSections.Methods:
                    WriteCodeBlock(writer, "Methods", GetSection(symbol, SymbolSections.Methods));
                    break;
                case SymbolSections.Props:
                    WriteCodeBlock(writer, "Properties", GetSection(symbol, SymbolSections.Props));
                    break;
                case SymbolSections.Data:
                    WriteCodeBlock(writer, symbol.Kind == "enum" ? "Values" : "Fields & events", GetSection(symbol, SymbolSections.Data));
                    break;
                case SymbolSections.Doc:
                    WriteDocTail(writer, doc);
                    break;
                case SymbolSections.Rel:
                    WriteRelated(writer, GetSection(symbol, SymbolSections.Rel));
                    break;
            }

            if (writer.IsFull) return false;
        }

        return true;
    }

    private XmlDocLite? TryGetDoc(StoredSymbol symbol)
    {
        var raw = GetSection(symbol, SymbolSections.Doc);
        if (raw.Length == 0) return null;

        try
        {
            return JsonSerializer.Deserialize<XmlDocLite>(raw, JsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Corrupt doc section for {Sid} ({Fqn})", symbol.Sid, symbol.Fqn);
            return null;
        }
    }

    private static string GetSection(StoredSymbol symbol, string section)
        => symbol.Sections.TryGetValue(section, out var value) ? value : string.Empty;

    private static void WriteCodeBlock(BoundedMarkdownWriter writer, string heading, string content)
    {
        if (content.Length == 0) return;

        writer.Line();
        writer.Line($"**{heading}**");
        writer.Line("```csharp");
        foreach (var line in content.Split('\n'))
        {
            if (!writer.Line(line)) break;
        }
        writer.Line("```");
    }

    private static void WriteDocTail(BoundedMarkdownWriter writer, XmlDocLite? doc)
    {
        if (doc is null) return;

        if (doc.Params.Count > 0)
        {
            writer.Line();
            writer.Line("**Parameters**");
            foreach (var (name, text) in doc.Params)
            {
                if (!writer.Line($"- `{name}` — {text}")) break;
            }
        }
        if (doc.Returns is { Length: > 0 }) writer.Line($"**Returns** — {doc.Returns}");
        if (doc.Exceptions.Count > 0) writer.Line("**Throws** — " + string.Join(", ", doc.Exceptions.Keys));
    }

    /// <summary>The hypermedia footer: "Name=sid" pairs become directly expandable next hops.</summary>
    private static void WriteRelated(BoundedMarkdownWriter writer, string rel)
    {
        if (rel.Length == 0) return;

        var rendered = string.Join("  ", rel
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair =>
            {
                var eq = pair.IndexOf('=');
                return eq > 0 ? $"{pair[..eq]} `{pair[(eq + 1)..]}`" : pair;
            }));

        writer.Line();
        writer.Line($"Related: {rendered} — pass these ids straight to `nuget_expand`; no need to search again.");
    }

    private static string? NormalizeKind(string? kind)
        => string.IsNullOrWhiteSpace(kind) ? null
           : KindAliases.TryGetValue(kind.Trim(), out var mapped) ? mapped : RedisSymbolKeys.Tag(kind);

    private static bool IsSid(string value)
        => value.Length == 12 && value.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));

    private static string FormatDownloads(long downloads) => downloads switch
    {
        >= 1_000_000_000 => $"{downloads / 1_000_000_000.0:0.#}B",
        >= 1_000_000 => $"{downloads / 1_000_000.0:0.#}M",
        >= 1_000 => $"{downloads / 1_000.0:0.#}K",
        _ => downloads.ToString()
    };

    private static string FormatAge(TimeSpan age) => age switch
    {
        { TotalMinutes: < 2 } => "moments",
        { TotalHours: < 1 } => $"{(int)age.TotalMinutes}m",
        { TotalDays: < 1 } => $"{(int)age.TotalHours}h",
        _ => $"{(int)age.TotalDays}d"
    };

    private static string Flatten(string value, int max)
    {
        var flat = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (flat.Contains("  ", StringComparison.Ordinal)) flat = flat.Replace("  ", " ", StringComparison.Ordinal);
        return flat.Length <= max ? flat : flat[..(max - 1)].TrimEnd() + "…";
    }

    private readonly record struct PackageContext(string PkgVerTag, string PackageId, string Version, string TargetFramework);
}

/// <summary>
/// Enforces the hard output ceiling. Every tool response goes through this — the token budget is a
/// structural invariant, not a formatting convention.
/// </summary>
internal sealed class BoundedMarkdownWriter
{
    private readonly StringBuilder _builder = new(1024);
    private readonly int _maxChars;
    private bool _truncated;

    public BoundedMarkdownWriter(int maxChars) => _maxChars = Math.Max(256, maxChars);

    public bool IsFull => _truncated;

    /// <summary>Returns false once the budget is exhausted, so callers can stop iterating.</summary>
    public bool Line(string? text = null)
    {
        if (_truncated) return false;

        var value = text ?? string.Empty;
        if (_builder.Length + value.Length + 1 > _maxChars)
        {
            _truncated = true;
            _builder.AppendLine();
            _builder.AppendLine("_Output truncated at the configured size limit — narrow the request (fewer ids, or a `sections` filter) to see more._");
            return false;
        }

        _builder.AppendLine(value);
        return true;
    }

    public override string ToString() => _builder.ToString().TrimEnd();
}
