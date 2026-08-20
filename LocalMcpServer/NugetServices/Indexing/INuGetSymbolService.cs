namespace NuGetExplorer.Services.Indexing;

/// <summary>
/// Token-bounded NuGet API retrieval. Every method returns markdown whose length is capped by
/// configuration, independent of package size. Responses embed the ids for the next hop
/// (hypermedia), so agents walk the symbol graph instead of re-searching.
/// </summary>
public interface INuGetSymbolService
{
    /// <summary>Search NuGet.org to resolve a package id and latest version.</summary>
    Task<string> PackagesAsync(
        string query,
        int take = 5,
        bool includePrerelease = false,
        CancellationToken cancellationToken = default);

    /// <param name="additionalPackageIds">
    /// NuGet package id(s) to pull in as extra resolver assemblies, one level deep — NOT
    /// transitively recursive. Use this only after a prior call failed with a
    /// MissingSiblingAssemblies-style error naming the exact missing assembly/assemblies
    /// (e.g. Azure.AI.Projects referencing types from Azure.Storage.Blobs, which its own
    /// 1-level dependency scan doesn't fetch). Pass the *NuGet package id* that ships the
    /// named assembly, not the assembly file name itself. If the added package ALSO has an
    /// unresolved sibling, the next call will name that one too — add it and retry again;
    /// this is intentionally incremental rather than an unbounded automatic deep-fetch.
    /// </param>
    Task<string> FindAsync(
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
        IReadOnlyList<string>? additionalPackageIds = null);

    /// <summary>
    /// Sectioned detail. <paramref name="sections"/> is a comma list of
    /// sig|methods|props|data|doc|rel|all; null/empty applies kind-aware defaults.
    /// </summary>
    Task<string> ExpandAsync(
        string packageId,
        IReadOnlyList<string> identifiers,
        string? sections = null,
        string? version = null,
        string? targetFramework = null,
        bool includePrerelease = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Package map. <paramref name="refresh"/> drops and rebuilds the index slice.
    /// </summary>
    /// <param name="additionalPackageIds">
    /// See <see cref="FindAsync"/> — same one-level, error-driven sibling-assembly mechanism.
    /// Widened results are cached under a distinct key and never overwrite the plain/latest index,
    /// so a bare nuget_outline(packageId) call is unaffected by a prior widened call.
    /// </param>
    Task<string> OutlineAsync(
        string packageId,
        string? @namespace = null,
        bool refresh = false,
        string? version = null,
        string? targetFramework = null,
        bool includePrerelease = false,
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? additionalPackageIds = null);
}
