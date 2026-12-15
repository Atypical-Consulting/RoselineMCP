using System.Text.Json.Serialization;

namespace RoselineMCP.Models;

/// <summary>
/// Response model for <c>find_references</c>. Lists every use site of a symbol as a location plus a
/// one-line snippet, so an agent can survey usage across the solution without opening each file.
/// </summary>
public class ReferencesResponse
{
    /// <summary>Simple name of the symbol whose references were found.</summary>
    [JsonPropertyName("symbol")]
    public string Symbol { get; set; } = string.Empty;

    /// <summary>
    /// Absolute path of the <c>.sln</c> (or <c>.csproj</c>) that was actually resolved and loaded.
    /// Auto-discovery starts from the server's working directory, so this is how a caller confirms
    /// which checkout answered — e.g. a git worktree versus its main checkout.
    /// </summary>
    [JsonPropertyName("resolvedPath")]
    public string ResolvedPath { get; set; } = string.Empty;

    /// <summary>Fully-qualified name of the symbol whose references were found.</summary>
    [JsonPropertyName("fullName")]
    public string FullName { get; set; } = string.Empty;

    /// <summary>Total number of reference locations found before the <c>max</c> cap was applied.</summary>
    [JsonPropertyName("totalReferences")]
    public int TotalReferences { get; set; }

    /// <summary>Whether <see cref="TotalReferences"/> exceeded <c>max</c>, meaning <see cref="References"/> is truncated.</summary>
    [JsonPropertyName("truncated")]
    public bool Truncated { get; set; }

    /// <summary>The reference locations (capped at the requested maximum).</summary>
    [JsonPropertyName("references")]
    public List<ReferenceLocation> References { get; set; } = new();

    /// <summary>
    /// Warnings about how far this answer can be trusted — today, a project that was never restored
    /// (<c>dotnet restore</c>), whose package types are unresolved. Omitted when there is nothing to say.
    /// </summary>
    /// <summary>String literals and comments naming the symbol (<c>file:line: text</c>, first 10) — reflection, string-based use or prose, which a reference search cannot bind. Empty means none; omitted with <c>members</c>.</summary>
    [JsonPropertyName("textMentions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? TextMentions { get; set; }

    /// <summary>For an interface, virtual, abstract or override member: the declarations implementing or overriding it (<c>Type.Member file:line</c>). They are not use sites, but a rename edits them too. Empty means none; omitted for other symbols.</summary>
    [JsonPropertyName("implementations")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Implementations { get; set; }

    /// <summary>With <c>members</c>: one entry per member of the queried type, with its reference counts over the (path-filtered) rows. Omitted otherwise.</summary>
    [JsonPropertyName("targets")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ReferenceTarget>? Targets { get; set; }

    [JsonPropertyName("notes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Notes { get; set; }
}

/// <summary>A single reference (use site) of a symbol.</summary>
public class ReferenceLocation
{
    /// <summary>File (relative to <c>resolvedPath</c>'s directory) containing the reference.</summary>
    [JsonPropertyName("file")]
    public string File { get; set; } = string.Empty;

    /// <summary>1-based line number of the reference.</summary>
    [JsonPropertyName("line")]
    public int Line { get; set; }

    /// <summary>
    /// <c>Type.Member</c> enclosing the reference (<c>.ctor</c> for a constructor) — the caller, for
    /// an invocation. Omitted when the reference is not inside a member (base list, type-level attribute).
    /// </summary>
    /// <summary>With <c>members</c>: the member of the queried type this row refers to. Omitted otherwise.</summary>
    [JsonPropertyName("target")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Target { get; set; }

    [JsonPropertyName("member")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Member { get; set; }

    /// <summary>The trimmed source line containing the reference, for at-a-glance context.</summary>
    [JsonPropertyName("snippet")]
    public string Snippet { get; set; } = string.Empty;
}

/// <summary>A member of the type queried with <c>members</c>, and how much it is used.</summary>
public class ReferenceTarget
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>Declaration signature, accessibility included.</summary>
    [JsonPropertyName("signature")]
    public string Signature { get; set; } = string.Empty;

    /// <summary>References to this member among the rows.</summary>
    [JsonPropertyName("references")]
    public int References { get; set; }

    /// <summary>Of those, the ones whose enclosing member belongs to another type.</summary>
    [JsonPropertyName("fromOtherTypes")]
    public int FromOtherTypes { get; set; }
}
