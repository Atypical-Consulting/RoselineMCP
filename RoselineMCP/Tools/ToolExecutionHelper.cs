using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using RoselineMCP.Configuration;
using RoselineMCP.Diagnostics;
using RoselineMCP.Models;
using RoselineMCP.Services;

namespace RoselineMCP.Tools;

/// <summary>
/// The closed, stable set of machine-readable error "type" values returned by every MCP tool.
/// Raw CLR exception type names (<c>ex.GetType().Name</c>) are never surfaced directly — every
/// failure is classified into one of these categories so callers can branch on a documented
/// contract instead of an implementation detail that can change with any dependency upgrade.
/// </summary>
internal static class ToolErrorTypes
{
    /// <summary>Caller-supplied input was missing, malformed, or otherwise invalid (e.g. an unrecognized severity string, no diagnostic IDs provided).</summary>
    public const string Validation = "ValidationError";

    /// <summary>The requested solution, project, or file could not be located.</summary>
    public const string NotFound = "NotFoundError";

    /// <summary>The operation failed while analyzing, building, or fetching the target (e.g. MSBuild workspace load failure, Git clone failure).</summary>
    public const string Analysis = "AnalysisError";

    /// <summary>The caller's request was cancelled before completion.</summary>
    public const string Cancelled = "CancelledError";

    /// <summary>The operation exceeded the configured wall-clock timeout (RoselineMCP:DefaultTimeout).</summary>
    public const string Timeout = "TimeoutError";

    /// <summary>An unexpected, unclassified failure occurred. Full detail is logged server-side; the response never leaks raw exception text or stack traces.</summary>
    public const string Internal = "InternalError";
}

/// <summary>
/// Per-invocation tracing/correlation context created at the very start of each MCP tool method
/// (via <see cref="ToolExecutionHelper.BeginInvocation"/>) and disposed when the method returns.
/// Bundles three things every tool needs for lightweight, opt-in observability:
/// <list type="bullet">
/// <item>A per-call <see cref="CorrelationId"/> (a GUID), always generated — it is cheap, and is
/// threaded into every JSON error response so a user reporting a failure can supply one ID that
/// ties back to full server-side logs.</item>
/// <item>An <see cref="Activity"/> span from <see cref="RoselineDiagnostics.ActivitySource"/>
/// tagged with the tool name and correlation ID. This is a no-op unless diagnostic tracing is
/// enabled (RoselineMCP:EnableDiagnosticLogging) — see <see cref="RoselineDiagnostics"/>.</item>
/// <item>An <see cref="ILogger"/> scope (<see cref="ILogger.BeginScope{TState}"/>) so every log
/// line emitted while the tool runs carries the same correlation ID (visible on stderr since
/// Logging:Console:IncludeScopes is enabled).</item>
/// </list>
/// </summary>
internal sealed class ToolInvocation : IDisposable
{
    private readonly Activity? _activity;
    private readonly IDisposable? _logScope;
    private readonly ILogger? _clientLogger;
    private readonly string _toolName;

    /// <summary>Per-invocation correlation ID, generated once at the start of the tool call.</summary>
    public string CorrelationId { get; } = Guid.NewGuid().ToString("n");

    /// <summary>Logger for this tool invocation, scoped with the correlation ID; <see langword="null"/> if no factory was supplied.</summary>
    public ILogger? Logger { get; }

    public ToolInvocation(string toolName, ILoggerFactory? loggerFactory, McpServer? server = null)
    {
        _toolName = toolName;
        _activity = RoselineDiagnostics.ActivitySource.StartActivity(toolName);
        _activity?.SetTag(ActivityTags.ToolName, toolName);
        _activity?.SetTag(ActivityTags.CorrelationId, CorrelationId);

        Logger = loggerFactory?.CreateLogger($"RoselineMCP.Tools.{toolName}");
        _logScope = Logger?.BeginScope(new Dictionary<string, object>
        {
            ["CorrelationId"] = CorrelationId,
            ["Tool"] = toolName
        });

        // A logger that forwards to the connected client as MCP `notifications/message` (only when
        // the client has opted into logging at a matching level — otherwise a no-op). This surfaces
        // the correlation ID in the client's own log stream, not just in the tool result.
        //
        // SEP-2577 deprecated the Logging feature in protocol revision 2026-07-28, so this pipeline is
        // live only for clients that negotiate 2025-11-25 or earlier; on a newer session it stays a
        // no-op (the SDK gates it on a level the client can no longer set). The correlation ID still
        // reaches every caller through the error envelope and the server's own stderr log, which is
        // what SEP-2577 points to as the replacement, so nothing is lost by leaving this in place for
        // the clients that do still use it. Deprecated APIs stay in the spec for at least twelve
        // months, so this keeps working meanwhile; revisit when the SDK offers a supported successor.
#pragma warning disable MCP9005 // AsClientLoggerProvider is deprecated, but remains the gated client-log pipeline.
        try
        {
            _clientLogger = server?.AsClientLoggerProvider().CreateLogger($"RoselineMCP.Tools.{toolName}");
        }
        catch
        {
            _clientLogger = null;
        }
#pragma warning restore MCP9005
    }

    /// <summary>Marks the current span as having completed successfully.</summary>
    public void MarkSuccess() => _activity?.SetStatus(ActivityStatusCode.Ok);

    /// <summary>
    /// Marks the current span as failed, recording <paramref name="reason"/> as the status
    /// description, and emits a client-facing log notification carrying the correlation ID so the
    /// caller can tie the failure back to the full server-side log entry.
    /// </summary>
    public void MarkFailure(string reason)
    {
        _activity?.SetStatus(ActivityStatusCode.Error, reason);
        try
        {
            _clientLogger?.LogWarning(
                "Tool {Tool} failed (correlationId={CorrelationId}): {Reason}", _toolName, CorrelationId, reason);
        }
        catch
        {
            // Client-facing logging is best-effort; never let it affect the tool result.
        }
    }

    public void Dispose()
    {
        _logScope?.Dispose();
        _activity?.Dispose();
    }
}

/// <summary>
/// Shared helper used by every MCP tool method to combine the caller's request cancellation
/// token with the configurable wall-clock timeout (RoselineMCP:DefaultTimeout), to start the
/// per-invocation tracing/correlation context, and to build a consistent typed failure envelope
/// (<see cref="ToolResult{T}"/>) when an operation is cancelled, times out, or fails. Tools never
/// throw to the MCP protocol layer — see the "Error Resilience" convention in CLAUDE.md.
/// </summary>
internal static class ToolExecutionHelper
{
    /// <summary>
    /// Starts the per-invocation tracing/correlation context for a tool call. Call this first,
    /// before any validation, so every code path — including early validation failures — gets a
    /// correlation ID and is covered by the Activity span. When <paramref name="server"/> is
    /// supplied, tool failures are also surfaced to the client as MCP log notifications. See
    /// <see cref="ToolInvocation"/>.
    /// </summary>
    public static ToolInvocation BeginInvocation(
        string toolName, ILoggerFactory? loggerFactory, McpServer? server = null) =>
        new(toolName, loggerFactory, server);

    /// <summary>
    /// Refuses a write (<paramref name="previewOnly"/> is <see langword="false"/>) whose
    /// <paramref name="project"/> does not name a checkout, when the resolved checkout belongs to a
    /// repository with linked worktrees (#240, #245). Every write tool calls this first, inside its
    /// try: the exception becomes the standard <c>ValidationError</c> envelope.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An omitted, relative or bare-name <c>project</c> resolves against the SERVER's working
    /// directory. Sibling worktrees hold the same projects at the same relative paths, so the write
    /// would succeed, plausibly, in the wrong tree - and <c>resolvedPath</c> would only disclose it
    /// in the response to the call that already changed the file. Previews are untouched and resolve
    /// nothing here.
    /// </para>
    /// <para>
    /// <see cref="Path.IsPathFullyQualified(string)"/> rather than <c>Path.IsPathRooted</c>: on
    /// Windows <c>\src\App.csproj</c> and <c>C:App.csproj</c> are rooted yet still depend on a
    /// current directory, which is the property this guard exists to detect.
    /// </para>
    /// </remarks>
    public static void RefuseAmbiguousWriteTarget(bool previewOnly, string? project)
    {
        if (previewOnly || (!string.IsNullOrWhiteSpace(project) && Path.IsPathFullyQualified(project)))
        {
            return;
        }

        // The same resolution the loader performs, made absolute because ResolveTargetPath returns
        // an existing relative .csproj argument verbatim.
        var target = Path.GetFullPath(ProjectLoader.ResolveTargetPath(project, Directory.GetCurrentDirectory()));
        if (!ProjectLoader.HasLinkedWorktreeAmbiguity(Path.GetDirectoryName(target)!))
        {
            return;
        }

        var refusal = new ArgumentException(
            "Refusing to write: 'project' does not name a checkout. The resolved target "
            + $"'{target}' belongs to a repository with linked git worktrees, and an omitted, "
            + "relative or bare-name 'project' resolves against the SERVER's working directory "
            + "— not necessarily yours. Pass an absolute 'project' path naming the checkout "
            + "you intend.");

        // A target WAS resolved, so the envelope names it in error.resolvedPath.
        ResolvedPathStamp.Stamp(refusal, target);
        throw refusal;
    }

    /// <summary>
    /// Creates a <see cref="CancellationTokenSource"/> linked to <paramref name="requestToken"/>
    /// that is also cancelled once the configured DefaultTimeout elapses. A DefaultTimeout of
    /// zero or less (or missing configuration) disables the wall-clock timeout, leaving only the
    /// caller's own cancellation in effect.
    /// </summary>
    public static CancellationTokenSource CreateLinkedTimeoutSource(
        CancellationToken requestToken,
        IOptions<RoselineMcpOptions>? options)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestToken);

        // Outside DI (unit tests) there is no configured budget, so none is armed.
        var timeoutMs = options?.Value.DefaultTimeout ?? 0;
        if (timeoutMs > 0)
        {
            cts.CancelAfter(timeoutMs);
        }

        return cts;
    }

    /// <summary>
    /// Builds the typed failure envelope for a cancelled operation, distinguishing a
    /// caller-initiated cancellation from a wall-clock timeout. <paramref name="correlationId"/>
    /// (see <see cref="ToolInvocation.CorrelationId"/>) is echoed back so a user reporting the
    /// failure can supply one ID that ties back to full server-side logs.
    /// </summary>
    /// <param name="requestToken">The caller's own token, used to tell a cancel from a timeout.</param>
    /// <param name="timeoutSource">The wall-clock budget in force, or <see langword="null"/> if there is none.</param>
    /// <param name="options">Supplies <c>DefaultTimeout</c> for the timeout message.</param>
    /// <param name="correlationId">Ties this response to the server-side log entry.</param>
    /// <param name="cancellation">
    /// The <see cref="OperationCanceledException"/> that ended the call, when the tool has one in
    /// hand. A cancellation that lands <em>after</em> the project was loaded carries the same
    /// <see cref="ResolvedPathStamp"/> as any other in-flight exception, and a timeout is precisely
    /// the case where "which checkout answered?" matters most — being pointed at an unexpectedly
    /// large checkout is a leading cause of one. <see langword="null"/> (the default) means no
    /// exception is available, which yields an absent path.
    /// </param>
    public static ToolResult<T> Cancellation<T>(
        CancellationToken requestToken,
        CancellationTokenSource? timeoutSource,
        IOptions<RoselineMcpOptions>? options,
        string correlationId,
        Exception? cancellation = null)
    {
        // Absent when the cancellation arrived before anything was resolved; never "".
        var resolvedPath = ResolvedPathStamp.Read(cancellation);

        if (!requestToken.IsCancellationRequested && timeoutSource?.IsCancellationRequested == true)
        {
            var timeoutMs = options?.Value.DefaultTimeout ?? 0;
            return ToolResult<T>.Failure(new ToolError
            {
                Type = ToolErrorTypes.Timeout,
                Message = $"Operation timed out after {timeoutMs}ms",
                CorrelationId = correlationId,
                ResolvedPath = resolvedPath
            });
        }

        return ToolResult<T>.Failure(new ToolError
        {
            Type = ToolErrorTypes.Cancelled,
            Message = "Operation was cancelled",
            CorrelationId = correlationId,
            ResolvedPath = resolvedPath
        });
    }

    /// <summary>
    /// Builds the typed failure envelope for a caller-input validation failure detected before
    /// invoking the underlying service (e.g. a missing required argument or an unrecognized
    /// enum-like string). Unlike <see cref="Error{T}"/>, the caller supplies the message directly
    /// since no exception has been thrown yet. <paramref name="hint"/> should suggest the
    /// concrete corrective action, e.g. the set of accepted values or which tool to call first.
    /// <paramref name="correlationId"/> (see <see cref="ToolInvocation.CorrelationId"/>) is echoed
    /// back so a user reporting the failure can supply one ID that ties back to full server-side logs.
    /// </summary>
    /// <remarks>
    /// <c>ToolError.ResolvedPath</c> is always absent here, and unlike <see cref="Cancellation{T}"/>
    /// that is structural rather than a default: this overload builds an envelope for a failure
    /// detected at the tool boundary *before* the service is invoked, so no exception exists to read
    /// a stamp from and no project has been resolved to name. Absent is the accurate answer, not a
    /// gap — it says "no project was ever resolved", which is exactly what happened.
    /// <para>
    /// Note this is not the same as "no <c>ValidationError</c> ever carries a path". An
    /// <see cref="ArgumentException"/> thrown by a service *after* it loaded — <c>get_call_graph</c>
    /// handed a type rather than a method — classifies as <c>ValidationError</c> through
    /// <see cref="Error{T}"/> and does carry the stamp. The distinction is where the failure was
    /// detected, not which type it was classified as.
    /// </para>
    /// </remarks>
    public static ToolResult<T> ValidationError<T>(string message, string correlationId, string? hint = null) =>
        ToolResult<T>.Failure(new ToolError
        {
            Type = ToolErrorTypes.Validation,
            Message = message,
            Hint = hint,
            CorrelationId = correlationId
        });

    /// <summary>
    /// Builds the standard typed failure envelope used across every tool for unhandled exceptions,
    /// classifying <paramref name="ex"/> into the closed <see cref="ToolErrorTypes"/> set instead
    /// of surfacing its raw CLR type name. <see cref="ToolErrorTypes.Internal"/>-class failures
    /// are logged in full via <paramref name="logger"/> (never returned to the caller) and are
    /// reported with a short, stable, user-safe message to avoid leaking internal exception text
    /// or stack traces. <paramref name="correlationId"/> (see <see cref="ToolInvocation.CorrelationId"/>)
    /// is always echoed back — including for InternalError responses — so a user reporting the
    /// failure can supply one ID that ties back to the full, unredacted server-side log entry.
    /// </summary>
    public static ToolResult<T> Error<T>(
        Exception ex,
        string correlationId,
        ILogger? logger = null,
        [CallerMemberName] string? toolName = null)
    {
        var type = Classify(ex);
        string message;

        if (type == ToolErrorTypes.Internal)
        {
            logger?.LogError(ex, "Unhandled internal error in {Tool}", toolName);
            message = "An unexpected internal error occurred. Check the server logs for details.";
        }
        else
        {
            message = ex.Message;
        }

        return ToolResult<T>.Failure(new ToolError
        {
            Type = type,
            Message = message,
            CorrelationId = correlationId,
            // Stamped by the service that was holding the loaded project when this threw; null when
            // the failure happened before anything was resolved, which must stay *absent* on the
            // wire rather than "". Surfaced even for InternalError: the message is scrubbed, the
            // path is not secret — the same absolute path rides every success response.
            ResolvedPath = ResolvedPathStamp.Read(ex),
            // A read that failed on a never-restored project says so (RestoreState.StampAsync).
            Hint = ex.Data?[RestoreState.HintKey] as string ?? SdkResolutionHint(ex)
        });
    }

    /// <summary>
    /// Maps an exception onto the closed <see cref="ToolErrorTypes"/> set. Anything not
    /// recognized here is treated as <see cref="ToolErrorTypes.Internal"/> so unclassified
    /// failures fail safe (no raw detail leaked) rather than silently exposing implementation
    /// details through an unclassified/raw type name.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="UnauthorizedAccessException"/> sits in the analysis arm alongside
    /// <see cref="IOException"/>, and it has to be named explicitly: it derives from
    /// <c>SystemException</c>, <em>not</em> from <see cref="IOException"/>, so without this it
    /// falls to the catch-all — the one arm that scrubs the message. A permission failure is an
    /// analysis-tier failure because it happens while reading, enumerating, or writing the target
    /// (<c>ProjectLoader</c>'s discovery scans, <c>SourceTextWriter.WriteAsync</c>), which is what
    /// <c>docs/API.md</c> defines <c>AnalysisError</c> to mean. It is not
    /// <see cref="ToolErrorTypes.Validation"/> — the caller's arguments were fine — and not
    /// <see cref="ToolErrorTypes.NotFound"/> — the path exists, it just cannot be read or written.
    /// Classifying it here is what lets "Access to the path '...' is denied." reach the caller
    /// intact, so a permission problem can be fixed instead of reported as an opaque correlation id.
    /// </para>
    /// </remarks>
    private static string Classify(Exception ex) => ex switch
    {
        ArgumentException or FormatException => ToolErrorTypes.Validation,
        FileNotFoundException or DirectoryNotFoundException or KeyNotFoundException => ToolErrorTypes.NotFound,
        InvalidOperationException or TimeoutException or IOException or UnauthorizedAccessException => ToolErrorTypes.Analysis,
        _ when IsBuildHostFailure(ex) => ToolErrorTypes.Analysis,
        _ => ToolErrorTypes.Internal
    };

    /// <summary>
    /// Whether <paramref name="ex"/> is a failure Roslyn's out-of-process BuildHost sent back while
    /// loading the workspace. Roslyn wraps it in its <em>internal</em> <c>RemoteInvocationException</c>,
    /// so the match is by name. Its message is the BuildHost's own exception text, such as hostfxr
    /// refusing a <c>global.json</c> that pins an uninstalled SDK, which the BuildHost resolves
    /// against the project's directory, not ours.
    /// </summary>
    private static bool IsBuildHostFailure(Exception ex)
        => ex.GetType().FullName == "Microsoft.CodeAnalysis.MSBuild.RemoteInvocationException";

    /// <summary>
    /// The hint for a BuildHost that could not satisfy a project's <c>global.json</c> (#322), or
    /// <see langword="null"/> for any other failure. The BuildHost resolves the SDK from the project's
    /// own directory, so a <c>global.json</c> there that pins an uninstalled SDK fails the load even
    /// when RoselineMCP has registered a newer one; hostfxr's message names the file but not the
    /// remedy. Keyed on hostfxr's <c>global.json file:</c> line, which it writes only when a
    /// <c>global.json</c> took part: the same hostfxr failure with no SDK at all has no pin to blame.
    /// </summary>
    private static string? SdkResolutionHint(Exception ex)
        => IsBuildHostFailure(ex) && ex.Message.Contains("global.json file:", StringComparison.Ordinal)
            ? "The project's global.json pins a .NET SDK that is not installed. Roslyn's BuildHost resolves the SDK from the project's own directory, so the SDK RoselineMCP registered cannot be used. Install the requested SDK, or change that global.json so an installed SDK satisfies it: set rollForward to latestMajor when an installed SDK is newer than the pin, otherwise lower or remove the pin."
            : null;
}
