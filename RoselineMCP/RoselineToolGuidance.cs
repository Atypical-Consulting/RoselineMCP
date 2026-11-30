using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Extensions.Skills;

namespace RoselineMCP;

/// <summary>
/// Server-level MCP <c>instructions</c> sent to the client on initialize. This is the one message
/// the model reliably sees at tool-selection time, so it states a concrete decision policy: prefer
/// RoselineMCP's structural tools over reading whole files. Without it the model defaults to
/// <c>Read</c>/<c>Grep</c> and never exercises the token savings these tools exist to provide.
/// </summary>
public static class RoselineToolGuidance
{
    public const string Instructions =
        """
        RoselineMCP gives you Roslyn-powered, token-efficient navigation of a C# solution. When a task
        involves understanding EXISTING C# code, prefer these tools over reading whole files or grepping —
        they return only the structure you need and cost far fewer tokens, especially on large files:

        - Locate a type/method/property, or see a file's shape → `search_symbols` (instead of opening the file).
        - Understand one symbol — signature, docs, base types/interfaces, definition → `get_symbol_info`
          (use `includeSource: true` to read its body instead of Read).
        - Find where a symbol is used → `find_references`. Who implements/overrides it → `find_implementations`.
          Who calls a method (and what it calls) → `get_call_graph`. A type's base/derived tree → `get_type_hierarchy`.
        - Have a file:line (from a diagnostic, stack trace, grep, or find_references) and need the symbol
          there → `get_symbol_at_position` (instead of opening the file to guess a name).
        - Change code → `edit_member` / `rename_symbol` (surgical diffs) instead of rewriting whole files.

        Reserve `Read`/`Grep` for non-C# files, or when you need the exact full text of a specific member
        (`get_symbol_info` with `includeSource: true` covers that too). Most tools take an optional `project`
        (a project name, directory, or `.csproj`/`.sln` path); omit it and the solution/project is
        auto-discovered from the **server's** working directory — check `resolvedPath` if you work in a worktree.

        Before changing C# code, read the MCP resource skill://roseline-edit-loop/SKILL.md: the
        locate → edit → verify → fix loop, and how to read a write's `verification`.
        """;

    /// <summary>
    /// Where the bundled Agent Skills live (SEP-2640): one sub-directory per skill, copied next to the
    /// binary. Served as <c>skill://</c> resources; the instructions above point at the one that matters.
    /// </summary>
    public static string SkillsRoot => Path.Combine(AppContext.BaseDirectory, "Skills");

    /// <summary>
    /// Serves <see cref="SkillsRoot"/> over MCP: <c>skills/list</c>, <c>skills/get</c> and a
    /// <c>skill://</c> resource per file. The one place the experimental API is called.
    /// A missing or invalid skills folder is reported on stderr and skipped: an experimental extra
    /// must never stop the server, and with it every tool, from starting.
    /// </summary>
    public static IMcpServerBuilder WithRoselineSkills(this IMcpServerBuilder builder, string? skillsRoot = null)
    {
        skillsRoot ??= SkillsRoot;
        if (!Directory.Exists(skillsRoot))
        {
            Console.Error.WriteLine($"RoselineMCP: no bundled skills at {skillsRoot}; serving tools only.");
            return builder;
        }

        try
        {
#pragma warning disable MCPEXP005 // the Skills extension (SEP-2640) is experimental in the C# SDK
            return builder.WithSkillsFromSubdirectories(skillsRoot);
#pragma warning restore MCPEXP005
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            Console.Error.WriteLine($"RoselineMCP: bundled skills skipped ({ex.Message}); serving tools only.");
            return builder;
        }
    }
}
