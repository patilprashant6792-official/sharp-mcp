using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NuGetExplorer.Extensions;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NuGetExplorer.Services.Indexing;

/// <summary>Identifier tokenisation shared by the indexer and the query path — they must agree exactly.</summary>
public static partial class SymbolText
{
    [GeneratedRegex(@"[A-Z]+(?![a-z])|[A-Z][a-z0-9]*|[a-z]+|[0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierParts();

    /// <summary>Splits "CompleteChatAsync" → complete, chat, async, completechatasync. Output is ALWAYS [a-z0-9] —
    /// callers (query building in particular) depend on this to skip RediSearch escaping entirely.</summary>
    public static IEnumerable<string> Tokenize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) yield break;

        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var rawSegment in value.Split(new[] { '.', '_', '`', '<', '>', '[', ']', ',', '(', ')', ' ', '?', '&', '*', ':' },
                                                StringSplitOptions.RemoveEmptyEntries))
        {
            // Strip anything outside [a-z0-9] before yielding the whole-segment token — the previous
            // version only lower-cased this branch, so punctuation (hyphens, quotes, etc.) reached the
            // FT.SEARCH query string unescaped and RediSearch treated it as query syntax ("-" is its
            // NOT operator), throwing a parse error on any hyphenated search term or name lookup.
            var whole = Sanitize(rawSegment);
            if (whole.Length >= 2 && seen.Add(whole)) yield return whole;

            foreach (Match m in IdentifierParts().Matches(rawSegment))
            {
                var part = m.Value.ToLowerInvariant();
                if (part.Length >= 2 && seen.Add(part)) yield return part;
            }
        }
    }

    private static string Sanitize(string segment)
    {
        Span<char> buffer = segment.Length <= 256 ? stackalloc char[segment.Length] : new char[segment.Length];
        var len = 0;
        foreach (var c in segment)
        {
            var lower = char.ToLowerInvariant(c);
            if ((lower >= 'a' && lower <= 'z') || (lower >= '0' && lower <= '9')) buffer[len++] = lower;
        }
        return new string(buffer[..len]);
    }
}

/// <summary>
/// Converts a loaded <see cref="PackageMetadata"/> into indexable symbol documents (schema v4).
///
/// Three deliberate decisions:
///  1. Only types and method-groups become documents. Properties/fields/events are folded into
///     their declaring type's token field (searchable) and section fields (expandable). Indexing
///     every property is what makes DTO-heavy SDKs unindexable.
///  2. Prominence is derived from the public signature graph — how many other types mention this
///     type in a return/parameter/property/field position. No extra reflection pass needed.
///  3. HYPERMEDIA: the same signature graph yields each symbol's neighbour set, stored as
///     "Name=sid" pairs in the rel field. Expand responses surface these ids so the agent's next
///     hop is a direct key lookup — no repeat search, no ranking, no wasted candidates.
/// </summary>
public sealed class SymbolDocumentFactory
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    private static readonly Regex EntryPointName =
        new(@"(Client|Builder|Factory|Provider|Service|Extensions|Options|Context|Manager|Handler)$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex NoiseName =
        new(@"(^_|^<|Internal|Impl$|Base$|Helper$|Attribute$|EventArgs$)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ActionMethodName =
        new(@"^(Create|Get|Send|Complete|Add|Use|Build|Execute|Run|Start|Open|Connect|Parse|From|With|Set|Query|List|Read|Write|Upload|Download)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex DottedName =
        new(@"[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly SymbolIndexOptions _options;
    private readonly ILogger<SymbolDocumentFactory> _logger;

    public SymbolDocumentFactory(IOptions<SymbolIndexOptions> options, ILogger<SymbolDocumentFactory> logger)
    {
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public PackageIndexPayload Build(
        string packageId,
        string version,
        string targetFramework,
        PackageMetadata metadata,
        IReadOnlyDictionary<string, XmlDocEntry>? xmlDocs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        ArgumentNullException.ThrowIfNull(metadata);

        var pkgVerTag = RedisSymbolKeys.PkgVerTag(packageId, version, targetFramework);
        var docLookup = new XmlDocLookup(xmlDocs);

        var allTypes = metadata.MetadataByNamespace
            .SelectMany(kv => kv.Value.Types.Select(t => (Namespace: kv.Key, Type: t)))
            .Where(x => !string.IsNullOrWhiteSpace(x.Type.TypeName))
            .ToList();

        var knownTypeNames = new HashSet<string>(
            allTypes.Select(x => SimpleName(x.Type.TypeName)), StringComparer.Ordinal);

        var inbound = BuildInboundReferenceGraph(allTypes, knownTypeNames);

        // PASS 1 — every type's sid must exist before rel fields can point at it.
        var sidByTypeName = new Dictionary<string, string>(allTypes.Count, StringComparer.Ordinal);
        foreach (var (ns, type) in allTypes)
        {
            sidByTypeName.TryAdd(SimpleName(type.TypeName), BuildSid(pkgVerTag, $"{ns}.{type.TypeName}"));
        }

        // PASS 2 — build documents with rel links resolved.
        var documents = new List<SymbolDocument>(allTypes.Count * 3);
        var facets = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var (ns, type) in allTypes)
        {
            try
            {
                facets[ns] = facets.GetValueOrDefault(ns) + 1;

                var typeProm = ScoreType(type, inbound, docLookup, ns);
                documents.Add(BuildTypeDocument(pkgVerTag, ns, type, typeProm, docLookup, knownTypeNames, sidByTypeName));
                documents.AddRange(BuildMethodDocuments(pkgVerTag, ns, type, typeProm, docLookup, knownTypeNames, sidByTypeName));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Skipping type {Namespace}.{Type} during indexing", ns, type.TypeName);
            }
        }

        return new PackageIndexPayload
        {
            PkgVerTag = pkgVerTag,
            PackageId = packageId,
            Version = version,
            TargetFramework = targetFramework,
            Documents = documents,
            Facets = facets
        };
    }

    // ---------------------------------------------------------------------
    // Prominence + neighbour graph
    // ---------------------------------------------------------------------

    /// <summary>
    /// Counts, for each type, how many *distinct other types* reference it anywhere in their public
    /// signature surface. This is the dominant ranking signal: it is what makes ChatClient outrank
    /// two hundred model DTOs without any hand-maintained allowlist.
    /// </summary>
    private static Dictionary<string, int> BuildInboundReferenceGraph(
        IReadOnlyList<(string Namespace, TypeMetadata Type)> allTypes,
        HashSet<string> knownTypeNames)
    {
        var inbound = new Dictionary<string, int>(knownTypeNames.Count, StringComparer.Ordinal);

        foreach (var (_, type) in allTypes)
        {
            var referenced = CollectNeighbours(type, knownTypeNames);
            referenced.Remove(SimpleName(type.TypeName)); // self-references say nothing about centrality

            foreach (var name in referenced)
            {
                inbound[name] = inbound.GetValueOrDefault(name) + 1;
            }
        }

        return inbound;
    }

    /// <summary>All in-package type names appearing anywhere in this type's public signature surface.</summary>
    private static HashSet<string> CollectNeighbours(TypeMetadata type, HashSet<string> known)
    {
        var referenced = new HashSet<string>(StringComparer.Ordinal);

        foreach (var m in type.Methods)
        {
            CollectTypeNames(m.ReturnType, known, referenced);
            foreach (var p in m.Parameters) CollectTypeNames(p.ParameterType, known, referenced);
        }
        foreach (var p in type.Properties) CollectTypeNames(p.PropertyType, known, referenced);
        foreach (var f in type.Fields) CollectTypeNames(f.FieldType, known, referenced);
        foreach (var c in type.Constructors)
            foreach (var p in c.Parameters) CollectTypeNames(p.ParameterType, known, referenced);

        return referenced;
    }

    private static void CollectTypeNames(string? raw, HashSet<string> known, HashSet<string> sink)
    {
        if (string.IsNullOrEmpty(raw)) return;

        foreach (Match m in DottedName.Matches(raw))
        {
            var simple = SimpleName(m.Value);
            if (simple.Length > 0 && known.Contains(simple)) sink.Add(simple);
        }
    }

    /// <summary>Renders "Name=sid Name=sid …" capped at MaxRelatedPerSymbol, self excluded.</summary>
    private string BuildRelField(
        IEnumerable<string> neighbourNames,
        string selfSimpleName,
        IReadOnlyDictionary<string, string> sidByTypeName)
    {
        var builder = new StringBuilder(160);
        var count = 0;

        foreach (var name in neighbourNames.OrderBy(n => n, StringComparer.Ordinal))
        {
            if (count >= _options.MaxRelatedPerSymbol) break;
            if (name.Equals(selfSimpleName, StringComparison.Ordinal)) continue;
            if (!sidByTypeName.TryGetValue(name, out var sid)) continue;

            if (builder.Length > 0) builder.Append(' ');
            builder.Append(name).Append('=').Append(sid);
            count++;
        }

        return builder.ToString();
    }

    private double ScoreType(
        TypeMetadata type,
        IReadOnlyDictionary<string, int> inbound,
        XmlDocLookup docs,
        string ns)
    {
        var simple = SimpleName(type.TypeName);
        var refs = inbound.GetValueOrDefault(simple);
        var publicMethodCount = type.Methods.Count(m => IsPublic(m.Visibility));

        var score = 100.0;

        // Inbound references reward types other types point AT — good for locating important
        // DATA shapes, but it systematically over-ranks widely-threaded parameter/options bags
        // (e.g. a "RequestConditions" type passed to forty different client methods scores huge
        // on this alone). Method-surface size is the actual signal for "is this an entry point" —
        // a client/service type is characterised by exposing many operations, not by appearing in
        // many other signatures. Both terms stay, but method count is now weighted to dominate for
        // genuine API surfaces instead of being an afterthought behind a flat +18 constructor bonus.
        score += 8.0 * Math.Log2(1 + refs);
        score += Math.Min(45.0, publicMethodCount * 0.65);

        if (type.Constructors.Any(c => IsPublic(c.Visibility))) score += 12;
        if (EntryPointName.IsMatch(simple)) score += 12;
        if (docs.ForType(ns, type.TypeName)?.Summary is { Length: > 0 }) score += 10;
        if (type.Methods.Any(m => m.IsStatic && (m.ReturnType?.Contains(simple, StringComparison.Ordinal) ?? false))) score += 8;

        if (NoiseName.IsMatch(simple)) score -= 30;
        if (type.Kind == TypeKind.Enum) score -= 15;
        if (publicMethodCount == 0 && type.Properties.Count == 0 && type.Constructors.Count == 0) score -= 25;

        return Math.Clamp(score, 1.0, 400.0);
    }

    private static double ScoreMethod(MethodSignature method, double typeProm, XmlDocEntry? doc)
    {
        var score = typeProm * 0.6;
        if (ActionMethodName.IsMatch(method.Name)) score += 8;
        if (method.Name.EndsWith("Async", StringComparison.Ordinal)) score += 5;
        if (doc?.Summary is { Length: > 0 }) score += 8;
        if (method.IsStatic) score += 3;
        return Math.Clamp(score, 1.0, 400.0);
    }

    // ---------------------------------------------------------------------
    // Document construction — all sections pre-rendered here, once
    // ---------------------------------------------------------------------

    private SymbolDocument BuildTypeDocument(
        string pkgVerTag, string ns, TypeMetadata type, double prom, XmlDocLookup docs,
        HashSet<string> knownTypeNames, IReadOnlyDictionary<string, string> sidByTypeName)
    {
        var fqn = $"{ns}.{type.TypeName}";
        var simple = SimpleName(type.TypeName);
        var doc = docs.ForType(ns, type.TypeName);
        var summary = Truncate(doc?.Summary, 220);
        var maxLines = Math.Max(1, _options.MaxLinesPerSection);

        var sig = JoinLines(type.Constructors
            .Where(c => IsPublic(c.Visibility))
            .Select(c => $"{simple}({FormatParameters(c.Parameters)})"), maxLines);

        var methods = JoinLines(type.Methods
            .Where(m => IsPublic(m.Visibility))
            .GroupBy(m => m.Name, StringComparer.Ordinal)
            .Select(g => g.Count() > 1
                ? $"{FormatMethod(g.First())}   // +{g.Count() - 1} overloads"
                : FormatMethod(g.First()))
            .OrderBy(s => s, StringComparer.Ordinal), maxLines);

        var props = JoinLines(type.Properties
            .Where(p => IsPublic(p.Visibility))
            .Select(p => $"{p.PropertyType.SimplifyTypeName()} {p.Name} {{ {(p.CanRead ? "get; " : "")}{(p.CanWrite ? "set; " : "")}}}"), maxLines);

        var data = type.Kind == TypeKind.Enum
            ? JoinLines(type.Fields
                .Where(f => f.IsStatic && IsPublic(f.Visibility))
                .Select(f => f.Name), maxLines)
            : JoinLines(type.Fields
                .Where(f => IsPublic(f.Visibility))
                .Select(f => $"{f.FieldType.SimplifyTypeName()} {f.Name}")
                .Concat(type.Events
                    .Where(e => IsPublic(e.Visibility))
                    .Select(e => $"event {e.EventType.SimplifyTypeName()} {e.Name}")), maxLines);

        var rel = BuildRelField(CollectNeighbours(type, knownTypeNames), simple, sidByTypeName);

        var tok = BuildTokenField(
            SymbolText.Tokenize(type.TypeName)
                .Concat(SymbolText.Tokenize(ns))
                .Concat(type.Properties.Take(80).SelectMany(p => SymbolText.Tokenize(p.Name)))
                .Concat(type.Methods.Take(120).SelectMany(m => SymbolText.Tokenize(m.Name))));

        return new SymbolDocument
        {
            Sid = BuildSid(pkgVerTag, fqn),
            PkgVer = pkgVerTag,
            Fqn = fqn,
            FqnTag = RedisSymbolKeys.Tag(fqn),
            Name = type.TypeName,
            Tok = tok,
            Kind = RedisSymbolKeys.Tag(type.Kind.ToString()),
            Ns = ns,
            NsTag = RedisSymbolKeys.Tag(ns),
            Decl = string.Empty,
            DeclTag = "_",
            Summary = summary,
            Card = BuildTypeCard(type, fqn, summary),
            Prom = Math.Round(prom, 2),
            Rel = rel,
            DSig = sig,
            DMethods = methods,
            DProps = props,
            DData = data,
            DDoc = SerializeDoc(doc)
        };
    }

    private IEnumerable<SymbolDocument> BuildMethodDocuments(
        string pkgVerTag, string ns, TypeMetadata type, double typeProm, XmlDocLookup docs,
        HashSet<string> knownTypeNames, IReadOnlyDictionary<string, string> sidByTypeName)
    {
        var declaringSimple = SimpleName(type.TypeName);

        foreach (var group in type.Methods
                     .Where(m => IsPublic(m.Visibility))
                     .GroupBy(m => m.Name, StringComparer.Ordinal))
        {
            var representative = group.First();
            var fqn = $"{ns}.{type.TypeName}.{group.Key}";
            var doc = docs.ForMethod(ns, type.TypeName, group.Key);
            var summary = Truncate(doc?.Summary, 220);

            var sig = JoinLines(
                group.Select(FormatMethod).OrderBy(s => s.Length),
                Math.Max(1, _options.MaxOverloadsPerExpand));

            // Neighbours of a method group: its own param/return types, plus the declaring type.
            var neighbours = new HashSet<string>(StringComparer.Ordinal) { declaringSimple };
            foreach (var m in group)
            {
                CollectTypeNames(m.ReturnType, knownTypeNames, neighbours);
                foreach (var p in m.Parameters) CollectTypeNames(p.ParameterType, knownTypeNames, neighbours);
            }
            var rel = BuildRelField(neighbours, group.Key, sidByTypeName);

            var tok = BuildTokenField(
                SymbolText.Tokenize(group.Key)
                    .Concat(SymbolText.Tokenize(type.TypeName))
                    .Concat(group.SelectMany(m => m.Parameters).Take(24)
                        .SelectMany(p => SymbolText.Tokenize(p.ParameterType.SimplifyTypeName()))));

            var card = Truncate(
                $"{declaringSimple}.{FormatMethod(representative)}" +
                (group.Count() > 1 ? $" (+{group.Count() - 1})" : string.Empty),
                _options.MaxCardChars);

            yield return new SymbolDocument
            {
                Sid = BuildSid(pkgVerTag, fqn),
                PkgVer = pkgVerTag,
                Fqn = fqn,
                FqnTag = RedisSymbolKeys.Tag(fqn),
                Name = group.Key,
                Tok = tok,
                Kind = RedisSymbolKeys.Tag(nameof(SymbolKind.MethodGroup)),
                Ns = ns,
                NsTag = RedisSymbolKeys.Tag(ns),
                Decl = type.TypeName,
                DeclTag = RedisSymbolKeys.Tag(type.TypeName),
                Summary = summary,
                Card = card,
                Prom = Math.Round(ScoreMethod(representative, typeProm, doc), 2),
                Rel = rel,
                DSig = sig,
                DDoc = SerializeDoc(doc)
            };
        }
    }

    private string BuildTypeCard(TypeMetadata type, string fqn, string summary)
    {
        var keyword = type.Kind switch
        {
            TypeKind.Interface => "interface",
            TypeKind.Enum => "enum",
            TypeKind.Struct => "struct",
            TypeKind.Delegate => "delegate",
            _ => "class"
        };

        var counts = string.Join(", ", new[]
        {
            type.Kind == TypeKind.Enum
                ? (type.Fields.Count(f => f.IsStatic) is var vals and > 0 ? $"{vals} values" : null)
                : (type.Constructors.Count(c => IsPublic(c.Visibility)) is var ctors and > 0 ? $"{ctors} ctor" : null),
            type.Kind != TypeKind.Enum && type.Methods.Count(m => IsPublic(m.Visibility)) is var methods and > 0 ? $"{methods} methods" : null,
            type.Kind != TypeKind.Enum && type.Properties.Count(p => IsPublic(p.Visibility)) is var props and > 0 ? $"{props} props" : null
        }.Where(s => s is not null));

        var card = $"{keyword} {fqn}";
        if (counts.Length > 0) card += $" — {counts}";
        if (summary.Length > 0) card += $" · {summary}";

        return Truncate(card, _options.MaxCardChars);
    }

    private string BuildTokenField(IEnumerable<string> tokens)
    {
        var builder = new StringBuilder(256);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var token in tokens)
        {
            if (!seen.Add(token)) continue;
            if (builder.Length + token.Length + 1 > _options.MaxTokenFieldChars) break;
            if (builder.Length > 0) builder.Append(' ');
            builder.Append(token);
        }

        return builder.ToString();
    }

    // ---------------------------------------------------------------------
    // Small helpers
    // ---------------------------------------------------------------------

    private static string BuildSid(string pkgVerTag, string fqn)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{pkgVerTag}|{fqn}"));
        return Convert.ToHexString(bytes, 0, 6).ToLowerInvariant(); // 12 hex chars — collision-free at package scale
    }

    private static bool IsPublic(string? visibility)
        => string.IsNullOrEmpty(visibility) || visibility.Equals("public", StringComparison.OrdinalIgnoreCase);

    private static string SimpleName(string typeName)
    {
        var name = typeName;
        var tick = name.IndexOf('`');
        if (tick > 0) name = name[..tick];
        // TypeName now comes pre-rendered through SimplifyTypeName ("SyntaxList<T>" rather
        // than the raw "SyntaxList`1"), so the generic-argument suffix needs stripping too —
        // this must match the bare base name that reference-side matching in
        // CollectTypeNames/CollectNeighbours resolves to, or generic types silently drop out
        // of the inbound-reference graph, the rel hypermedia links, and prominence scoring.
        var angle = name.IndexOf('<');
        if (angle > 0) name = name[..angle];
        var dot = name.LastIndexOf('.');
        return dot >= 0 ? name[(dot + 1)..] : name;
    }

    private static string FormatMethod(MethodSignature method)
        => $"{method.Name}({FormatParameters(method.Parameters)}) → {method.ReturnType.SimplifyTypeName()}";

    private static string FormatParameters(IEnumerable<ParameterInfo> parameters)
        => string.Join(", ", parameters.Select(p => p.ParameterType.SimplifyTypeName()));

    /// <summary>Newline-joins at most <paramref name="maxLines"/> items; appends an elision marker with the true remainder.</summary>
    private static string JoinLines(IEnumerable<string> lines, int maxLines)
    {
        var taken = new List<string>(maxLines);
        var overflow = 0;

        foreach (var line in lines)
        {
            if (taken.Count < maxLines) taken.Add(line);
            else overflow++;
        }

        if (taken.Count == 0) return string.Empty;
        if (overflow > 0) taken.Add($"// … {overflow} more");
        return string.Join('\n', taken);
    }

    private static string Truncate(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var flat = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (flat.Contains("  ", StringComparison.Ordinal)) flat = flat.Replace("  ", " ", StringComparison.Ordinal);
        return flat.Length <= max ? flat : flat[..Math.Max(0, max - 1)].TrimEnd() + "…";
    }

    private static string SerializeDoc(XmlDocEntry? entry)
    {
        if (entry is null) return string.Empty;

        var lite = new XmlDocLite
        {
            Summary = Truncate(entry.Summary, 600) is { Length: > 0 } s ? s : null,
            Returns = Truncate(entry.Returns, 300) is { Length: > 0 } r ? r : null,
            Remarks = Truncate(entry.Remarks, 400) is { Length: > 0 } rm ? rm : null,
            Params = entry.Params.Take(16).ToDictionary(kv => kv.Key, kv => Truncate(kv.Value, 200), StringComparer.Ordinal),
            Exceptions = entry.Exceptions.Take(8).ToDictionary(kv => SimpleName(kv.Key), kv => Truncate(kv.Value, 160), StringComparer.Ordinal)
        };

        if (lite.Summary is null && lite.Returns is null && lite.Remarks is null &&
            lite.Params.Count == 0 && lite.Exceptions.Count == 0)
        {
            return string.Empty;
        }

        return JsonSerializer.Serialize(lite, JsonOptions);
    }

    /// <summary>Prefix index over the XML doc map so member lookups are O(1) instead of O(members) per symbol.</summary>
    private sealed class XmlDocLookup
    {
        private readonly Dictionary<string, XmlDocEntry> _byExactId;
        private readonly Dictionary<string, XmlDocEntry> _byMemberPath;

        public XmlDocLookup(IReadOnlyDictionary<string, XmlDocEntry>? source)
        {
            _byExactId = new Dictionary<string, XmlDocEntry>(StringComparer.Ordinal);
            _byMemberPath = new Dictionary<string, XmlDocEntry>(StringComparer.Ordinal);
            if (source is null) return;

            foreach (var (id, entry) in source)
            {
                _byExactId[id] = entry;

                if (id.Length < 3 || id[1] != ':') continue;
                var body = id[2..];
                var paren = body.IndexOf('(');
                if (paren > 0) body = body[..paren];

                // First declaration wins — overloads share a member path and their summaries are near-identical.
                _byMemberPath.TryAdd($"{id[0]}:{body}", entry);
            }
        }

        public XmlDocEntry? ForType(string ns, string typeName)
            => _byExactId.GetValueOrDefault($"T:{ns}.{typeName}")
               ?? _byMemberPath.GetValueOrDefault($"T:{ns}.{typeName}");

        public XmlDocEntry? ForMethod(string ns, string typeName, string methodName)
            => _byMemberPath.GetValueOrDefault($"M:{ns}.{typeName}.{methodName}");
    }
}
