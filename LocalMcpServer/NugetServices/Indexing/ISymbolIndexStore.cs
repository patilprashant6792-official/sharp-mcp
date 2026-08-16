namespace NuGetExplorer.Services.Indexing;

/// <summary>
/// Redis-backed symbol index. All reads are bounded by construction: search returns at most
/// <c>SymbolQuery.Candidates</c> documents projecting only display fields, and detail reads
/// HMGET only the requested sections — retrieval cost is O(what was asked for).
/// </summary>
public interface ISymbolIndexStore
{
    /// <summary>Idempotent FT.CREATE. Throws <see cref="NotSupportedException"/> when the Redis Query Engine is absent.</summary>
    Task EnsureIndexAsync(CancellationToken cancellationToken = default);

    Task<IndexState?> GetStateAsync(string pkgVerTag, CancellationToken cancellationToken = default);

    Task<bool> TryAcquireBuildLockAsync(string pkgVerTag, CancellationToken cancellationToken = default);

    Task ReleaseBuildLockAsync(string pkgVerTag, CancellationToken cancellationToken = default);

    /// <summary>Drops any previous slice for the package, then writes the new one in pipelined batches.</summary>
    Task ReplacePackageAsync(PackageIndexPayload payload, CancellationToken cancellationToken = default);

    Task<SearchHits> SearchAsync(SymbolQuery query, CancellationToken cancellationToken = default);

    /// <summary>Namespace facets for a query. Returns empty on any engine error — facets are an optimisation, never a hard dependency.</summary>
    Task<IReadOnlyList<FacetBucket>> FacetAsync(SymbolQuery query, CancellationToken cancellationToken = default);

    /// <summary>Direct id lookup. Only the named sections are fetched from each symbol's hash.</summary>
    Task<IReadOnlyList<StoredSymbol>> GetBySidsAsync(
        IReadOnlyCollection<string> sids,
        IReadOnlyCollection<string> sections,
        CancellationToken cancellationToken = default);

    /// <summary>Resolves a fully-qualified or partial name back to symbols, so callers can pass names instead of opaque ids.</summary>
    Task<IReadOnlyList<StoredSymbol>> ResolveByNameAsync(
        string pkgVerTag,
        string identifier,
        int limit,
        IReadOnlyCollection<string> sections,
        CancellationToken cancellationToken = default);

    Task<PackageOutline?> GetOutlineAsync(string pkgVerTag, CancellationToken cancellationToken = default);

    Task<long> DropPackageAsync(string pkgVerTag, CancellationToken cancellationToken = default);
}
