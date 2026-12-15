using System.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using RoselineMCP.Configuration;
using RoselineMCP.Interfaces;
using RoselineMCP.Models;
namespace RoselineMCP.Tools;

/// <summary>
/// MCP tool for finding C# symbols by name pattern, or outlining a single file's structure —
/// a token-cheap alternative to reading whole files to discover what a project contains.
/// </summary>
[McpServerToolType]
public static class SearchSymbolsTool
{
    /// <summary>
    /// Searches the loaded solution's symbols (every project in it) by wildcard/substring pattern,
    /// or returns a file's outline.
    /// </summary>
    [McpMeta(RoselineToolGuidance.AlwaysLoadMetaKey, true)]
    [McpServerTool(Title = "Search Symbols", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Locate C# symbols by name (wildcard/substring), or outline a whole file, WITHOUT opening it. Prefer this over Read/Grep to find or survey code in an existing solution — it returns compact signatures + locations and costs far fewer tokens than reading files, especially large ones. With implementations:true each type also lists its implementers, so 'which class implements each of these interfaces' is one call; derivedFrom:'IDisposable' lists every type implementing or deriving from a type. text:'App:Timeout' finds what no symbol names — a configuration key, a message, a word in a comment — in string literals and comments (whole word, any case), so grep is not needed for those either. Read-only: never modifies any files on disk. Limitations: capped by max (default 50); truncated says results were cut, not that none exist."
        + RoselineToolDescriptions.ProjectAutoDiscoveryLimit
        + " Example: search_symbols{query:'*Service', kinds:['class'], max:20} -> resolvedPath + symbol summaries.")]
    public static async Task<ToolResult<SymbolSearchResponse>> SearchSymbols(
        ICodeNavigationService navigationService,
        [Description("Name pattern to match (substring, or wildcard with * and ?, e.g. '*Service' or 'Get*'). Omit to outline a single file via the 'file' parameter.")]
        string? query = null,
        [Description("Optional file (name or path suffix) to restrict the search to, or to outline when 'query' is omitted; a folder (e.g. 'src/Interfaces/') searches every file under it; 'File.cs:203' (a stack frame) returns the member enclosing that line plus `line`: its text and the members it references")]
        string? file = null,
        [Description("Optional kind filter, e.g. ['class','interface','method','property','field','enum']; also accepts 'type' and 'member'")]
        string[]? kinds = null,
        [Description("Maximum number of symbols to return (default: 50)")]
        int max = 50,
        [Description("Project name, directory, .csproj, .sln, or .slnx path. Optional — if omitted, RoselineMCP auto-discovers the solution/project from its working directory.")]
        string? project = null,
        [Description("If true, each returned type also lists the types implementing it (interface) or deriving from it (class) — maps many interfaces to their implementers in one call (default: false)")]
        bool implementations = false,
        [Description("Only types that implement or derive from this type, directly or not — a name or full name, framework types included (e.g. 'IDisposable', 'System.IO.Stream'). 'query' may then be omitted")]
        string? derivedFrom = null,
        [Description("Search string literals and comments for this text instead of symbol names (whole word, case-insensitive) — rows come back as `file:line: text` in textMentions, each with its full line. It scans every .cs file of the solution, so it finds exactly what grep finds in strings and comments: do not run grep alongside. 'file' may narrow it to a file or folder prefix")]
        string? text = null,
        IOptions<RoselineMcpOptions>? options = null,
        ILoggerFactory? loggerFactory = null,
        McpServer? server = null,
        CancellationToken cancellationToken = default)
    {
        using var invocation = ToolExecutionHelper.BeginInvocation(nameof(SearchSymbols), loggerFactory, server);

        if (string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(file) && string.IsNullOrWhiteSpace(derivedFrom) && string.IsNullOrWhiteSpace(text))
        {
            invocation.MarkFailure("validation: no query or file");
            return ToolExecutionHelper.ValidationError<SymbolSearchResponse>(
                "Provide a 'query' pattern or a 'file' to outline.",
                invocation.CorrelationId,
                "Pass a name pattern (e.g. query: \"*Service\") to search, or a file (e.g. file: \"UserService.cs\") to outline its symbols.");
        }

        using var timeoutSource = ToolExecutionHelper.CreateLinkedTimeoutSource(cancellationToken, options);

        try
        {
            var result = await navigationService.SearchSymbolsAsync(
                project, query, file, kinds, max, timeoutSource.Token, implementations, derivedFrom, text);

            invocation.MarkSuccess();
            return ToolResult<SymbolSearchResponse>.Success(result);
        }
        catch (OperationCanceledException cancellation)
        {
            invocation.MarkFailure("cancelled");
            return ToolExecutionHelper.Cancellation<SymbolSearchResponse>(cancellationToken, timeoutSource, options, invocation.CorrelationId, cancellation);
        }
        catch (Exception ex)
        {
            invocation.MarkFailure(ex.Message);
            return ToolExecutionHelper.Error<SymbolSearchResponse>(ex, invocation.CorrelationId, invocation.Logger);
        }
    }
}
