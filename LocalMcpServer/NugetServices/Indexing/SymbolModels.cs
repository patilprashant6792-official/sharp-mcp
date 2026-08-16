namespace NuGetExplorer.Services.Indexing;

/// <summary>
/// Kind of an indexed symbol. Only Type and MethodGroup get their own Redis document —
/// properties/fields/events are folded into their declaring type's tokens and section fields.
/// Indexing every property is what makes large SDKs (50k+ members) unindexable.
/// </summary>
public enum SymbolKind
{
    Class,
    Interface,
    Enum,
    Struct,
    Delegate,
    MethodGroup
}

/// <summary>
/// Detail sections stored as independent hash fields, so expand retrieves exactly what was
/// asked for (HMGET) instead of one monolithic blob. All section content is PRE-RENDERED at
/// index time — reads are pure retrieval and assembly, no per-request formatting cost.
/// </summary>
public static class SymbolSections
{
    public const string Sig = "sig";        // ctors (types) / overload signatures (method groups)
    public const string Methods = "methods"; // method one-liners, overload counts baked in
    public const string Props = "props";     // property one-liners
    public const string Data = "data";       // fields + events + enum values
    public const string Doc = "doc";         // XML doc lite (JSON — the only structured section)
    public const string Rel = "rel";         // related symbol ids: "Name=sid Name=sid ..."
    public const string All = "all";

    public static readonly IReadOnlyList<string> Everything = new[] { Sig, Methods, Props, Data, Doc, Rel };

    /// <summary>Hash field name backing a section ("sig" → "d_sig"; "rel" is a display field, not prefixed).</summary>
    public static string FieldFor(string section) => section == Rel ? Rel : $"d_{section}";
}

/// <summary>One Redis HASH per symbol. Schema v4: sectioned detail fields replace the old JSON blob.</summary>
public sealed class SymbolDocument
{
    // Identity + display (returned by find via projection)
    public string Sid { get; init; } = string.Empty;
    public string PkgVer { get; init; } = string.Empty;
    public string Fqn { get; init; } = string.Empty;
    public string FqnTag { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    public string Ns { get; init; } = string.Empty;
    public string NsTag { get; init; } = string.Empty;
    public string Decl { get; init; } = string.Empty;
    public string DeclTag { get; init; } = string.Empty;
    public string Card { get; init; } = string.Empty;
    public double Prom { get; init; }

    // Search-only
    public string Tok { get; init; } = string.Empty;
    public string Summary { get; init; } = string.Empty;

    // Hypermedia: "Name=sid" pairs pointing at neighbour types (params/returns/props).
    public string Rel { get; init; } = string.Empty;

    // Sections (never indexed; retrieved individually via HMGET)
    public string DSig { get; init; } = string.Empty;
    public string DMethods { get; init; } = string.Empty;
    public string DProps { get; init; } = string.Empty;
    public string DData { get; init; } = string.Empty;
    public string DDoc { get; init; } = string.Empty;
}

/// <summary>Structured XML doc payload — the only section that stays JSON (needs key/value shape).</summary>
public sealed class XmlDocLite
{
    public string? Summary { get; set; }
    public string? Returns { get; set; }
    public string? Remarks { get; set; }
    public Dictionary<string, string> Params { get; set; } = new();
    public Dictionary<string, string> Exceptions { get; set; } = new();
}

/// <summary>Everything needed to atomically replace one package's slice of the index.</summary>
public sealed record PackageIndexPayload
{
    public string PkgVerTag { get; init; } = string.Empty;
    public string PackageId { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string TargetFramework { get; init; } = string.Empty;
    public IReadOnlyList<SymbolDocument> Documents { get; init; } = Array.Empty<SymbolDocument>();
    /// <summary>namespace (display form) → type count. Backs nuget_outline with a single HGETALL.</summary>
    public IReadOnlyDictionary<string, int> Facets { get; init; } = new Dictionary<string, int>();
}

public sealed class IndexState
{
    public string PackageId { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string TargetFramework { get; init; } = string.Empty;
    public int SchemaVersion { get; init; }
    public long SymbolCount { get; init; }
    public long TypeCount { get; init; }
    public DateTimeOffset IndexedAtUtc { get; init; }
}

public sealed class SymbolQuery
{
    public string PkgVerTag { get; init; } = string.Empty;
    /// <summary>Already-sanitised alphanumeric tokens. Empty = browse mode (sort by prominence).</summary>
    public IReadOnlyList<string> Tokens { get; init; } = Array.Empty<string>();
    public string? KindTag { get; init; }
    public string? NsTag { get; init; }
    public string? DeclTag { get; init; }
    public int Limit { get; init; } = 10;
    public int Candidates { get; init; } = 30;
}

/// <summary>A symbol read back from Redis. Sections holds only what the caller asked for.</summary>
public sealed class StoredSymbol
{
    public string Sid { get; init; } = string.Empty;
    public string Fqn { get; init; } = string.Empty;
    public string Ns { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    public string Card { get; init; } = string.Empty;
    public double Prom { get; init; }
    public double Relevance { get; set; }
    /// <summary>section name → pre-rendered content. Populated per request, only for requested sections.</summary>
    public IReadOnlyDictionary<string, string> Sections { get; init; } = new Dictionary<string, string>();
}

public sealed class SearchHits
{
    public long TotalResults { get; init; }
    public IReadOnlyList<StoredSymbol> Symbols { get; init; } = Array.Empty<StoredSymbol>();
}

public sealed record FacetBucket(string Namespace, long Count);

public sealed class PackageOutline
{
    public IndexState State { get; init; } = new();
    public IReadOnlyList<FacetBucket> Namespaces { get; init; } = Array.Empty<FacetBucket>();
}

/// <summary>Bound to configuration section "NuGetSymbolIndex". Every limit here is a token-budget control.</summary>
public sealed class SymbolIndexOptions
{
    public const string SectionName = "NuGetSymbolIndex";

    /// <summary>Bump to force a full rebuild of every package index after a shape change.</summary>
    public const int SchemaVersion = 4;

    public string IndexName { get; set; } = "idx:nsym";
    public string KeyPrefix { get; set; } = "nsym:";
    public string DefaultTargetFramework { get; set; } = "net10.0";
    public int TtlDays { get; set; } = 14;

    public int DefaultFindResults { get; set; } = 10;
    public int MaxFindResults { get; set; } = 25;
    public int CandidateMultiplier { get; set; } = 3;
    public int MaxExpandSymbols { get; set; } = 5;
    public int MaxOutlineNamespaces { get; set; } = 25;
    public int MaxPackageResults { get; set; } = 8;
    public int MaxRelatedPerSymbol { get; set; } = 12;

    /// <summary>Hard ceilings. Output is truncated at these regardless of result count.</summary>
    public int MaxFindOutputChars { get; set; } = 6000;
    public int MaxExpandOutputChars { get; set; } = 9000;
    public int MaxOutlineOutputChars { get; set; } = 2000;
    public int MaxPackagesOutputChars { get; set; } = 2500;

    public int MaxLinesPerSection { get; set; } = 60;
    public int MaxOverloadsPerExpand { get; set; } = 12;
    public int MaxCardChars { get; set; } = 170;
    public int MaxTokenFieldChars { get; set; } = 1200;

    public int SearchTimeoutMs { get; set; } = 4000;
    public int BuildLockSeconds { get; set; } = 900;
    public int WriteBatchSize { get; set; } = 500;
}

/// <summary>Single source of truth for key layout and RediSearch TAG normalisation.</summary>
public static class RedisSymbolKeys
{
    public static string Symbol(string prefix, string sid) => $"{prefix}{sid}";
    public static string Meta(string pkgVerTag) => $"nidx:{pkgVerTag}:meta";
    public static string Facets(string pkgVerTag) => $"nidx:{pkgVerTag}:facets";
    public static string Sids(string pkgVerTag) => $"nidx:{pkgVerTag}:sids";
    public static string BuildLock(string pkgVerTag) => $"nidx:{pkgVerTag}:lock";

    /// <summary>
    /// RediSearch TAG values treat ,.&lt;&gt;{}[]"':;!@#$%^&amp;*()-+=~ as special and require escaping.
    /// Normalising to [a-z0-9_] sidesteps every escaping bug at the cost of nothing —
    /// display names are carried separately in non-indexed hash fields.
    /// </summary>
    public static string Tag(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "_";
        Span<char> buffer = value.Length <= 256 ? stackalloc char[value.Length] : new char[value.Length];
        for (var i = 0; i < value.Length; i++)
        {
            var c = char.ToLowerInvariant(value[i]);
            buffer[i] = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') ? c : '_';
        }
        return new string(buffer);
    }

    public static string PkgVerTag(string packageId, string version, string targetFramework)
        => Tag($"{packageId}_{version}_{targetFramework}");
}
