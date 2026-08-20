using ModelContextProtocol.Server;
using NuGetExplorer.Services.Indexing;
using System.ComponentModel;

namespace RisingTideAI.Trade.MCP.Host.MCPServers;

/// <summary>
/// The complete NuGet exploration protocol — four interconnected tools:
///
///   nuget_packages ─► packageId ─► nuget_outline (orient, optional)
///                                        │
///                                        ▼
///                                  nuget_find (locate — PRIMARY) ─► ids
///                                        │
///                                        ▼
///                                  nuget_expand (inspect, sectioned) ─► Related ids ─► nuget_expand …
///
/// Every response is capped by configuration and embeds the ids for the next hop,
/// so cost never scales with package size and agents walk the graph instead of re-searching.
/// </summary>
[McpServerToolType]
public class NuGetSymbolTools
{
    private readonly INuGetSymbolService _symbols;

    public NuGetSymbolTools(INuGetSymbolService symbols)
        => _symbols = symbols ?? throw new ArgumentNullException(nameof(symbols));

    [McpServerTool]
    [Description("STEP 0 (only when the package id is unknown): search NuGet.org by name or keywords. " +
                 "Returns package ids with latest version, download counts, and a one-line description. " +
                 "Skip this entirely when you already know the exact package id — e.g. 'Serilog', 'OpenAI' — " +
                 "and go straight to nuget_find. " +
                 "NEXT: nuget_find(packageId, query) to search inside the chosen package, " +
                 "or nuget_outline(packageId) if the package is completely unfamiliar.")]
    public Task<string> NuGetPackages(
        [Description("Package name or keywords, e.g. 'redis client', 'Polly'")] string query,
        [Description("Max results (default 5, max 8)")] int take = 5,
        [Description("Optional: include prerelease packages")] bool includePrerelease = false,
        CancellationToken cancellationToken = default)
        => _symbols.PackagesAsync(query, take, includePrerelease, cancellationToken);

    [McpServerTool]
    [Description("ORIENTATION (optional): the shape of a package — namespaces with type counts, totals, and index age. " +
                 "This is a MAP, never a listing: it does not enumerate types, so it is safe on packages with thousands. " +
                 "Use it only when a package is completely unfamiliar, or with refresh=true to force a rebuild of the " +
                 "symbol index (after a package update or if results look stale). " +
                 "Do NOT use this to find anything specific — that is nuget_find's job, and find works fine without " +
                 "calling outline first. NEXT: nuget_find with the namespace filter if one namespace stood out. " +
                 "IF THIS RETURNS 0 TYPES on a package you resolved successfully: that is NOT a legitimately empty " +
                 "package — it means reflection-based extraction failed to resolve one or more referenced assemblies " +
                 "that live in a transitive dependency (e.g. Azure.AI.Projects references types from Azure.Storage.Blobs, " +
                 "which its own package doesn't list as a direct dependency). The error message in that case names the " +
                 "exact missing assembly/assemblies — retry the SAME call with additionalPackageIds set to the NuGet " +
                 "package id(s) that ship those assemblies. This is deliberately one level at a time, not automatic " +
                 "deep recursion: if the added package itself has an unresolved sibling, the retry will name that one " +
                 "too — add it and call again.")]
    public Task<string> NuGetOutline(
        [Description("NuGet package ID")] string packageId,
        [Description("Optional: namespace prefix filter, e.g. 'Azure.Storage'")] string? @namespace = null,
        [Description("Force drop + rebuild of this package's symbol index (default false)")] bool refresh = false,
        [Description("Optional: specific version. Omit for latest stable.")] string? version = null,
        [Description("Optional: target framework (default net10.0)")] string? targetFramework = null,
        [Description("Optional: include prerelease versions")] bool includePrerelease = false,
        CancellationToken cancellationToken = default,
        [Description("Only set this after a prior call errored naming missing assemblies (e.g. 0 types returned with " +
                     "an error listing them). Pass the NuGet package id(s) that ship those assemblies — NOT the assembly " +
                     "file names themselves, and NOT a guess made up front. One level deep per call; if the package you " +
                     "add here also has an unresolved sibling, retry again with that one added too.")]
        string[]? additionalPackageIds = null)
        => _symbols.OutlineAsync(packageId, @namespace, refresh, version, targetFramework, includePrerelease, cancellationToken, additionalPackageIds);

    [McpServerTool]
    [Description("PRIMARY TOOL — start here whenever the package id is known. Ranked symbol search inside a NuGet " +
                 "package, like Ctrl+T in an IDE. Describe what you want ('chat completion', 'retry policy', " +
                 "'serializer options') and get ~10 ranked one-liners, each with an id. Ranking blends lexical " +
                 "relevance with API prominence, so entry-point types (clients, builders, factories) outrank " +
                 "model/DTO noise regardless of package size. Filters: kind (class|interface|enum|struct|method), " +
                 "namespace, declaringType — e.g. declaringType='ChatClient' lists one type's methods. " +
                 "Empty query = browse the most prominent symbols. " +
                 "NEXT: nuget_expand with the returned ids. Do NOT call find again to look up a type you saw in an " +
                 "expand result — expand responses list Related ids for exactly that. " +
                 "IF THIS ERRORS naming missing/unresolved assemblies instead of returning matches: retry the SAME " +
                 "call with additionalPackageIds set to the NuGet package id(s) that ship those assemblies — see " +
                 "nuget_outline's description for the full mechanism (same one-level, error-driven pattern here).")]
    public Task<string> NuGetFind(
        [Description("NuGet package ID, e.g. 'OpenAI', 'Serilog'")] string packageId,
        [Description("What you are looking for. Free text; identifier fragments work best. Empty = browse by prominence.")] string query = "",
        [Description("Optional filter: class | interface | enum | struct | delegate | method")] string? kind = null,
        [Description("Optional filter: exact namespace, e.g. 'OpenAI.Chat'")] string? @namespace = null,
        [Description("Optional filter: declaring type name, e.g. 'ChatClient'")] string? declaringType = null,
        [Description("Max results (default 10, max 25)")] int limit = 10,
        [Description("Optional: specific version. Omit for latest stable.")] string? version = null,
        [Description("Optional: target framework (default net10.0)")] string? targetFramework = null,
        [Description("Optional: include prerelease versions")] bool includePrerelease = false,
        CancellationToken cancellationToken = default,
        [Description("Only set this after a prior call errored naming missing assemblies. Pass the NuGet package id(s) that ship those assemblies, one level deep per call — see nuget_outline's description.")]
        string[]? additionalPackageIds = null)
        => _symbols.FindAsync(packageId, query, kind, @namespace, declaringType, limit,
                              version, targetFramework, includePrerelease, cancellationToken, additionalPackageIds);

    [McpServerTool]
    [Description("INSPECTION: expands ids from nuget_find (or fully-qualified names like 'OpenAI.Chat.ChatClient' / " +
                 "'OpenAI.Chat.ChatClient.CompleteChatAsync') into signatures, members, and XML docs. Max 5 per call — " +
                 "batch related lookups into ONE call. " +
                 "TOKEN CONTROL via sections (comma list): sig (ctors/overloads) | methods | props | data " +
                 "(fields/events/enum values) | doc (summary/params/returns/throws) | rel (related ids) | all. " +
                 "Omit for smart defaults per symbol kind. Examples: sections='sig,doc' to learn how to call a method; " +
                 "sections='props' to see what an options/DTO type carries; sections='sig' for just constructors. " +
                 "Every response ends with Related ids — the parameter/return types of what you just expanded. " +
                 "NEXT HOP: pass those ids straight back to nuget_expand; never re-run nuget_find for a type that " +
                 "already appeared as Related.")]
    public Task<string> NuGetExpand(
        [Description("NuGet package ID")] string packageId,
        [Description("Ids from nuget_find / Related footers, or fully-qualified names. Max 5.")] string[] identifiers,
        [Description("Optional comma list: sig,methods,props,data,doc,rel,all. Omit for kind-aware defaults.")] string? sections = null,
        [Description("Optional: specific version. Omit for latest stable.")] string? version = null,
        [Description("Optional: target framework (default net10.0)")] string? targetFramework = null,
        [Description("Optional: include prerelease versions")] bool includePrerelease = false,
        CancellationToken cancellationToken = default)
        => _symbols.ExpandAsync(packageId, identifiers ?? Array.Empty<string>(), sections,
                                version, targetFramework, includePrerelease, cancellationToken);
}
