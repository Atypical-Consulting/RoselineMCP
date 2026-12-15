using System.Text.Json;
using System.Text.RegularExpressions;

namespace RoselineMCP.Guard;

/// <summary>
/// The <c>roseline-mcp steer</c> verb: a <c>PreToolUse</c> hook that denies a raw-text dig into C#
/// (<c>grep</c>/<c>cat</c>/<c>sed</c> in Bash, Grep, Read on a <c>.cs</c> file) and names the
/// RoselineMCP call that answers it instead.
/// </summary>
/// <remarks>
/// <para>
/// Server instructions make an agent prefer these tools; measured, they do not make it <i>always</i>
/// do so — about one session in ten still greps out of habit or as a hedge. A hook is the only
/// mechanical guarantee the harness offers, so this is opt-in and printed, never installed
/// (<c>--print-hook</c>), exactly like <see cref="GuardClient"/>.
/// </para>
/// <para>
/// <b>Reads are denied every time</b>, with one escape hatch the reason states: a Bash command
/// carrying <c>ROSELINE_RAW=1</c> passes, for the case RoselineMCP cannot answer (a file outside
/// every project, a server that failed to load the solution). <b>An Edit of a <c>.cs</c> file is
/// denied once per session</b>, then allowed: <c>edit_member</c> rewrites members, not
/// <c>using</c> directives or assembly attributes, and a guard that blocked those would have no
/// way out. Creating a file (<c>Write</c>) is never touched.
/// </para>
/// <para>Anything unreadable is silence (exit 0, no output): a hook that cannot decide must not block.</para>
/// </remarks>
public static class SteerClient
{
    private const string ReadReason =
        "C# code, and RoselineMCP is connected: answer this with its tools, not raw text. "
        + "A known name -> mcp__roseline__find_references (rows name the enclosing Type.Member). "
        + "A word or concept -> search_symbols{query:'*word*'}; a string or comment -> search_symbols{text:'...'}. "
        + "A file -> search_symbols{file}; a file:line -> search_symbols{file:'File.cs:203'}. "
        + "A body -> get_symbol_info{includeSource:true}. "
        + "If RoselineMCP cannot answer (it failed, or the file is in no project), rerun in Bash with ROSELINE_RAW=1 in front of the command.";

    private const string EditReason =
        "C# code, and RoselineMCP is connected: change a member with mcp__roseline__edit_member (replace/add/delete, "
        + "compile-verified before it is written) or rename_symbol — load them with ToolSearch if deferred. "
        + "This fires once per session: repeat the Edit only for what is not a member (using directives, attributes).";

    private static readonly Regex TextTool = new(@"(^|[\s;&|(])(grep|egrep|rg|ag|ack|awk|sed|cat|head|tail|less|more)\s", RegexOptions.Compiled);
    private static readonly Regex CSharpTarget = new(@"\.cs(proj)?\b|--include|-g\s|--type[ =]cs|-t\s*cs\b", RegexOptions.Compiled);

    /// <summary>Runs the verb: writes a deny decision to <paramref name="stdout"/> when there is one. Always returns 0.</summary>
    public static int Run(TextReader stdin, TextWriter stdout, string? stateDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(stdin);
        ArgumentNullException.ThrowIfNull(stdout);

        var reason = Decide(stdin.ReadToEnd(), stateDirectory ?? Path.GetTempPath());
        if (reason != null)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                hookSpecificOutput = new { hookEventName = "PreToolUse", permissionDecision = "deny", permissionDecisionReason = reason },
            }));
        }

        return 0;
    }

    /// <summary>The deny reason for a <c>PreToolUse</c> envelope, or <see langword="null"/> to let the call through.</summary>
    public static string? Decide(string? payload, string stateDirectory)
    {
        try
        {
            using var envelope = JsonDocument.Parse(payload ?? string.Empty);
            var root = envelope.RootElement;
            if (Text(root, "hook_event_name") != "PreToolUse" || !root.TryGetProperty("tool_input", out var input))
            {
                return null;
            }

            var filePath = Text(input, "file_path");
            switch (Text(root, "tool_name"))
            {
                case "Read":
                    return IsCSharpFile(filePath) ? ReadReason : null;
                case "Grep":
                    return IsCSharpFile(Text(input, "path")) || Text(input, "type") == "cs" || Text(input, "glob").Contains(".cs", StringComparison.OrdinalIgnoreCase)
                        ? ReadReason : null;
                case "Bash":
                    var command = Text(input, "command");
                    return !command.Contains("ROSELINE_RAW=1", StringComparison.Ordinal) && TextTool.IsMatch(command) && CSharpTarget.IsMatch(command)
                        ? ReadReason : null;
                case "Edit" or "MultiEdit":
                    if (!IsCSharpFile(filePath)) return null;
                    var flag = Path.Combine(stateDirectory, "roseline-steer-" + Regex.Replace(Text(root, "session_id"), "[^A-Za-z0-9-]", "_"));
                    if (File.Exists(flag)) return null;
                    File.WriteAllText(flag, string.Empty);
                    return EditReason;
                default:
                    return null;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Prints the <c>settings.json</c> block wiring this verb in as a <c>PreToolUse</c> hook; never edits it.</summary>
    public static int PrintHook(TextWriter stdout)
    {
        ArgumentNullException.ThrowIfNull(stdout);
        var command = GuardClient.BuildHookCommand(Environment.ProcessPath, System.Reflection.Assembly.GetEntryAssembly()?.Location);
        command = command[..^"guard".Length] + "steer";
        stdout.WriteLine(JsonSerializer.Serialize(
            new { hooks = new { PreToolUse = new[] { new { matcher = "Bash|Grep|Read|Edit|MultiEdit", hooks = new[] { new { type = "command", command, timeout = 10 } } } } } },
            new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return 0;
    }

    private static bool IsCSharpFile(string path) => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty : string.Empty;
}
