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
        CancellationToken cancellationToken = default);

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

    /// <summary>Package map. <paramref name="refresh"/> drops and rebuilds the index slice.</summary>
    Task<string> OutlineAsync(
        string packageId,
        string? @namespace = null,
        bool refresh = false,
        string? version = null,
        string? targetFramework = null,
        bool includePrerelease = false,
        CancellationToken cancellationToken = default);
}
