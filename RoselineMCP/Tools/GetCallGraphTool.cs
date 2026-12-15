using System.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using RoselineMCP.Configuration;
using RoselineMCP.Interfaces;
using RoselineMCP.Models;
namespace RoselineMCP.Tools;

/// <summary>
/// MCP tool building a depth-bounded caller/callee graph for a method, so an agent can trace control
/// flow without reading method bodies.
/// </summary>
[McpServerToolType]
public static class GetCallGraphTool
{
    /// <summary>
    /// Builds a caller and/or callee graph for a method with cycle detection.
    /// </summary>
    [McpMeta(RoselineToolGuidance.AlwaysLoadMetaKey, true)]
    [McpServerTool(Title = "Get Call Graph", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Trace who calls a C# method (and/or what it calls) as a depth-bounded, cycle-safe tree — instead of reading method bodies to follow control flow. Prefer this over Read to answer 'who calls this' / 'what does this call'. Read-only: never modifies any files on disk. Callees are every invocation and `new T(...)` in the method body, lambdas and local functions included; `truncated:false` means the list is whole, so the body need not be re-read. Limitations: depth is capped at 3; virtual/interface dispatch resolves to declarations, not runtime targets; property accesses, method-group references and target-typed `new()` are not listed."
        + RoselineToolDescriptions.ProjectAutoDiscoveryLimit
        + " Example: get_call_graph{method:'GetUser', direction:'callers', depth:2} -> a cycle-safe caller tree.")]
    public static async Task<ToolResult<CallGraphResponse>> GetCallGraph(
        ICodeNavigationService navigationService,
        [Description("Method to build the graph around (simple or fully-qualified name)")]
        string method,
        [Description("Traversal direction: 'callers' (default), 'callees', or 'both'")]
        string direction = "callers",
        [Description("Traversal depth, 1-3 (default: 1)")]
        int depth = 1,
        [Description("Maximum number of nodes to expand per direction (default: 50)")]
        int max = 50,
        [Description("Project name, directory, .csproj, .sln, or .slnx path. Optional — if omitted, RoselineMCP auto-discovers the solution/project from its working directory.")]
        string? project = null,
        IOptions<RoselineMcpOptions>? options = null,
        ILoggerFactory? loggerFactory = null,
        McpServer? server = null,
        CancellationToken cancellationToken = default)
    {
        using var invocation = ToolExecutionHelper.BeginInvocation(nameof(GetCallGraph), loggerFactory, server);
        using var timeoutSource = ToolExecutionHelper.CreateLinkedTimeoutSource(cancellationToken, options);

        try
        {
            var result = await navigationService.GetCallGraphAsync(
                project, method, direction, depth, max, timeoutSource.Token);

            invocation.MarkSuccess();
            return ToolResult<CallGraphResponse>.Success(result);
        }
        catch (OperationCanceledException cancellation)
        {
            invocation.MarkFailure("cancelled");
            return ToolExecutionHelper.Cancellation<CallGraphResponse>(cancellationToken, timeoutSource, options, invocation.CorrelationId, cancellation);
        }
        catch (Exception ex)
        {
            invocation.MarkFailure(ex.Message);
            return ToolExecutionHelper.Error<CallGraphResponse>(ex, invocation.CorrelationId, invocation.Logger);
        }
    }
}
