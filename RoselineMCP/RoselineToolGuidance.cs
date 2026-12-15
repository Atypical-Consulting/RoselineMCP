namespace RoselineMCP;

/// <summary>
/// Server-level MCP <c>instructions</c> sent to the client on initialize. This is the one message
/// the model reliably sees at tool-selection time, so it states a concrete decision policy: prefer
/// RoselineMCP's structural tools over reading whole files. Without it the model defaults to
/// <c>Read</c>/<c>Grep</c> and never exercises the token savings these tools exist to provide.
/// </summary>
internal static class RoselineToolGuidance
{
    /// <summary>
    /// Tool <c>_meta</c> key that exempts a tool from Claude Code's deferred loading. A deferred tool
    /// costs a <c>ToolSearch</c> round trip before its first call, and a model that has to pay it
    /// often greps instead: measured on this repository, the navigation tools were the first call in
    /// 4 sessions of 8 when deferred and 10 of 10 when loaded. Set only on the four entry points,
    /// because every always-loaded schema is paid in every session. Other clients ignore the key.
    /// </summary>
    public const string AlwaysLoadMetaKey = "anthropic/alwaysLoad";

    public const string Instructions =
        """
        RoselineMCP answers questions about C# code from the compiler's own model. RULE: on a `.cs` file,
        never start with grep/rg/sed/awk/cat or Read — not even for a name you already know or a line you
        were given. A text match still leaves you working out the enclosing method, filtering comments and
        checking overloads by hand; these tools return that already, in one call:

        - You know a name (type, method, exception, constant) and want where it is used, thrown, created
          or called, and from which method → `find_references` (each row names its enclosing `Type.Member`).
        - You know a word or a concept but not the exact name → `search_symbols` with `*word*`.
        - You look for a string — a configuration key, a message, a word in a comment → `search_symbols`
          with `text`.
        - You were given a file → `search_symbols` with `file` outlines it. A file:line (stack trace,
          diagnostic) → `search_symbols` with `file: "File.cs:203"`: the enclosing member, the line's
          text and what it references.
        - You want to read a method or see a type's members → `get_symbol_info` (`includeSource: true`
          returns the body, so there is nothing left to Read).
        - Every member of a type at once — who calls each, which are unused → `find_references` on the
          type with `members: true`: one call, no outline first.
        - Callers/callees → `get_call_graph`. Who implements one type → `search_symbols` with
          `derivedFrom`; the implementers of each of several interfaces → `search_symbols` with
          `implementations: true` (a folder as `file` scopes it). Base/derived tree → `get_type_hierarchy`.
        - "Does it compile?" → `check_compilation`, not `dotnet build`.
        - Changing C# code, even one line or one added member → `edit_member` (replace, add or delete a
          member; compile-verified before it touches disk) or `rename_symbol` — not Read + Edit. They are
          deferred: load both with one ToolSearch before the first change. `get_symbol_info` gives the
          member to rewrite; `add` needs only the type's name.

        Grep and Read are for non-C# files only. Most tools take an optional `project` (a project name,
        directory, or `.csproj`/`.sln` path); omit it and the solution/project is auto-discovered from the
        **server's** working directory — check `resolvedPath` if you work in a worktree.
        """;
}
