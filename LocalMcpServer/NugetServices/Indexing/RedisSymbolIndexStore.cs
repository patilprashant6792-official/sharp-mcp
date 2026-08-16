using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NRedisStack;
using NRedisStack.RedisStackCommands;
using NRedisStack.Search;
using NRedisStack.Search.Aggregation;
using NRedisStack.Search.Literals.Enums;
using StackExchange.Redis;
using System.Globalization;

namespace NuGetExplorer.Services.Indexing;

public sealed class RedisSymbolIndexStore : ISymbolIndexStore
{
    private const string FieldSid = "sid";
    private const string FieldCard = "card";
    private const string FieldFqn = "fqn";
    private const string FieldNs = "ns";
    private const string FieldKind = "kind";
    private const string FieldProm = "prom";
    private const string FieldNsTag = "nstag";

    private static readonly string[] FindProjection =
        { FieldSid, FieldCard, FieldFqn, FieldNs, FieldKind, FieldProm };

    private static readonly RedisValue[] BaseDetailFields =
        { FieldSid, FieldCard, FieldFqn, FieldNs, FieldKind, FieldProm };

    private readonly IConnectionMultiplexer _redis;
    private readonly IDatabase _db;
    private readonly SearchCommands _ft;
    private readonly SymbolIndexOptions _options;
    private readonly ILogger<RedisSymbolIndexStore> _logger;
    private readonly SemaphoreSlim _indexInitGate = new(1, 1);
    private readonly TimeSpan _ttl;
    private volatile bool _indexReady;

    public RedisSymbolIndexStore(
        IConnectionMultiplexer redis,
        IOptions<SymbolIndexOptions> options,
        ILogger<RedisSymbolIndexStore> logger)
    {
        _redis = redis ?? throw new ArgumentNullException(nameof(redis));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _db = _redis.GetDatabase();
        _ft = _db.FT();
        _ttl = TimeSpan.FromDays(Math.Max(1, _options.TtlDays));
    }

    // ---------------------------------------------------------------------
    // Index lifecycle
    // ---------------------------------------------------------------------

    public async Task EnsureIndexAsync(CancellationToken cancellationToken = default)
    {
        if (_indexReady) return;

        await _indexInitGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_indexReady) return;

            var schema = new Schema()
                // Identifier tokens carry the signal; never stem them — "Completions" must not collapse to "complet".
                .AddTextField("tok", weight: 5.0, noStem: true)
                .AddTextField("name", weight: 3.0, noStem: true)
                // XML summaries are prose: stemming helps here.
                .AddTextField("summary", weight: 1.0)
                .AddTagField(FieldKind)
                .AddTagField(FieldNsTag)
                .AddTagField("decltag")
                .AddTagField("pkgver")
                .AddTagField("fqntag")
                .AddNumericField(FieldProm, sortable: true);

            var createParams = new FTCreateParams()
                .On(IndexDataType.HASH)
                .Prefix(new[] { _options.KeyPrefix })
                // Default stopwords ("in", "is", "no", "on", "it") are real identifier fragments here.
                .NoStopwords();

            try
            {
                await _ft.CreateAsync(_options.IndexName, createParams, schema).ConfigureAwait(false);
                _logger.LogInformation("Created RediSearch index {Index}", _options.IndexName);
            }
            catch (RedisServerException ex) when (ex.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogDebug("RediSearch index {Index} already exists", _options.IndexName);
            }
            catch (RedisServerException ex) when (
                ex.Message.Contains("unknown command", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("ERR unknown", StringComparison.OrdinalIgnoreCase))
            {
                throw new NotSupportedException(
                    "The Redis Query Engine (FT.* commands) is not available on the configured Redis server. " +
                    "NuGet symbol search requires Redis 8.0+ or a redis/redis-stack image. " +
                    "Verify with: redis-cli FT._LIST", ex);
            }

            _indexReady = true;
        }
        finally
        {
            _indexInitGate.Release();
        }
    }

    public async Task<IndexState?> GetStateAsync(string pkgVerTag, CancellationToken cancellationToken = default)
    {
        try
        {
            var entries = await _db.HashGetAllAsync(RedisSymbolKeys.Meta(pkgVerTag)).ConfigureAwait(false);
            if (entries.Length == 0) return null;

            var map = entries.ToDictionary(e => (string)e.Name!, e => (string?)e.Value ?? string.Empty, StringComparer.Ordinal);

            return new IndexState
            {
                PackageId = Read(map, "packageId"),
                Version = Read(map, "version"),
                TargetFramework = Read(map, "tfm"),
                SchemaVersion = ParseInt(Read(map, "schema")),
                SymbolCount = ParseLong(Read(map, "symbols")),
                TypeCount = ParseLong(Read(map, "types")),
                IndexedAtUtc = DateTimeOffset.TryParse(
                    Read(map, "indexedAt"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal, out var ts)
                    ? ts
                    : DateTimeOffset.MinValue
            };
        }
        catch (RedisException ex)
        {
            _logger.LogWarning(ex, "Failed to read index state for {PkgVer} — treating as not indexed", pkgVerTag);
            return null;
        }
    }

    public async Task<bool> TryAcquireBuildLockAsync(string pkgVerTag, CancellationToken cancellationToken = default)
    {
        try
        {
            return await _db.StringSetAsync(
                RedisSymbolKeys.BuildLock(pkgVerTag),
                Environment.MachineName,
                TimeSpan.FromSeconds(_options.BuildLockSeconds),
                When.NotExists).ConfigureAwait(false);
        }
        catch (RedisException ex)
        {
            _logger.LogWarning(ex, "Build lock acquisition failed for {PkgVer} — proceeding without lock", pkgVerTag);
            return true;
        }
    }

    public async Task ReleaseBuildLockAsync(string pkgVerTag, CancellationToken cancellationToken = default)
    {
        try
        {
            await _db.KeyDeleteAsync(RedisSymbolKeys.BuildLock(pkgVerTag)).ConfigureAwait(false);
        }
        catch (RedisException ex)
        {
            _logger.LogWarning(ex, "Build lock release failed for {PkgVer} — it will expire on its own", pkgVerTag);
        }
    }

    // ---------------------------------------------------------------------
    // Write
    // ---------------------------------------------------------------------

    public async Task ReplacePackageAsync(PackageIndexPayload payload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        await EnsureIndexAsync(cancellationToken).ConfigureAwait(false);

        await DropPackageAsync(payload.PkgVerTag, cancellationToken).ConfigureAwait(false);

        var sidsKey = RedisSymbolKeys.Sids(payload.PkgVerTag);
        var batchSize = Math.Max(50, _options.WriteBatchSize);
        var written = 0;

        foreach (var chunk in payload.Documents.Chunk(batchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var batch = _db.CreateBatch();
            var pending = new List<Task>(chunk.Length * 2 + 1);

            foreach (var doc in chunk)
            {
                var key = RedisSymbolKeys.Symbol(_options.KeyPrefix, doc.Sid);
                pending.Add(batch.HashSetAsync(key, ToHashEntries(doc)));
                pending.Add(batch.KeyExpireAsync(key, _ttl));
            }

            pending.Add(batch.SetAddAsync(sidsKey, chunk.Select(d => (RedisValue)d.Sid).ToArray()));

            batch.Execute();
            await Task.WhenAll(pending).ConfigureAwait(false);
            written += chunk.Length;
        }

        var metaKey = RedisSymbolKeys.Meta(payload.PkgVerTag);
        var facetKey = RedisSymbolKeys.Facets(payload.PkgVerTag);

        if (payload.Facets.Count > 0)
        {
            await _db.HashSetAsync(
                facetKey,
                payload.Facets.Select(kv => new HashEntry(kv.Key, kv.Value)).ToArray()).ConfigureAwait(false);
        }

        await _db.HashSetAsync(metaKey, new[]
        {
            new HashEntry("packageId", payload.PackageId),
            new HashEntry("version", payload.Version),
            new HashEntry("tfm", payload.TargetFramework),
            new HashEntry("schema", SymbolIndexOptions.SchemaVersion),
            new HashEntry("symbols", written),
            new HashEntry("types", payload.Facets.Values.Sum()),
            new HashEntry("indexedAt", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture))
        }).ConfigureAwait(false);

        await Task.WhenAll(
            _db.KeyExpireAsync(metaKey, _ttl),
            _db.KeyExpireAsync(facetKey, _ttl),
            _db.KeyExpireAsync(sidsKey, _ttl)).ConfigureAwait(false);

        _logger.LogInformation(
            "Indexed {Symbols} symbols across {Namespaces} namespaces for {PackageId}@{Version} ({Tfm})",
            written, payload.Facets.Count, payload.PackageId, payload.Version, payload.TargetFramework);
    }

    public async Task<long> DropPackageAsync(string pkgVerTag, CancellationToken cancellationToken = default)
    {
        var sidsKey = RedisSymbolKeys.Sids(pkgVerTag);
        long deleted = 0;

        try
        {
            var sids = await _db.SetMembersAsync(sidsKey).ConfigureAwait(false);

            foreach (var chunk in sids.Chunk(Math.Max(50, _options.WriteBatchSize)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var keys = chunk.Select(s => (RedisKey)RedisSymbolKeys.Symbol(_options.KeyPrefix, (string)s!)).ToArray();
                deleted += await _db.KeyDeleteAsync(keys).ConfigureAwait(false);
            }

            await _db.KeyDeleteAsync(new RedisKey[]
            {
                sidsKey,
                RedisSymbolKeys.Meta(pkgVerTag),
                RedisSymbolKeys.Facets(pkgVerTag)
            }).ConfigureAwait(false);
        }
        catch (RedisException ex)
        {
            _logger.LogWarning(ex, "Partial failure dropping index slice {PkgVer}", pkgVerTag);
        }

        return deleted;
    }

    // ---------------------------------------------------------------------
    // Read
    // ---------------------------------------------------------------------

    public async Task<SearchHits> SearchAsync(SymbolQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        await EnsureIndexAsync(cancellationToken).ConfigureAwait(false);

        var browseMode = query.Tokens.Count == 0;

        var q = new Query(BuildQueryString(query))
            .ReturnFields(FindProjection)
            .Limit(0, Math.Max(1, query.Candidates))
            .Timeout(_options.SearchTimeoutMs);

        if (browseMode)
        {
            // TF-IDF is meaningless for a wildcard query; fall back to the static prominence prior.
            q.SetSortBy(FieldProm, ascending: false);
        }
        else
        {
            q.SetWithScores(true);
        }

        SearchResult result;
        try
        {
            result = await _ft.SearchAsync(_options.IndexName, q).ConfigureAwait(false);
        }
        catch (RedisServerException ex)
        {
            _logger.LogError(ex, "FT.SEARCH failed for {PkgVer}: {Query}", query.PkgVerTag, q.QueryString);
            throw new InvalidOperationException(
                $"Symbol search failed. Query: {q.QueryString}. Server said: {ex.Message}", ex);
        }

        var symbols = result.Documents.Select(ToSearchSymbol).ToList();

        if (!browseMode)
        {
            // Blend lexical relevance with the prominence prior client-side rather than relying on
            // SCORE_FIELD semantics. Deterministic, inspectable, and degrades to prom ordering if
            // the server returns uniform scores.
            foreach (var s in symbols)
            {
                s.Relevance = Math.Max(s.Relevance, 0.0001) * (1.0 + (s.Prom / 100.0));
            }
            symbols = symbols.OrderByDescending(s => s.Relevance).ToList();
        }

        return new SearchHits
        {
            TotalResults = result.TotalResults,
            Symbols = symbols.Take(Math.Max(1, query.Limit)).ToList()
        };
    }

    public async Task<IReadOnlyList<FacetBucket>> FacetAsync(SymbolQuery query, CancellationToken cancellationToken = default)
    {
        try
        {
            await EnsureIndexAsync(cancellationToken).ConfigureAwait(false);

            var request = new AggregationRequest(BuildQueryString(query))
                .GroupBy($"@{FieldNsTag}", Reducers.Count().As("n"))
                .SortBy(new SortedField("@n", SortedField.SortOrder.DESC))
                .Limit(0, _options.MaxOutlineNamespaces)
                .Timeout(_options.SearchTimeoutMs);

            var aggregation = await _ft.AggregateAsync(_options.IndexName, request).ConfigureAwait(false);

            // nstag is normalised; map it back to the display namespace via the precomputed facet hash.
            var display = await LoadDisplayNamespacesAsync(query.PkgVerTag).ConfigureAwait(false);

            var buckets = new List<FacetBucket>();
            var rowCount = (int)Math.Min(aggregation.TotalResults, _options.MaxOutlineNamespaces);
            for (var i = 0; i < rowCount; i++)
            {
                var row = aggregation.GetRow(i);
                if (!row.ContainsKey(FieldNsTag)) continue;
                var tag = row.GetString(FieldNsTag) ?? string.Empty;
                var count = row.ContainsKey("n") ? row.GetLong("n") : 0;
                buckets.Add(new FacetBucket(display.GetValueOrDefault(tag, tag), count));
            }

            return buckets;
        }
        catch (Exception ex)
        {
            // Facets are a refinement affordance, not the answer. Never let them fail a search.
            _logger.LogWarning(ex, "Facet aggregation failed for {PkgVer} — returning search results without facets", query.PkgVerTag);
            return Array.Empty<FacetBucket>();
        }
    }

    public async Task<IReadOnlyList<StoredSymbol>> GetBySidsAsync(
        IReadOnlyCollection<string> sids,
        IReadOnlyCollection<string> sections,
        CancellationToken cancellationToken = default)
    {
        if (sids is null || sids.Count == 0) return Array.Empty<StoredSymbol>();

        // HMGET exactly: identity fields + the requested section fields. Nothing else leaves Redis.
        var sectionList = (sections is null || sections.Count == 0)
            ? Array.Empty<string>()
            : sections.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        var fields = new RedisValue[BaseDetailFields.Length + sectionList.Length];
        BaseDetailFields.CopyTo(fields, 0);
        for (var i = 0; i < sectionList.Length; i++)
        {
            fields[BaseDetailFields.Length + i] = SymbolSections.FieldFor(sectionList[i]);
        }

        var orderedSids = sids.Distinct(StringComparer.Ordinal).ToArray();
        var tasks = orderedSids
            .Select(sid => _db.HashGetAsync(RedisSymbolKeys.Symbol(_options.KeyPrefix, sid), fields))
            .ToArray();

        var rows = await Task.WhenAll(tasks).ConfigureAwait(false);

        var results = new List<StoredSymbol>(rows.Length);
        for (var r = 0; r < rows.Length; r++)
        {
            var row = rows[r];
            if (row.Length == 0 || row[0].IsNullOrEmpty) continue;

            var sectionValues = new Dictionary<string, string>(sectionList.Length, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < sectionList.Length; i++)
            {
                var value = row[BaseDetailFields.Length + i];
                if (!value.IsNullOrEmpty) sectionValues[sectionList[i]] = (string)value!;
            }

            results.Add(new StoredSymbol
            {
                Sid = (string?)row[0] ?? string.Empty,
                Card = (string?)row[1] ?? string.Empty,
                Fqn = (string?)row[2] ?? string.Empty,
                Ns = (string?)row[3] ?? string.Empty,
                Kind = (string?)row[4] ?? string.Empty,
                Prom = row[5].TryParse(out double p) ? p : 0,
                Sections = sectionValues
            });
        }

        return results;
    }

    public async Task<IReadOnlyList<StoredSymbol>> ResolveByNameAsync(
        string pkgVerTag, string identifier, int limit,
        IReadOnlyCollection<string> sections,
        CancellationToken cancellationToken = default)
    {
        await EnsureIndexAsync(cancellationToken).ConfigureAwait(false);

        var exactTag = RedisSymbolKeys.Tag(identifier);
        var exact = new Query($"@pkgver:{{{pkgVerTag}}} @fqntag:{{{exactTag}}}")
            .ReturnFields(new[] { FieldSid })
            .Limit(0, Math.Max(1, limit))
            .Timeout(_options.SearchTimeoutMs);

        var hits = await _ft.SearchAsync(_options.IndexName, exact).ConfigureAwait(false);

        if (hits.TotalResults == 0)
        {
            // Fall back to a name search so callers can pass "ChatClient.CompleteChatAsync"
            // without knowing the full namespace.
            var tokens = SymbolText.Tokenize(identifier).Take(6).ToList();
            if (tokens.Count == 0) return Array.Empty<StoredSymbol>();

            var fallback = new SymbolQuery
            {
                PkgVerTag = pkgVerTag,
                Tokens = tokens,
                Limit = limit,
                Candidates = limit * 2
            };
            var found = await SearchAsync(fallback, cancellationToken).ConfigureAwait(false);
            return await GetBySidsAsync(found.Symbols.Select(s => s.Sid).ToArray(), sections, cancellationToken).ConfigureAwait(false);
        }

        var sids = hits.Documents
            .Select(d => d.GetProperties().FirstOrDefault(p => p.Key == FieldSid).Value)
            .Where(v => !v.IsNullOrEmpty)
            .Select(v => (string)v!)
            .ToArray();

        return await GetBySidsAsync(sids, sections, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PackageOutline?> GetOutlineAsync(string pkgVerTag, CancellationToken cancellationToken = default)
    {
        var state = await GetStateAsync(pkgVerTag, cancellationToken).ConfigureAwait(false);
        if (state is null) return null;

        var entries = await _db.HashGetAllAsync(RedisSymbolKeys.Facets(pkgVerTag)).ConfigureAwait(false);

        var namespaces = entries
            .Select(e => new FacetBucket((string)e.Name!, e.Value.TryParse(out long c) ? c : 0))
            .OrderByDescending(b => b.Count)
            .ThenBy(b => b.Namespace, StringComparer.Ordinal)
            .ToList();

        return new PackageOutline { State = state, Namespaces = namespaces };
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    /// <summary>
    /// Tokens are pre-sanitised to [a-z0-9] by <see cref="SymbolText.Tokenize"/>, so no RediSearch
    /// escaping is required. Each token expands to prefix + (for longer tokens) fuzzy match,
    /// OR-ed together for recall; TAG filters are AND-ed for precision.
    /// </summary>
    private static string BuildQueryString(SymbolQuery query)
    {
        var parts = new List<string> { $"@pkgver:{{{query.PkgVerTag}}}" };

        if (!string.IsNullOrEmpty(query.KindTag)) parts.Add($"@kind:{{{query.KindTag}}}");
        if (!string.IsNullOrEmpty(query.NsTag)) parts.Add($"@nstag:{{{query.NsTag}}}");
        if (!string.IsNullOrEmpty(query.DeclTag)) parts.Add($"@decltag:{{{query.DeclTag}}}");

        if (query.Tokens.Count == 0)
        {
            // A bare TAG-filter clause (no free-text term) already matches every document
            // satisfying the filters — RediSearch does not accept an explicit "*" appended
            // after a filter clause as a combinable match-all term; it errors as a malformed
            // query. Omitting it entirely is both valid syntax and the correct semantics.
            return string.Join(' ', parts);
        }

        var alternatives = new List<string>(query.Tokens.Count * 2);
        foreach (var token in query.Tokens)
        {
            alternatives.Add(token.Length >= 3 ? $"{token}*" : token);
            if (token.Length >= 5) alternatives.Add($"%{token}%");
        }

        parts.Add($"({string.Join('|', alternatives)})");
        return string.Join(' ', parts);
    }

    private async Task<Dictionary<string, string>> LoadDisplayNamespacesAsync(string pkgVerTag)
    {
        var entries = await _db.HashGetAllAsync(RedisSymbolKeys.Facets(pkgVerTag)).ConfigureAwait(false);
        var map = new Dictionary<string, string>(entries.Length, StringComparer.Ordinal);
        foreach (var e in entries)
        {
            var display = (string)e.Name!;
            map[RedisSymbolKeys.Tag(display)] = display;
        }
        return map;
    }

    /// <summary>Empty sections are omitted entirely — Redis hash fields with empty values still cost bytes and reads.</summary>
    private static HashEntry[] ToHashEntries(SymbolDocument doc)
    {
        var entries = new List<HashEntry>(18)
        {
            new(FieldSid, doc.Sid),
            new("pkgver", doc.PkgVer),
            new(FieldFqn, doc.Fqn),
            new("fqntag", doc.FqnTag),
            new("name", doc.Name),
            new("tok", doc.Tok),
            new(FieldKind, doc.Kind),
            new(FieldNs, doc.Ns),
            new(FieldNsTag, doc.NsTag),
            new("decl", doc.Decl),
            new("decltag", doc.DeclTag),
            new("summary", doc.Summary),
            new(FieldCard, doc.Card),
            new(FieldProm, doc.Prom)
        };

        if (doc.Rel.Length > 0) entries.Add(new HashEntry(SymbolSections.FieldFor(SymbolSections.Rel), doc.Rel));
        if (doc.DSig.Length > 0) entries.Add(new HashEntry(SymbolSections.FieldFor(SymbolSections.Sig), doc.DSig));
        if (doc.DMethods.Length > 0) entries.Add(new HashEntry(SymbolSections.FieldFor(SymbolSections.Methods), doc.DMethods));
        if (doc.DProps.Length > 0) entries.Add(new HashEntry(SymbolSections.FieldFor(SymbolSections.Props), doc.DProps));
        if (doc.DData.Length > 0) entries.Add(new HashEntry(SymbolSections.FieldFor(SymbolSections.Data), doc.DData));
        if (doc.DDoc.Length > 0) entries.Add(new HashEntry(SymbolSections.FieldFor(SymbolSections.Doc), doc.DDoc));

        return entries.ToArray();
    }

    private static StoredSymbol ToSearchSymbol(Document document)
    {
        var props = document.GetProperties()
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

        return new StoredSymbol
        {
            Sid = GetString(props, FieldSid),
            Card = GetString(props, FieldCard),
            Fqn = GetString(props, FieldFqn),
            Ns = GetString(props, FieldNs),
            Kind = GetString(props, FieldKind),
            Prom = double.TryParse(GetString(props, FieldProm), NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : 0,
            Relevance = document.Score
        };
    }

    private static string GetString(IReadOnlyDictionary<string, RedisValue> props, string key)
        => props.TryGetValue(key, out var v) && !v.IsNullOrEmpty ? (string)v! : string.Empty;

    private static string Read(IReadOnlyDictionary<string, string> map, string key)
        => map.TryGetValue(key, out var v) ? v : string.Empty;

    private static int ParseInt(string value)
        => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : 0;

    private static long ParseLong(string value)
        => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : 0;
}
