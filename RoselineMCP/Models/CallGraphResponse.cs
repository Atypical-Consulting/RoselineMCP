using System.Text.Json.Serialization;

namespace RoselineMCP.Models;

/// <summary>
/// Response model for <c>get_call_graph</c>. Returns a depth-bounded tree of callers and/or callees
/// of a method with cycle detection, letting an agent trace control flow without reading any bodies.
/// </summary>
public class CallGraphResponse
{
    /// <summary>Simple name of the root method the graph was built around.</summary>
    [JsonPropertyName("method")]
    public string Method { get; set; } = string.Empty;

    /// <summary>
    /// Absolute path of the <c>.sln</c> (or <c>.csproj</c>) that was actually resolved and loaded.
    /// Auto-discovery starts from the server's working directory, so this is how a caller confirms
    /// which checkout answered — e.g. a git worktree versus its main checkout.
    /// </summary>
    [JsonPropertyName("resolvedPath")]
    public string ResolvedPath { get; set; } = string.Empty;

    /// <summary>Fully-qualified name of the root method.</summary>
    [JsonPropertyName("fullName")]
    public string FullName { get; set; } = string.Empty;

    /// <summary>Direction the graph was traversed: <c>callers</c>, <c>callees</c>, or <c>both</c>.</summary>
    [JsonPropertyName("direction")]
    public string Direction { get; set; } = string.Empty;

    /// <summary>Maximum traversal depth that was applied.</summary>
    [JsonPropertyName("depth")]
    public int Depth { get; set; }

    /// <summary>
    /// <c>true</c> when <c>max</c> stopped the walk before every caller/callee was listed. Always
    /// present: <c>false</c> is the statement that the lists are whole.
    /// </summary>
    [JsonPropertyName("truncated")]
    public bool Truncated { get; set; }

    /// <summary>Methods that call the root method (present when direction is <c>callers</c> or <c>both</c>).</summary>
    [JsonPropertyName("callers")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CallGraphNode>? Callers { get; set; }

    /// <summary>Methods called by the root method (present when direction is <c>callees</c> or <c>both</c>).</summary>
    [JsonPropertyName("callees")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CallGraphNode>? Callees { get; set; }

    /// <summary>
    /// Warnings about how far this answer can be trusted — today, a project that was never restored
    /// (<c>dotnet restore</c>), whose package types are unresolved. Omitted when there is nothing to say.
    /// </summary>
    [JsonPropertyName("notes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Notes { get; set; }
}

/// <summary>A node in a call graph: one method plus its onward edges up to the depth limit.</summary>
public class CallGraphNode
{
    /// <summary>
    /// Parameter-qualified fully-qualified name of the method at this node (e.g.
    /// <c>Ns.Type.Method(int, string)</c>) — identifies the method and disambiguates overloads. The
    /// full signature (return type, parameter names, accessibility) is intentionally omitted to keep
    /// the call tree compact; fetch it with <c>get_symbol_info</c> when needed.
    /// </summary>
    [JsonPropertyName("fullName")]
    public string FullName { get; set; } = string.Empty;

    /// <summary>Source path (relative to <c>resolvedPath</c>'s directory) declaring the method, or <c>null</c> for metadata-only methods.</summary>
    [JsonPropertyName("file")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? File { get; set; }

    /// <summary>1-based declaration line of the method, or <c>null</c> for metadata-only methods.</summary>
    [JsonPropertyName("line")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Line { get; set; }

    /// <summary>
    /// <c>true</c> when this node was reached again along the current path (a cycle), so
    /// <see cref="Children"/> is omitted. A node at the depth limit is not truncated: it just has no children.
    /// </summary>
    [JsonPropertyName("truncated")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Truncated { get; set; }

    /// <summary>The next level of callers/callees, or <c>null</c> when this node was not expanded.</summary>
    [JsonPropertyName("children")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CallGraphNode>? Children { get; set; }
}
