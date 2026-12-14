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
        RoselineMCP gives you Roslyn-powered, token-efficient navigation of a C# solution. When a task
        involves understanding EXISTING C# code, prefer these tools over reading whole files or grepping —
        they return only the structure you need and cost far fewer tokens, especially on large files:

        - Locate a type/method/property, or see a file's shape → `search_symbols` (instead of opening the file).
        - Understand one symbol — signature, docs, base types/interfaces, definition → `get_symbol_info`
          (use `includeSource: true` to read its body instead of Read).
        - Find where a symbol is used, and by which method → `find_references` (each row names its enclosing member). Who implements/overrides it → `find_implementations`.
          Who calls a method (and what it calls) → `get_call_graph`. A type's base/derived tree → `get_type_hierarchy`.
        - Have a file:line (from a diagnostic, stack trace, grep, or find_references) and need the symbol
          there → `get_symbol_at_position` (instead of opening the file to guess a name).
        - Change code → `edit_member` / `rename_symbol` (surgical diffs) instead of rewriting whole files.

        Reserve `Read`/`Grep` for non-C# files, or when you need the exact full text of a specific member
        (`get_symbol_info` with `includeSource: true` covers that too). Most tools take an optional `project`
        (a project name, directory, or `.csproj`/`.sln` path); omit it and the solution/project is
        auto-discovered from the **server's** working directory — check `resolvedPath` if you work in a worktree.

        When you change C# code:
        - In a git worktree or any second checkout, pass the absolute `.sln`/`.csproj` path as `project`.
          Without it the server resolves its own checkout, and a write there is refused.
        - `edit_member`, `rename_symbol` and `apply_fixes` compile the change in memory before writing and
          refuse it if it adds compiler errors. They only preview until you pass `previewOnly: false`.
          A write that returns `applied: true` with `scopeComplete: true` needs no `dotnet build` after it.
        - In `verification`, `introduced` errors are yours (the write was refused); `preexisting` ones
          were already there, so leave them alone. After edits made with other tools, run
          `check_compilation` instead of `dotnet build`.
        """;
}
