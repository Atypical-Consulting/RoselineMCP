---
name: roseline-edit-loop
description: How to change existing C# code with RoselineMCP — locate, edit, verify and fix without reading whole files or running dotnet build. Load before editing C# in a solution RoselineMCP can see.
---

# Changing C# code with RoselineMCP

The loop is **locate → read one member → edit → verify → fix**. Each step returns only what it
needs, so a change costs a few small tool calls instead of whole-file reads and a build.

## 1. Pick the checkout first

Pass an **absolute** `.sln`/`.csproj` path as `project` whenever you work in a git worktree or
there is more than one checkout. If you omit it, the server resolves its *own* working directory,
which may be the main checkout. Check `resolvedPath` in the first response. Writes with a
non-absolute `project` are refused when the checkout has linked worktrees.

## 2. Locate and read

- `search_symbols{query:'*Thing*'}`, or `search_symbols{file:'Thing.cs'}` to outline a file.
- `get_symbol_info{symbol:'Ns.Type.Member', includeSource:true}` to read one member's body.
- `find_references` / `get_call_graph` before changing a signature: they list who breaks.

## 3. Edit

- `edit_member{symbol, operation:'replace'|'add'|'delete', newSource}` changes one member.
- `rename_symbol{symbol, newName}` renames across the solution.
- Both default to **preview**. Read the diff, then repeat the call with `previewOnly:false`.

## 4. Read the verdict

Every write is compiled in memory first. `verification` tells you what happened:

- `introduced` is non-empty: the write was **refused** (`applied:false`). Fix your `newSource`
  and retry. Use `allowIntroducedErrors:true` only for an intended intermediate state.
- `preexisting` counts errors that were already there. They are not yours; do not chase them.
- `scopeComplete:false`: read `notes`. They say what was not compiled: a bare `.csproj` with no
  solution, a multi-targeted sibling, or a project that needs `dotnet restore`.

After edits made with **any** other tool, `check_compilation{}` answers "does it still build?" with
compiler errors only. On a warm workspace it is much faster than `dotnet build`, so use it instead.

## 5. Fix diagnostics

- `list_diagnostics{}` gives analyzer findings and `suggestedFixableIds`.
- `apply_fixes{ids:['RCS1036']}` repairs those IDs (preview first, like the edit tools).
- An ID with no fixer: `suggest_fix_examples{id}` returns sites in the same solution where the
  rule does not fire. Copy their shape with `edit_member`.
