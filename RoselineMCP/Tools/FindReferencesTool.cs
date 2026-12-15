using System.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using RoselineMCP.Configuration;
using RoselineMCP.Interfaces;
using RoselineMCP.Models;
namespace RoselineMCP.Tools;

/// <summary>
/// MCP tool listing every reference (use site) of a symbol across the solution as location + snippet,
/// so an agent can survey usage without opening each referencing file.
/// </summary>
[McpServerToolType]
public static class FindReferencesTool
{
    /// <summary>
    /// Finds all references to a symbol across the solution.
    /// </summary>
    [McpMeta(RoselineToolGuidance.AlwaysLoadMetaKey, true)]
    [McpServerTool(Title = "Find References", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("List every use site of a C# symbol (file, line, enclosing Type.Member, snippet) instead of grepping. Prefer this over Grep/Read for 'where is this used' or 'which methods call this': `member` is the caller, so no follow-up call is needed. `textMentions` lists the strings and comments naming the symbol and, for an interface or virtual member, `implementations` its implementing/overriding declarations (empty = none): with the rows, every place a rename touches. `path` keeps one project's rows. On a type, members:true covers all members in one call, unused ones included. Read-only: never modifies any files on disk. Limitations: capped by max (default 100); reflection without a string literal is not seen."
        + RoselineToolDescriptions.ProjectAutoDiscoveryLimit
        + " Example: find_references{symbol:'UserService.GetUser', max:50} -> resolvedPath + references[] (file, line, member, snippet).")]
    public static async Task<ToolResult<ReferencesResponse>> FindReferences(
        ICodeNavigationService navigationService,
        [Description("Symbol to find references for: a simple name or a fully-qualified name to disambiguate")]
        string symbol,
        [Description("If true, also include the symbol's own declaration among the results (default: false)")]
        bool includeDefinition = false,
        [Description("Maximum number of reference locations to return (default: 100)")]
        int max = 100,
        [Description("Project name, directory, .csproj, .sln, or .slnx path. Optional — if omitted, RoselineMCP auto-discovers the solution/project from its working directory.")]
        string? project = null,
        [Description("Only return references in files under this path prefix, relative to the solution directory, e.g. 'src/App/' to leave out tests. Optional.")]
        string? path = null,
        [Description("For a type: search every member it declares instead of the type itself. Each row names its `target` member, and `targets` gives every member's signature with its reference counts, 0 included (default: false)")]
        bool members = false,
        IOptions<RoselineMcpOptions>? options = null,
        ILoggerFactory? loggerFactory = null,
        McpServer? server = null,
        CancellationToken cancellationToken = default)
    {
        using var invocation = ToolExecutionHelper.BeginInvocation(nameof(FindReferences), loggerFactory, server);
        using var timeoutSource = ToolExecutionHelper.CreateLinkedTimeoutSource(cancellationToken, options);

        try
        {
            var result = await navigationService.FindReferencesAsync(
                project, symbol, includeDefinition, max, timeoutSource.Token, path, members);

            invocation.MarkSuccess();
            return ToolResult<ReferencesResponse>.Success(result);
        }
        catch (OperationCanceledException cancellation)
        {
            invocation.MarkFailure("cancelled");
            return ToolExecutionHelper.Cancellation<ReferencesResponse>(cancellationToken, timeoutSource, options, invocation.CorrelationId, cancellation);
        }
        catch (Exception ex)
        {
            invocation.MarkFailure(ex.Message);
            return ToolExecutionHelper.Error<ReferencesResponse>(ex, invocation.CorrelationId, invocation.Logger);
        }
    }
}
