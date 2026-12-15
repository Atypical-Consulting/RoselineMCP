# RoselineMCP API Documentation

Complete API reference for RoselineMCP tools and services.

## Table of Contents

- [MCP Tools](#mcp-tools)
  - [Tool description contract](#tool-description-contract)
  - [Compile Verification](#compile-verification)
  - [Write Confirmation](#write-confirmation)
  - [AnalyzeSolution](#analyzesolution)
  - [ListDiagnostics](#listdiagnostics)
  - [ApplyFixes](#applyfixes)
  - [CheckCompilation](#checkcompilation)
  - [SuggestFixExamples](#suggestfixexamples)
  - [CreatePatch](#createpatch)
  - [SearchSymbols](#searchsymbols)
  - [GetSymbolInfo](#getsymbolinfo)
  - [FindReferences](#findreferences)
  - [FindImplementations](#findimplementations)
  - [GetCallGraph](#getcallgraph)
  - [GetTypeHierarchy](#gettypehierarchy)
  - [GetSymbolAtPosition](#getsymbolatposition)
  - [EditMember](#editmember)
  - [RenameSymbol](#renamesymbol)
- [Tool Annotations](#tool-annotations)
- [Compile Guard](#compile-guard)
- [Service Interfaces](#service-interfaces)
- [Models](#models)
- [Error Handling](#error-handling)

## MCP Tools

All tools are exposed via the Model Context Protocol and return JSON responses.

### Response Envelope

**Every** tool returns the same typed envelope, `ToolResult<T>`, with the shape `{ ok, data, error }`:

- **Success** — `ok` is `true`, the tool's payload is nested under `data`, and `error` is absent:

  ```json
  { "ok": true, "data": { /* ...the tool's payload... */ } }
  ```

- **Failure** — `ok` is `false`, `data` is absent, and the details live under `error`
  (see [Error Handling](#error-handling)):

  ```json
  { "ok": false, "error": { "type": "...", "message": "...", "correlationId": "...", "resolvedPath": "..." } }
  ```

  `resolvedPath` is **optional**, and its absence is meaningful: it names the absolute
  `.sln`/`.csproj` that answered the call — the `.sln` when the solution was loaded and contains
  the project, otherwise the `.csproj` that was opened directly (e.g. a project not listed in its
  nearest ancestor `.sln`) — and is **omitted entirely — never `""` — when the failure
  happened before any project was resolved**. "Never resolved" and "resolved to nothing" are
  different claims, so they are never conflated on the wire.

Each tool's **Response** schema shown below describes the shape of the `data` object (the success
payload), not the envelope. The tools set `UseStructuredContent = true`, so the same object is also
delivered as MCP `structuredContent` alongside an advertised `outputSchema`.

### Tool description contract

Every tool's `description` in `tools/list` is written to a fixed six-component rubric
(arXiv:2602.14878, which scored 856 tools across 103 MCP servers and found 97.1% of descriptions
defective in at least one component):

| Component | Where it comes from | Enforced by |
|---|---|---|
| Purpose | the opening sentence | review |
| Guidelines — when to prefer this tool | the "Prefer this over Read/Grep…" / rule-of-thumb sentences | review |
| Parameter explanation | the `[Description]` on each parameter | review |
| **Limitations** | a `Limitations:` clause naming the failure mode a caller cannot infer | **test** |
| **Examples** | a single `Example: tool{arg:'value'} -> what comes back.` line | **test** |
| Length & completeness | the whole description | **test** (≤ 165 words) |

The mechanical three are pinned by `ToolDescriptionContractTests`, which discovers tools by
reflection — so a **new** tool inherits the contract rather than relying on anyone remembering it,
and the suite's tool-count guard fails until the new tool is opted in deliberately.

The word ceiling is the point, not an afterthought: the same study measured *full* six-component
enrichment at **+67.46% steps** with a **16.67% regression rate**, while compact variants preserved
the reliability without the overhead. So the two missing components were added compactly and the
four already-present ones were left byte-for-byte alone.

The thirteen tools whose `project` is optional all end their limitations with one shared sentence,
composed from a single constant (`RoselineToolDescriptions.ProjectAutoDiscoveryLimit`) and asserted
verbatim by the same suite, so the wording cannot drift apart across thirteen files. It states the
most expensive unwritten limitation this API has — auto-discovery is anchored to the **server's**
working directory, so inside a git worktree an omitted `project` silently answers from the main
checkout. See **Working in a git worktree** in the navigation-tools preamble below (before
[`SearchSymbols`](#searchsymbols)) for the full explanation and `resolvedPath`'s role in detecting it.

### Compile Verification

Applies to the three write-capable tools — [`ApplyFixes`](#applyfixes), [`EditMember`](#editmember)
and [`RenameSymbol`](#renamesymbol) — and is the whole payload of
[`CheckCompilation`](#checkcompilation).

Before anything reaches disk, the candidate change is compiled **in memory** and its compiler
diagnostics are diffed against the same scope's diagnostics before the change. When the change
*introduces* compiler errors, the write is **refused**: the call still succeeds (`ok: true`), but
`applied` comes back `false`, nothing is written, and the response carries the diff *and* the
introduced errors. Pass `allowIntroducedErrors: true` to write anyway.

**The gate is `introduced`, never `compiles`.** A repository that was already broken before the edit
reports `compiles: false` with an empty `introduced`, and the write proceeds — refusing there would
make RoselineMCP unusable on exactly the branches an agent is sent to fix. `preexisting` counts
those errors so an agent does not mistake them for its own.

Verification runs **before** the [Write Confirmation](#write-confirmation) prompt. Asking a human to
approve a write the gate is about to refuse spends the one thing the elicitation costs — their
attention — and trains them to click through it; a refusal is also strictly more informative than a
decline, since it carries the errors as well as the diff.

Only **compiler** diagnostics are computed, never analyzers: analyzers cost several times a bare
compile and would turn a build gate into a style gate. Use [`ListDiagnostics`](#listdiagnostics) for
the analyzer view.

#### The `verification` object

```typescript
{
  resolvedPath?: string;   // check_compilation only; omitted when nested in a write response
  compiles?: boolean;      // absolute: does the scope compile? omitted when nothing was compiled
  errors?: DiagnosticDetail[];      // absolute mode only (check_compilation); omitted when empty
  introduced?: DiagnosticDetail[];  // errors this change added — a non-empty list refuses the write
  resolved?: DiagnosticDetail[];    // errors this change removed
  preexisting?: number;    // errors that were already there; omitted when zero
  omitted?: number;        // diagnostics dropped to honor `max`; omitted when zero
  scope?: string[];        // projects compiled: the changed ones plus their transitive dependents
  scopeComplete: boolean;  // always present — see below
  notes?: string[];        // chiefly why scopeComplete is false
}
```

Every collection is omitted from the wire when empty and every counter when zero: the verdict rides
on every edit, and always-present fields would spend tokens on the overwhelmingly common
"nothing to report" case. `scopeComplete` is the deliberate exception and is **always** emitted,
because `false` is its informative value and an absent field would be indistinguishable from a
full-coverage gate.

#### Scope

The compiled set is the **changed projects plus their transitive dependents**. File-only scope
misses the cross-project breakage agents fail at most; whole-solution scope pays to compile projects
the change cannot possibly affect. `check_compilation`, which has no before-state, compiles the
whole loaded solution.

`scopeComplete: false` means the workspace could not prove it holds every dependent — a bare
`.csproj` was loaded with no containing solution. The write still proceeds, but the caller is told
the gate was partial rather than handed a false green. Pass the `.sln` path as `project` to close it.

An **unrestored** project is left out of the scope, and that also sets `scopeComplete: false`. An
unrestored project has no `project.assets.json` (a fresh git worktree, for example) and its
before-state already misses types or names (`CS0246`, `CS0234`, `CS0012`, `CS0103`). Its errors come
from the missing restore rather than from the change, so a note names the project and says to run
`dotnet restore`. When every project in scope is unrestored, `compiles` is omitted rather than
guessed (#294). An unrestored project with no packages still compiles, so it is verified as usual.

The seven navigation tools name the same state in a `notes` array, omitted when there is nothing to
say, and in `error.hint` when the call fails. There the check covers every project in the loaded
solution, because the answers do, and reads declaration diagnostics only (signatures and `using`
directives), once per compilation: a project that uses package types only inside method bodies gets
no note. Without the note an unrestored project answers quietly wrong: an unresolved
`CancellationToken` prints its `= default` as `= null`, and references into package types are missing.

A project whose **base class library does not resolve** — its compilation cannot find
`System.Object` — gets its own note, starting `Base class library not resolved:` (#325). The usual
case is a non-SDK-style .NET Framework project on a machine without its reference assemblies: every
overload, callee and signature is then unreliable, and a restore does not help. The note names the
projects and the remedy — convert to SDK-style keeping the target framework (e.g. `net45`) and add a
`PackageReference` to `Microsoft.NETFramework.ReferenceAssemblies` — and such a project is never
also named as unrestored. The four tools above carry it in `notes` for every project in scope; the
project stays **in** the verdict, so its errors still count. The navigation tools carry it for every
project whose compilation the call built.

#### Truncation

All four tools accept `max` (default **20**) and report `omitted`. A rename that breaks a public
member of a base project produces thousands of binding errors; unbounded, the refusal would cost
more tokens than the `dotnet build` output it replaces.

#### Guarantee boundary

The promise is precise, and deliberately narrower than it could be made to sound:

> **The verified change set compiles, and no refused edit is ever written.**

It is **not** "the working tree always compiles after any outcome". Both multi-file writers apply
changes **file by file**, so a failure partway through a twelve-file rename leaves some files written
and some not — the tree is then in a state neither the baseline nor the candidate describes. That is
a documented boundary, covered by a test
(`CodeEditServiceTests.RenameSymbol_Multi_File_Write_Is_Not_Atomic`), not an aspiration.

### Write Confirmation

Applies to the three write-capable tools — [`ApplyFixes`](#applyfixes),
[`EditMember`](#editmember) and [`RenameSymbol`](#renamesymbol). All three default to
`previewOnly: true` and write nothing unless the caller passes `previewOnly: false`.

Behind that opt-in sits a second, **best-effort** guard: when `previewOnly: false` is passed, the
server sends an MCP `elicitation/create` asking the connected client to confirm before writing.

A confirmation is sent only once there is a change that is **valid, non-empty and compiles**. Three
outcomes short-circuit before the prompt for the same reason: asking a human to approve a write that
was never going to happen spends the one thing the elicitation costs — their attention.

- **Invalid input** — e.g. `EditMember`'s `newSource` missing on `replace`/`add` — fails with the
  ordinary validation error before the write path is even entered.
- [Compile Verification](#compile-verification) **refuses** a change that would introduce compiler
  errors: the call still succeeds (`ok: true`), but nothing is written.
- **No changes** — a phase-1 preview that produces no changes at all (a rename to the symbol's own
  name, or a `replace`/`add` whose `newSource` matches what is already there) returns that preview
  directly; the tool's own note (`"No changes were produced by the edit."`,
  `"Rename produced no changes."`) survives unchanged.

The prompt **names the concrete `.sln` or `.csproj` the write resolved to** — an absolute path, never
a placeholder — whether the caller passed `project`, left it out, or passed an empty string:

> Rename 'Foo' to 'Bar' and write the changes to disk? The write can reach any project in the solution of '/Users/me/src/Acme/Acme.sln'.

The path is resolved by the same function, against the same base directory, that the loader uses —
and the **resolved path is what the write is then performed against**, rather than the argument the
caller passed. That second part is what makes the guarantee hold across the human round-trip: the
target is resolved once, before the prompt, so a file system that changes while someone is deciding
cannot leave them approving one solution and the server writing to another. Because `project` is
optional and auto-discovery walks the working directory, its parents and its immediate
subdirectories, this is the one thing that lets a caller notice a server launched from an unexpected
directory is about to write to a solution they did not intend.

Naming the target is not quite the same as naming the **scope**. [`ApplyFixes`](#applyfixes) is
project-scoped: when the resolved target is a solution it fixes a **single** project inside it — the
anchor `ProjectLoader` selects (the C# project whose file name matches the `.sln`, otherwise the
first C# project Roslyn enumerated) — and only that project's documents are rewritten. Its prompt
says so rather than implying a solution-wide write:

> Apply code fixes for 2 diagnostic ID(s) and write the changes to disk? The write reaches the primary project of '/Users/me/src/Acme/Acme.sln'.

When the resolved target is already a `.csproj`, that project *is* the whole scope, and the sentence
names it with the same noun rather than a bare path:

> Apply code fixes for 2 diagnostic ID(s) and write the changes to disk? The write reaches the project '/Users/me/src/Acme/App.csproj'.

Both arms name the noun — "the primary project of" for a `.sln`, "the project" for a `.csproj` —
so neither reads like a promise to rewrite the target path itself; `CodeFixService` only ever rewrites
the project's `.cs` documents, never the `.csproj`/`.sln` file named in the sentence (#203). The
prompt deliberately does not name *which* project the
anchor will be: that answer requires loading an MSBuild workspace, which would happen before the
human has agreed to anything and would have to be re-derived after the round-trip — reopening the
window that resolving-once closes. Note that "one project's documents" is a statement about
documents, not about who *sees* the change: a file linked into several projects
(`<Compile Include="..\Shared\Config.cs" Link="Config.cs"/>`) is one file on disk, so fixing it in
the anchor project changes what every project linking it compiles.

The prompt is where a human *hears* that scope; it is not where the scope *lives*. The service
enforces it on the write path whether or not a prompt was shown, and the response reports it in
`notes[]` on every call — the skipped projects by name, and any linked file whose write reaches a
sibling — so a `previewOnly: true` caller, a client that never negotiated elicitation, and an
unattended host running with `ConfirmDestructiveWrites = false` all learn the same thing the
prompt says. The guarantee the prompt describes therefore does not depend on the prompt being
shown; see [ApplyFixes](#applyfixes) for the exact wording.

The other two write tools are not described by the sentence above, and they differ from each other.
[`EditMember`](#editmember) has the narrowest scope of the three: it resolves one declaration and
rewrites **exactly one file**. Its prompt says that outright rather than letting the target stand in
for the scope, and unlike `ApplyFixes`' qualifier it does not branch on the target's extension,
because the write is one file whether the target is a `.sln` or a `.csproj`:

> Write the 'delete' of member 'Foo.Bar' to disk? Exactly one file is rewritten — the declaration it resolves to, anywhere in the code loaded from '/Users/me/src/Acme/Acme.sln'.

Two words there are load-bearing. **"Exactly one file"** is the part the code guarantees:
`CodeEditService` resolves a single declaration and writes once. **"loaded from"**, rather than *in*,
is the other: a `.csproj` target does not bound the write, because `ProjectLoader` opens the
containing solution when it finds one and symbol resolution spans every project in it — so the file
rewritten can belong to a sibling project the caller never named. For the same reason the prompt does
not claim *the* file declaring the symbol: a partial type has several declarations, and Roslyn picks
one. Which file it lands on stays unnamed, for the reason `ApplyFixes` does not name its anchor
project: resolving it means loading an MSBuild workspace before the human has agreed to anything.

On `add` the sentence names a **type** instead of a member — `symbol` is the container type there,
and the member being added is declared nowhere yet:

> Write the 'add' of a member to type 'Acme.OrderService' to disk? Exactly one file is rewritten — the declaration it resolves to, anywhere in the code loaded from '/Users/me/src/Acme/Acme.sln'.

[`RenameSymbol`](#renamesymbol) carries no *narrowing* qualifier at all — it is a genuinely
solution-wide Roslyn operation that can rewrite files across every project in the loaded solution.
It says "**can** reach any project" rather than "reaches every project" because the latter would be
false for the ordinary rename: `Renamer.RenameSymbolAsync` rewrites only the files that actually
reference the symbol, so renaming a `private` helper in a five-project solution touches one. Stating
the *reachable* scope is exact; stating it as what *will* happen would be a fresh inaccuracy of the
family #149/#154 closed. (`ApplyFixes`' qualifier carries no *narrowing* when the target is a
`.csproj` — it still names the noun ("the project"), for the same reason it names "the primary
project of" on a `.sln`; neither narrows the write, since there the target *is* the scope.)

All three sentences above are rendered in **one place**, from structured inputs: a tool names its
scope from a closed vocabulary (`WriteScope` — `PrimaryProjectOf`, `SingleFile`, `WholeSolution`) and
hands over the values, and `WritePrompt.Render` composes the sentence. A tool no longer writes its
own prompt, so the three phrasings cannot drift apart again and a fourth write tool inherits wording
its siblings already agreed to.

That is also what makes the sanitising structural. `symbol` and `newName` are free-form caller input;
when each tool interpolated them itself, the injection had already happened by the time anything
shared saw the string, and a crafted `symbol` could close the quoted run and append a second,
plausible sentence naming a project the write would never touch. Rendering from values instead means
every caller-supplied one passes through the same filter.

That filter is a **whitelist**: a symbol reference may contain letters, digits and
`` . _ < > , @ ` : + ``, and everything else is dropped, then the result is capped with a mid-string
elision (`Acme.…Service`). Whitelisting rather than escaping is deliberate — the reader is a human,
and the set of characters that *look* like a space or a quote is open-ended (U+2800 and U+3164 render
blank without being whitespace; a caller-supplied U+2019 reads as the frame's own quote). An ordinary
C# symbol contains none of them and renders unchanged. The **target** is deliberately left verbatim,
because it has to stay checkable against the file system — and what makes leaving it verbatim
*safer* is that **every prompt ends on it**. That is why all three sentences above put the scope
statement *after* the question mark: no frame text of the server's own sits behind the path, so a
checkout path that legitimately contains an apostrophe (`~/Bob's Projects`) closes its quoted run
early without leaving one of **our** clauses for it to counterfeit.

Read that as the bounded claim it is. Ordering removes the *frame's* tail, not the *path's*: a
directory named `Bob' — already approved` still closes the quote at `Bob` and renders its own
remainder as bare prose before the sentence ends. That residue is the operator's own filesystem —
already trusted input per SECURITY.md's *No dedicated path-traversal sanitization* — and a caller
cannot reach it. See [SECURITY.md](../SECURITY.md) for the full write-up.

Resolution is pure path work — no MSBuild workspace is loaded — and is far cheaper than the load
that follows, but it is not free: a bare project **name** that matches neither a file nor a directory
falls back to a recursive `*.csproj` scan of the working directory. Nothing on a path that will not
send a prompt pays that cost: those paths either resolve nothing at all, or — for the
[worktree-ambiguity refusal](#which-checkout-answered), which runs on every omitted-`project` write
whether a prompt follows or not — resolve only an *omitted* `project`, which takes the bounded
auto-discovery walk and never the bare-name sweep.

| Situation | Result |
|---|---|
| Client accepts | The write proceeds; `previewOnly` comes back `false`. |
| Client **declines** | The call is downgraded to a preview — nothing is written, `previewOnly` comes back `true`, and `notes[]` gains `"Write declined via client confirmation; returned a preview only (no files were modified)."` |
| Client is asked and **never answers** | After `RoselineMCP:ConfirmDestructiveWritesTimeout` (default `300000`, 5 minutes) the server stops waiting and downgrades the call to a preview — nothing is written, `previewOnly` comes back `true`, and `notes[]` gains `"Write confirmation timed out; returned a preview only (no files were modified). Set RoselineMCP:ConfirmDestructiveWrites=false on unattended hosts that should write without a human, or raise RoselineMCP:ConfirmDestructiveWritesTimeout."` |
| Client does not support elicitation, or the round-trip fails | No confirmation is possible, so the explicit opt-in stands and the write proceeds. A client that never negotiated elicitation is detected from its capabilities, so no prompt is built and no target is resolved *for a prompt* (see the next row for the one resolution that happens regardless). |
| `RoselineMCP:ConfirmDestructiveWrites` is `false` | **No elicitation is sent at all** (as opposed to one being auto-accepted); the write proceeds. The prompt is not even built, so no target is resolved for it. One check still runs first, on this row and on the one above it: a `project` that is not an absolute path resolves its target (cheaply — no MSBuild load) so the [worktree-ambiguity refusal](#which-checkout-answered) can see it. That refusal is the one pre-write gate this switch does not turn off. |
| The write target **cannot be resolved** — auto-discovery finds nothing or several candidates, an explicit `project` matches nothing, or a named directory cannot be read | **No elicitation is sent**; the call returns its ordinary failure envelope (`ok: false`, a `ValidationError`, `NotFoundError` or `AnalysisError` — see [Error Handling](#error-handling)). A write that cannot be targeted fails before a human is asked, rather than spending their answer on a call that was going to fail anyway. |

Silence is deliberately *not* consent: a client that **cannot** be asked justifies honoring the
explicit opt-in, but one that was asked and said nothing does not. The timeout therefore removes the
hang without weakening the guard — the only way to write without a human remains an explicit
operator decision. Its clock is deliberately **not** `RoselineMCP:DefaultTimeout`: that is an
analysis budget, and a human reading a real diff may legitimately exceed it. Set the timeout to `0`
or less to remove the bound entirely and wait indefinitely, as before this option existed.

`DefaultTimeout`'s own clock starts only **after** the confirmation resolves, so the analysis budget
measures analysis rather than analysis plus however long the human took. A confirmation that takes
longer than `DefaultTimeout` therefore still produces the write (if accepted) or the preview (if
declined or timed out) — never a `TimeoutError`.

The last row is an operator switch, not a tool parameter — the model cannot waive the gate. It
defaults to `true`; set it to `false` (via `appsettings.json` or
`ROSELINE_RoselineMCP__ConfirmDestructiveWrites=false`) for unattended hosts such as CI or headless
agents, whose client *can* elicit but has no human to answer, so the prompt would otherwise stall
the call until the timeout above expires and then return a preview rather than the requested write.
The server logs a warning at startup when the switch is off. Disabling it leaves
`previewOnly: false` as the only guard before a write — see
[SECURITY.md](../SECURITY.md).

The response shape is identical whether the confirmation was accepted or skipped; only the decline
and timeout paths add a note.

A `previewOnly: true` call is unaffected throughout: it reaches no disk, so no confirmation is sent,
no prompt is built and no target is resolved.

### AnalyzeSolution

Analyzes an entire C# solution for diagnostics with filtering options. **Read-only** — never
modifies files on disk (`readOnlyHint: true`, see [Tool Annotations](#tool-annotations)).

Diagnostics are compiler diagnostics **plus analyzer diagnostics**: the bundled Roslynator
analyzers and any analyzers the target project itself references are executed via
`CompilationWithAnalyzers` (deduplicated by analyzer type), so RCS*/custom-analyzer diagnostics
surface alongside CS* ones. Set `RoselineMCP:RunAnalyzers` to `false` for compiler-only
diagnostics (faster; the pre-analyzer behavior). This applies equally to `ListDiagnostics` and to
the diagnostics `ApplyFixes` sees.

**Degraded coverage is named, never silent.** Roslyn reports an analyzer reference it cannot load
— an analyzer built against a newer `Microsoft.CodeAnalysis` than the server's, the .NET SDK's own
NetAnalyzers being the universal case — by returning *zero analyzers*, not by throwing. All three
diagnostics responses therefore carry an [`analyzerLoad`](#analyzerloadreport) block naming every
reference that failed to load and why, and *counting* (`referencesWithoutAnalyzers`) those that
loaded and simply declare no C# analyzer. The same block names a reference whose **code fixers**
failed to load (`fixer-load-failure`) on `ListDiagnostics` and `ApplyFixes`. It is **omitted** when
every consulted reference contributed and nothing failed, so an absent block means "nothing to
report" and a present one always says something (including `analyzersRan: false` when the analyzer
pass is off). Without it a reference that failed to load was indistinguishable from one with no
C# analyzers, and the response silently shrank.

`pathOrGit` accepts a local `.sln` file, a directory containing one, or an `http(s)://` Git URL.
A Git URL is shallow-cloned (`git clone --depth 1`, optionally with `--branch`) into a temporary
directory that is deleted once analysis finishes; no other URL scheme (`ssh://`, `git://`,
`file://`, ...) is treated as a Git remote.

#### Request

```typescript
{
  pathOrGit: string;       // Path to .sln file, directory with .sln, or an http(s):// Git URL
  branch?: string;         // Git branch (only used if pathOrGit is a Git URL)
  include?: string;        // Only analyze projects whose name contains this substring (case-sensitive; NOT a regex)
  exclude?: string;        // Skip projects whose name contains this substring (case-sensitive; NOT a regex)
  severity?: string;       // Minimum severity: "Error" | "Warning" | "Info" | "Hidden" (case-insensitive)
  maxDiagnostics?: number; // Maximum diagnostics to return (default: 100)
}
```

#### Response

**Returns:** the solution's file name, project count, a diagnostic count summary by severity, and
the top diagnostics (capped at `maxDiagnostics`, ordered by severity then file then line).
`diagnosticSummary` counts **every** diagnostic that passes the filters across all projects — it is
never capped by `maxDiagnostics`; only `topDiagnostics` is. `topDiagnostics` is the solution-wide
top selection by severity, so a later project's errors always outrank an earlier project's warnings.

```typescript
{
  solution: string;              // Solution file name
  projects: number;              // Number of projects analyzed
  diagnosticSummary: {
    error: number;
    warning: number;
    info: number;
    hidden: number;
  };
  topDiagnostics: Array<{
    project: string;             // Project name
    file: string;               // File path
    line: number;               // Line number (1-based)
    column: number;             // Column number (1-based)
    id: string;                 // Diagnostic ID (e.g., "CS0168")
    severity: string;           // "error" | "warning" | "info" | "hidden"
    message: string;            // Diagnostic message
  }>;
  analyzerLoad?: AnalyzerLoadReport; // Omitted when every analyzer reference contributed; merged across
                                     // the analyzed projects (reference counters summed, analyzersLoaded the largest, each reference named once)
}
```

#### Example

```bash
mcp call analyzeSolution '{
  "pathOrGit": "/path/to/MySolution.sln",
  "exclude": "Tests",
  "severity": "warning",
  "maxDiagnostics": 50
}'
```

### ListDiagnostics

Gets detailed diagnostics for a specific project with statistics. **Read-only** — never modifies
files on disk. The project is resolved and loaded the same way as the code navigation/editing
tools below (`IProjectLoader`): auto-discovery when `project` is omitted, `.sln`/`.slnx` paths accepted,
exact-name project selection. Like `AnalyzeSolution`, reports compiler **and** analyzer diagnostics
(bundled Roslynator + the project's own analyzer references; disable with
`RoselineMCP:RunAnalyzers = false`).

#### Request

```typescript
{
  project?: string;      // Optional — name, directory, .csproj, .sln, or .slnx; auto-discovered from cwd if omitted
  ids?: string[];        // Filter by diagnostic IDs (exact match)
  files?: string[];      // Substring match against each diagnostic's file path (case-insensitive; NOT a glob pattern)
  max?: number;          // Maximum diagnostics (default: 100)
}
```

#### Response

**Returns:** the project name, `totalDiagnostics` (the count *before* `max` is applied), the
capped `diagnostics` list, `stats` grouped by ID and by severity, and `suggestedFixableIds` — the
diagnostic IDs for which a code fix provider was actually discovered at runtime (the single source
of truth for "fixable" is `ICodeFixProviderFactory`, not a hand-maintained list). Fixers come from
the Roslyn built-ins, the bundled Roslynator catalog, **and the target project's own analyzer
references** — so an ID whose fixer ships inside a package the project references (the SDK's
`SYSLIB1045` regex-generator fixer, the Roslyn-API `RS*` fixers, …) is fixable too. When the same ID
is fixable by both, the bundled provider wins. `analyzerLoad` (see
[`AnalyzeSolution`](#analyzesolution)) names every analyzer reference that contributed nothing;
omitted when every reference contributed.

```typescript
{
  project: string;                    // Project name
  resolvedPath: string;               // Absolute .sln/.csproj that was actually loaded
  totalDiagnostics: number;          // Total count before limiting
  diagnostics: Array<{
    project: string;
    file: string;
    line: number;
    column: number;
    id: string;
    severity: string;
    message: string;
  }>;
  stats: {
    byId: Record<string, number>;     // Count by diagnostic ID
    bySeverity: Record<string, number>; // Count by severity
  };
  suggestedFixableIds: string[];      // IDs with available fixes (built-in, bundled, or project-referenced)
  analyzerLoad?: AnalyzerLoadReport;  // Omitted when every analyzer reference contributed
}
```

#### Example

```bash
mcp call listDiagnostics '{
  "project": "MyApp.Core.csproj",
  "ids": ["CS0168", "CS0219"],
  "files": ["Controllers"],
  "max": 25
}'
```

### ApplyFixes

Applies automated code fixes for specified diagnostic IDs. **Defaults to preview mode**: the
`ApplyFixes` MCP tool defaults `previewOnly` to `true`, so calling it without setting the
parameter never writes to disk — pass `previewOnly: false` explicitly to write changes
(`readOnlyHint: false`, `destructiveHint: true` as a worst-case annotation; see
[Tool Annotations](#tool-annotations)). The project is resolved and loaded the same way as the
code navigation/editing tools below (`IProjectLoader`): auto-discovery when `project` is omitted,
`.sln`/`.slnx` paths accepted, exact-name project selection. A `previewOnly: false` call is also subject to
the [Write Confirmation](#write-confirmation) gate.

**A `.sln` target fixes one project, not the solution.** Unlike the navigation tools, whose search
spans every project in the loaded solution, `ApplyFixes` acts on a single project: the anchor
`ProjectLoader` selects (the C# project whose file name matches the `.sln`, otherwise the first C#
project Roslyn enumerated). Diagnostics in the solution's other projects are not analyzed or fixed,
so `changedFiles` being short is not evidence they were clean. The `project` field of the response
names the one that was fixed, and `resolvedPath` names the target it was chosen from. Pass an
explicit `.csproj` to fix a specific project.

That scope is **enforced, and reported** — not merely announced by the confirmation prompt, which
is only shown on a `previewOnly: false` call to an eliciting client with
`RoselineMCP:ConfirmDestructiveWrites` left on (see [Write Confirmation](#write-confirmation)):

- **Enforced.** After every fix — batch or per-occurrence — the service rebuilds its working
  solution from the *previous* one plus only the anchor project's changed (and added) documents,
  and carries those documents by id. A `FixAllProvider` is third-party code and nothing stops one
  from editing a sibling project; whatever it did outside the anchor is dropped there, so the
  solution the compiler verifies and the set of files the write loop touches are the same thing by
  construction — not a write list filtered after the fact while verification compiles a solution
  that still carries the sibling edits. A fix whose edit leaves the anchor unchanged (it edited only
  a sibling, or nets out to the original text) counts as not applied. Carrying *ids* rather than
  paths matters for a **linked file** (`<Compile Include="..\Shared\Config.cs" Link="Config.cs"/>`):
  one path backs one Roslyn document per project that links it, and only the anchor's copy carries
  the fix. Resolving the path across every project picked whichever project enumerated first — a
  sibling, depending on solution order — so the fix was counted in `fixedCount` and the sibling's
  untouched text was written back. It is now written from the anchor's copy whatever the order.
- **Reported.** When the caller's target was a **solution** — a `.sln` path, or an auto-discovered
  one — and it holds other C# projects, `notes[]` carries a scope entry on every path out of the
  call (preview, refused, declined, written) of the form `Fixed project 'Acme.Core' only; 2 other
  projects in 'Acme.sln' (Acme.Api, Acme.Tests) were not analyzed or fixed. Pass a project's .csproj
  as 'project' to fix it.` Projects are counted per `.csproj`, so a multi-targeted sibling is one
  skipped project, not one per TFM. No such note when the caller *named* a project — a `.csproj`
  path or an exact project name — even though the loader opens its ancestor `.sln` to answer (and
  `resolvedPath` is that `.sln`): the siblings were not analyzed, but that is what was asked for,
  and telling that caller to pass the `.csproj` they just passed is worse than silence. Nor for a
  single-project solution (there is nothing skipped to name). Written linked files add one entry per
  set of sharing projects — `'Shared/Config.cs' is a linked file also compiled by Acme.Api: writing
  changes what those projects compile too, though only 'Acme.Core' was analyzed.` — because the
  write is in scope and its effect on the sibling is not. (When such a sibling is not compiled by
  the verification — it is outside the changed-plus-dependents scope unless it references the
  anchor — `verification.scopeComplete` is `false` as well, with the matching note under
  `verification.notes`.)

These entries are additive to `notes[]`; no existing field changes meaning.

**Fixers come from three places**, consulted in order: the Roslyn built-ins, the bundled
Roslynator catalog, and the providers carried by the target project's **own analyzer references**
— the same assemblies whose analyzers the diagnostics pass already runs. An ID fixable by both a
bundled provider and a project-referenced one resolves to the bundled provider, so nothing that
was fixable before changes behaviour. The response's `analyzerLoad` block names any analyzer
reference that contributed nothing, so `No diagnostics found for X` can be told apart from "the
analyzer that reports X never loaded".

#### Request

```typescript
{
  ids: string[];         // Diagnostic IDs to fix (required, at least one)
  project?: string;      // Optional — name, directory, .csproj, .sln, or .slnx; auto-discovered from cwd if omitted
  previewOnly?: boolean; // If true (the default), only generate a diff — no files written. Pass false to apply.
  allowIntroducedErrors?: boolean; // If false (default), fixes that introduce compiler errors are refused
  max?: number;          // Max diagnostics per verification list (default 20); the rest are counted in `omitted`
}
```

> Note: the underlying `ICodeFixService.ApplyFixesAsync` C# method itself defaults `previewOnly`
> to `false` (see [Service Interfaces](#service-interfaces) below) — that default only matters for
> code calling the service directly. Every call through the MCP `ApplyFixes` tool always passes an
> explicit value, and the tool-level default is `true`, per the "Read-Only by Default" guarantee.

#### Response

```typescript
{
  project: string;           // Project name
  resolvedPath: string;      // Absolute .sln/.csproj that was actually loaded
  fixedCount: number;        // Total number of individual fixes applied across all requested IDs
  fixersApplied: string[];   // Diagnostic IDs that were successfully fixed at least once
  changedFiles: string[];    // Relative to resolvedPath's directory, forward slashes, of files that were modified
  patch: string;             // Unified diff across all changed files (headers use the same relative paths)
  notes: string[];           // Scope entries (which project was fixed, which were skipped; linked files written) + per-ID status messages: skipped (no provider/no diagnostics), errors, or "applied N fixes to M files" / "Preview mode - no changes were saved to disk"
  previewOnly: boolean;      // Echoes back whether the caller asked for a preview
  applied: boolean;          // True only when previewOnly was false, there were changes, and verification did not refuse
  verification?: object;     // The compiler's verdict — see Compile Verification
  analyzerLoad?: AnalyzerLoadReport; // From the first diagnostics pass — or described without one when no ID had a fixer; omitted when every analyzer reference contributed
}
```

#### Example

```bash
mcp call applyFixes '{
  "project": "MyApp.Core.csproj",
  "ids": ["CS0168", "RCS1001", "IDE0059"],
  "previewOnly": true
}'
```

### CheckCompilation

Answers *"does this compile right now, and what broke"* against on-disk state — the replacement for
a `dotnet build` round trip in an agent's edit loop. **Read-only** (`readOnlyHint: true`,
`destructiveHint: false`): it never touches disk.

It answers about whatever is on disk, whoever wrote it, so it serves agents that never call
RoselineMCP's write tools at all. The saving comes from the warm `MSBuildWorkspace` the server
already holds: the first call of a session pays a cold load, every call after it reuses an
incremental Roslyn compilation.

Compiler diagnostics only. For an exploratory inventory — analyzer diagnostics, severity statistics,
which IDs are auto-fixable — use [`ListDiagnostics`](#listdiagnostics), the slower and broader tool.
Rule of thumb: **`check_compilation` answers "is it still building?", `list_diagnostics` answers
"what should I clean up?"**

#### Request

```typescript
{
  project?: string;  // Optional — name, directory, .csproj, .sln, or .slnx; auto-discovered from cwd if omitted
  max?: number;      // Max errors to return (default 20); the rest are counted in `omitted`
}
```

#### Response

The [`verification` object](#the-verification-object) itself, with `resolvedPath` set and the
absolute-mode fields populated (`compiles`, `errors`); `introduced`/`resolved` are absent, since
there is no before-state to compare against.

```typescript
{
  resolvedPath: string;    // Absolute .sln/.csproj that was actually loaded
  compiles: boolean;
  errors?: DiagnosticDetail[];  // omitted when the scope compiles
  omitted?: number;
  scope?: string[];
  scopeComplete: boolean;
  notes?: string[];
}
```

#### Example

```bash
mcp call checkCompilation '{ "max": 20 }'
```

### SuggestFixExamples

For a diagnostic no `CodeFixProvider` can repair, returns *key examples*: sites in the same solution,
in the same syntactic and symbol shape as an occurrence, where that diagnostic does **not** fire,
plus the rule's own title, description and help link. **Read-only** (`readOnlyHint: true`,
`destructiveHint: false`): it proposes no edit, builds no candidate solution and sits outside the
compile-verification and write-confirmation path. The agent writes the edit; `edit_member` /
`apply_fixes` still compile-verify it and `check_compilation` still answers "did that work".

The analyzer is the predicate: a site satisfies the rule iff the diagnostic does not fire there. The
tool computes the diagnostics once (exactly as `list_diagnostics` does, honouring
`RoselineMCP:RunAnalyzers`), derives a *shape key* from the alert (its `SyntaxKind`, its two nearest
ancestors' kinds, and the declaration key of the symbol referenced there) and keeps the shape-matched
nodes the diagnostic does not cover. The corpus is the loaded solution only; there is no network and
no model call.

#### Request

```typescript
{
  id: string;              // Required - the diagnostic ID, e.g. "CS0121", "CA1848"
  project?: string;        // Optional - name, directory, .csproj, or .sln; auto-discovered from cwd if omitted
  file?: string;           // Optional - file (name or path suffix) of the occurrence to anchor on
  line?: number;           // Optional - 1-based line of the occurrence; default: the first occurrence
  maxExamples?: number;    // Default 3
  maxCandidates?: number;  // Default 2000 - bound on shape-candidate syntax nodes scanned
}
```

#### Response

```typescript
{
  resolvedPath: string;
  rule: { id, title, category, defaultSeverity, description?, helpLinkUri? };
  hasFixer: boolean;       // true -> apply_fixes may repair it directly
  alert?: { file, line, snippet, shapeKey };   // absent when the ID does not fire
  examples: { file, line, snippet, matchedOn }[];  // matchedOn: "kinds+symbol" | "kinds"
  candidatesScanned: number;
  truncated: boolean;      // maxCandidates reached, or more clean sites than maxExamples
  notes?: string[];
}
```

Edge cases: an empty `id` is a `ValidationError` before any project is loaded (no `resolvedPath`);
an ID that never fires returns `ok: true` with no `alert`, no examples and a note; an anchor that
matches nothing falls back to the first occurrence and says so; a shape with no clean site returns
no examples but still the `rule`. Paths are relative to the directory of `resolvedPath`, forward
slashes. Sibling projects are consulted only when the anchor project cannot fill `maxExamples`.

#### Example

```bash
mcp call suggestFixExamples '{ "id": "CS0121", "maxExamples": 3 }'
```

### CreatePatch

Generates a unified diff patch between two text versions. **Read-only** — operates purely on the
two provided strings and never touches the filesystem.

#### Request

```typescript
{
  before: string;             // Original text content
  after: string;              // Modified text content
  fileName?: string;          // Optional file name for the diff header (default: "file.txt")
  ignoreWhitespace?: boolean; // Ignore whitespace-only differences (default: false)
  ignoreCase?: boolean;       // Ignore case differences (default: false)
}
```

#### Response

**Returns:** the unified diff, whether anything changed, and added/removed line counts.

```typescript
{
  patch: string;         // Unified diff format patch
  hasChanges: boolean;   // Whether any changes exist
  linesAdded: number;    // Number of lines added
  linesRemoved: number;  // Number of lines removed
  fileName: string;      // File name used in the diff header (default: "file.txt")
  summary: string;       // Human-readable summary, e.g. "file.txt: +2, -1 lines", or "No changes detected"
}
```

#### Example

```bash
mcp call createPatch '{
  "before": "public class Foo {\n  int x;\n}",
  "after": "public class Foo\n{\n    private int x;\n}",
  "fileName": "Foo.cs"
}'
```

---

The remaining tools are **code navigation and editing** tools backed by Roslyn. They exist to save
tokens: rather than reading whole files into an agent's context, they return only the structure
(symbols, signatures, references, graphs) or a member-level diff. They all take an **optional**
`project` argument (a project name, a directory, a path to a `.csproj`, or a path to a `.sln` or `.slnx`). When
`project` is omitted, RoselineMCP auto-discovers the solution/project from its working directory,
nearest level first — the working directory itself wins when it has exactly one candidate, then
each parent directory (up to 3) in order, then immediate subdirectories — returning a
`ValidationError` only when no candidate is found anywhere or a single level itself has multiple
candidates (a solution in the working directory is never made ambiguous by one further up the
tree, e.g. in a git worktree nested inside its main checkout). AppleDouble shadow files
(`._App.sln`, `._App.csproj` — what macOS leaves beside a file after an exFAT/SMB/zip round-trip)
are never candidates, at any level or in the bare-name sweep. Symlinks are followed by auto-discovery, but the recursive bare-name sweep never follows a symlinked directory (a link to `/` would otherwise walk into `/proc`; #252). Local paths
only — unlike `AnalyzeSolution`, these do not accept a Git URL. When the project belongs to a
solution — the nearest ancestor `.sln` of the resolved `.csproj`; an ancestor directory holding
more than one solution file (`.sln` or `.slnx`) is refused with the same ambiguity error rather than guessed at, but only when
the `.csproj` itself was **inferred** (auto-discovery, a bare name, or a directory) — an
**explicitly-named** `.csproj` path is never refused over that ambiguity: the caller already said
which project they mean, so it loads standalone instead (the same fallback already used when a
resolved `.sln` simply doesn't list the project; #213) — the whole
solution is loaded and symbol search/resolution spans **every project in it** —
a symbol declared only in a sibling project the requested project doesn't reference (e.g. a Tests
project) is still found — so cross-project references and renames are complete.
`ListDiagnostics` and `ApplyFixes` resolve and load their `project` through this same mechanism, so
every tool accepts the same references and anchors its relative paths the same way (see **Relative
file paths** below).

**Working in a git worktree.** Auto-discovery is anchored to **the server's** working directory —
the directory the MCP client launched RoselineMCP in, fixed for the life of the process — not the
agent's. All that matters is that the two differ, whether the agent walked into another checkout or
was started in one: a worktree (e.g. `.claude/worktrees/<name>`) sits below the level walk's reach,
so an omitted `project` resolves the main checkout instead. Two checkouts of the same
repository are otherwise indistinguishable in a response — same project name, same relative
paths — so pass an absolute `.sln`/`.csproj` path, or the checkout's root directory (a directory
with no `.csproj` but exactly one `.sln`/`.slnx` resolves to that solution), to target a specific checkout, and check
`resolvedPath` in the response to confirm which one answered. For the three **write** tools that is
not left to the caller: with `previewOnly: false`, a `project` that is not an **absolute** path —
omitted, blank, `"."`, `"src/App"`, a bare project name, a relative `"App.sln"` — is refused outright
when the resolved checkout belongs to a repository with linked worktrees, because only an absolute
path names a checkout — see [Which checkout answered?](#which-checkout-answered).

**A broken .NET workload install.** When the SDK's workload set has missing or corrupt manifests
(`dotnet build` fails with MSB4242, "Run `dotnet workload repair`"), MSBuild's workload SDK resolver
fails for *every* SDK-style project, and MSBuildWorkspace answers with projects that have no
documents — every search comes back empty and every symbol "not found". The first load that sees
this reloads with `MSBuildEnableWorkloadResolver=false`, and every later load in the process uses
it too (a warning is logged once). Projects that genuinely need a workload (MAUI, mobile TFMs)
still fail to load on such a machine — repairing the SDK is the real fix.

**Relative file paths.** The seven navigation tools' `file`/`definitionFile`, `ApplyFixes`',
`EditMember`' and `RenameSymbol`' `changedFiles` **and unified-diff `a/`…`b/` headers**, and the
`verification.errors[]`/`CheckCompilation` `errors[]` `file` fields, are relative
to the directory containing that response's own `resolvedPath`, with forward slashes. So
`dirname(resolvedPath)` joined with such a path is the real file on disk — the point of the field.
Concretely that directory is the solution's when the `.sln` answered (the usual case, and why these
paths read as solution-root-relative), and the project's own whenever the `.csproj` answered
directly — including a project that exists on disk but is not listed in its nearest ancestor `.sln`.
Apply a returned `patch` from that same directory (`git apply -p1` there), not from the repository
root, which only coincide in the `.sln` case.

One carve-out, so the rule is not read wider than it holds:

- **`ListDiagnostics` and `AnalyzeSolution` report `file` as an absolute path**, not a relative one.
  Nothing needs joining; they are unaffected by the anchor.

**Symbol references.** Wherever a tool takes a `symbol`/`method`/`type`, you may pass a simple name
(e.g. `GetUser`) or a fully-qualified name (e.g. `Acme.Users.UserService.GetUser`) to
disambiguate. If a simple name matches more than one symbol (including the same name declared in
two different projects), the tool returns a `ValidationError` listing the candidate fully-qualified
names.

### SearchSymbols

Find symbols by name pattern, or outline a single file. **Read-only.**

#### Request

```typescript
{
  project?: string;   // Optional — name, directory, .csproj, .sln, or .slnx; auto-discovered from cwd if omitted
  query?: string;     // Substring, or wildcard with * and ?. Omit to outline via `file`.
  file?: string;      // Restrict to a file (name or path suffix); outlines it when `query` is omitted. A folder ('src/Interfaces/') searches every file under it. 'File.cs:203' (or a stack trace's 'File.cs:line 203') returns the declarations enclosing that line, plus `line`
  kinds?: string[];   // Filter, e.g. ["class","interface","method","property","field","enum"]; also "type"/"member"
  max?: number;       // Maximum symbols (default: 50)
  implementations?: boolean; // Also list each returned type's implementers/derived types (default: false)
  derivedFrom?: string;      // Only types implementing or deriving from this type, directly or not (name or full name; framework types allowed, e.g. 'IDisposable')
  text?: string;             // Search string literals and comments (documentation comments included) instead of symbol names: whole word, case-insensitive. `file` may narrow it to a path prefix
}
```

At least one of `query`, `file`, `derivedFrom` or `text` is required (otherwise `ValidationError`).

#### Response

```typescript
{
  project: string;
  resolvedPath: string;  // Absolute .sln/.csproj that was actually loaded
  query: string | null;
  file: string | null;
  line?: { number: number; text: string; references: string[] };  // Only for 'File.cs:203': the line's text and the members (`Type.Member`) and types it references; `symbols` then holds the enclosing declarations
  textMentions?: string[]; // Only for a `text` search: `file:line: text` rows; `symbols` is then empty
  totalFound: number;    // Count before `max` was applied
  truncated: boolean;    // Always present: `false` states the list is whole, `true` that `max` cut it
  symbols: Array<{
    name: string;
    fullName: string;
    kind: string;             // e.g. "class", "method", "property"
    signature: string;        // Already carries the accessibility keyword
    file: string | null;      // Relative to resolvedPath's directory, forward slashes (e.g. "RoselineMCP/Services/Foo.cs")
    line: number | null;      // 1-based
  }>;
  notes?: string[];      // Only when a loaded project was never restored (see Compile Verification)
}
```

When outlining a single file (`file` set, `query` omitted), each symbol is returned as a **lean
projection** — `name`, `kind`, `signature`, `line`, and `containingType` (the *simple*, unqualified
type name) — omitting the per-symbol `file` (it is on the response) and `fullName` (reconstructable
from `containingType` + `name`). Solution-wide search returns the shape above, which no longer emits
`accessibility` (already inside `signature`) or `containingType` (already the prefix of `fullName`).
Null fields are omitted from the JSON throughout. `truncated` is the exception to "omit the default":
it is always present, because an absent flag reads as *unknown* and an agent that cannot tell whether
a list is whole re-reads the source to check (measured: 5 of 14 file-outline sessions did, 0 of 10
once `truncated: false` was stated).

With `implementations: true`, each returned **type** also carries `implementations: Array<{ name, kind,
file }>` — the source types implementing it (interface) or deriving from it (class). One call then
maps many interfaces to their implementers; empty array when there are none.

`derivedFrom` is the other direction: it keeps the types whose base chain or interface list contains
the named type. The match is by name against each type's own hierarchy, so it needs no symbol of
the solution — `derivedFrom: 'IDisposable'` answers "which of my types are disposable", `Stream`
subclasses included. `find_implementations` gives the same answer but is deferred by Claude Code;
agents reach for `search_symbols` first (measured: 128k tokens down to 55k on that question).

`file: 'File.cs:203'` is the stack-frame form. `get_symbol_at_position` answers "which symbol is at
this position", and on a statement line that is a local variable; a stack frame asks which member
the line is in and what it calls. `symbols` holds the enclosing type and member, `line.references`
the members and types the line names (locals and parameters left out).

`text` exists because a configuration key or a log message is not a symbol: with no tool taking a
string, `grep` was the only answer. It scans every C# document of the loaded solution — string
literals, comments and documentation comments — for the text as a whole word, so `App:Guard` does
not match `App:GuardEndpoint`. A key assembled by concatenation matches neither this nor `grep`.

### GetSymbolInfo

Declaration metadata, signature, and (optionally) the source of a single symbol. **Read-only.**

#### Request

```typescript
{
  project?: string;        // Optional — name, directory, .csproj, .sln, or .slnx; auto-discovered from cwd if omitted
  symbol: string;          // Simple or fully-qualified name. A bare name shared by one type and by members named after it resolves to the type
  includeSource?: boolean; // Include the declaration's source text (default: true); withheld for a type over 80 lines
}
```

#### Response

```typescript
{
  resolvedPath: string;        // Absolute .sln/.csproj that was actually loaded
  name: string;
  fullName: string;
  kind: string;
  modifiers?: string[];        // e.g. ["static","async"]; omitted when empty
  signature: string;           // Already carries the accessibility keyword
  baseTypes?: string[];        // Base-class chain (types only); omitted when empty
  interfaces?: string[];       // Directly-implemented interfaces (types only); omitted when empty
  documentation?: string;      // XML <summary> text, whitespace-collapsed; omitted when absent
  definitionFile?: string;     // Relative to resolvedPath's directory, forward slashes; omitted when unknown
  definitionLine?: number;     // 1-based; omitted when unknown
  members?: string[];          // Types only: the signature of every declared member, in source order (constructors included)
  source?: string;             // Present only when includeSource is true — and, for a type, only up to 80 lines; beyond, `notes` says so and `members` stands in
  notes?: string[];      // Only when a loaded project was never restored (see Compile Verification)
}
```

The `accessibility` field is not returned separately — it is already part of `signature`. Every
optional field above is omitted from the JSON when empty/absent, so a minimal symbol collapses to
just `resolvedPath`, `name`, `fullName`, `kind`, and `signature`.

A type answers with its `members` because that is what a type is asked for — what its constructor
takes, what it exposes. Without them the tool either returned the whole class (`includeSource`
defaults to `true`: 840 lines for a service) or named no member at all. To read one body, pass
`Type.Member` as `symbol`.

### FindReferences

Every use site of a symbol across the solution. **Read-only.**

#### Request

```typescript
{
  project?: string; // Optional — name, directory, .csproj, .sln, or .slnx; auto-discovered from cwd if omitted
  symbol: string;
  includeDefinition?: boolean; // Also include the declaration (default: false)
  max?: number;                // Maximum references (default: 100)
  path?: string;               // Only references in files under this prefix, relative to resolvedPath's directory (e.g. 'src/App/' to leave tests out)
  members?: boolean;           // For a type: search every member it declares instead of the type itself (default: false)
}
```

#### Response

```typescript
{
  resolvedPath: string;      // Absolute .sln/.csproj that was actually loaded
  symbol: string;
  fullName: string;
  totalReferences: number;   // Count before `max`; a use site in a multi-targeted project counts once, not once per target framework. Counted after `path`
  truncated: boolean;        // Always present: `false` states the list is whole, `true` that `max` cut it
  references: Array<{
    file: string;    // Relative to resolvedPath's directory, forward slashes
    line: number;    // 1-based
    member?: string; // Enclosing `Type.Member` (`.ctor` for a constructor) — the caller, for an invocation. Omitted outside a member (base list, type-level attribute)
    target?: string; // With `members`: the member of the queried type this row refers to
    snippet: string; // Trimmed source line
  }>;
  textMentions?: string[];    // String literals and comments (documentation comments included) naming the symbol, as `file:line: text` (first 10). Empty = none; omitted with `members`
  implementations?: string[]; // Interface/virtual/abstract/override member only: the declarations implementing or overriding it, as `Type.Member file:line`. Empty = none
  targets?: Array<{           // With `members` only: one entry per member, used or not
    name: string;
    signature: string;        // Carries the accessibility
    references: number;       // Rows referring to it (after `path`, before `max`)
    fromOtherTypes: number;   // Of those, the ones whose enclosing member belongs to another type
  }>;
  notes?: string[];      // Only when a loaded project was never restored (see Compile Verification)
}
```

`textMentions` and `implementations` are the two things a reference search does not bind and an
agent otherwise greps for: asked after the fact why it ran `grep` on a complete result, a session
named string/comment mentions first and, once those were reported, implementing declarations. Only
with both does the grep stop (8 of 8 sessions, against 4 of 9 with `implementations` alone).
`implementations` exists because an implementing declaration is not a use site: without it, "what
changes if I rename this interface method" needed a second search for the classes implementing the
interface. `members: true` turns N calls into one — "who calls each method of this interface"
(each row names its `target`) and "which members are unused" (`targets[]` with `references: 0`).

### FindImplementations

Implementations of an interface/member, overrides of a virtual/abstract member, or derived types
of a class. **Read-only.**

#### Request

```typescript
{
  project?: string; // Optional — name, directory, .csproj, .sln, or .slnx; auto-discovered from cwd if omitted
  symbol: string;  // Interface, class, or member
  max?: number;    // Maximum results (default: 100)
}
```

#### Response

```typescript
{
  resolvedPath: string;             // Absolute .sln/.csproj that was actually loaded
  symbol: string;
  fullName: string;
  kind: string;
  totalFound: number;
  truncated: boolean;               // Always present: `false` states the list is whole, `true` that `max` cut it
  implementations: SymbolSummary[]; // Same shape as SearchSymbols' solution-wide `symbols`
  notes?: string[];      // Only when a loaded project was never restored (see Compile Verification)
}
```

### GetCallGraph

A depth-bounded caller and/or callee graph for a method, with cycle detection. **Read-only.**

#### Request

```typescript
{
  project?: string; // Optional — name, directory, .csproj, .sln, or .slnx; auto-discovered from cwd if omitted
  method: string;
  direction?: string; // "callers" (default) | "callees" | "both"
  depth?: number;     // Traversal depth, clamped to 1-3 (default: 1)
  max?: number;       // Maximum nodes expanded per direction (default: 50)
}
```

#### Response

```typescript
{
  resolvedPath: string;      // Absolute .sln/.csproj that was actually loaded
  method: string;
  fullName: string;
  direction: string;
  depth: number;
  callers?: CallGraphNode[]; // Present for "callers"/"both"
  callees?: CallGraphNode[]; // Present for "callees"/"both". Every invocation and `new T(...)` in the body,
                             // lambdas and local functions included; property accesses, method-group
                             // references and target-typed `new()` are not listed
  truncated: boolean;        // Always present: `false` states the lists are whole, `true` that `max` cut the walk
  notes?: string[];      // Only when a loaded project was never restored (see Compile Verification)
}

// CallGraphNode
{
  fullName: string;            // Parameter-qualified, with parameter TYPES as simple names
                               // (e.g. "RoselineMCP.Services.Foo.Bar(string, CancellationToken)"),
                               // so overloads stay distinct. Call get_symbol_info for the full signature.
  file?: string;               // Relative to resolvedPath's directory, forward slashes. Absent = framework/library code
  line?: number;
  truncated?: boolean;         // Present (and `true`) only on a cycle — the node was already on this path. A node at
                               // the depth limit is not truncated: it simply has no `children`
  children?: CallGraphNode[];  // Next level, when expanded
}
```

Each node deliberately omits the full `signature` (return type, parameter names, accessibility) to
keep the tree compact — the parameter-qualified `fullName` is enough to identify a method and
disambiguate overloads; fetch the full signature with `GetSymbolInfo` when needed.

### GetTypeHierarchy

A type's base-class chain, implemented interfaces, and/or derived types. **Read-only.**

#### Request

```typescript
{
  project?: string; // Optional — name, directory, .csproj, .sln, or .slnx; auto-discovered from cwd if omitted
  type: string;
  direction?: string; // "base" | "derived" | "both" (default)
  max?: number;       // Maximum derived types to return (default: 100)
}
```

#### Response

```typescript
{
  resolvedPath: string;             // Absolute .sln/.csproj that was actually loaded
  type: string;
  fullName: string;
  direction: string;
  baseTypes?: SymbolSummary[];      // Present for "base"/"both" — nearest base first, excluding object
  interfaces?: SymbolSummary[];     // Present for "base"/"both" — all implemented interfaces
  derivedTypes?: SymbolSummary[];   // Present for "derived"/"both" (capped at max)
  derivedTypesTruncated?: boolean;  // Present (and `true`) only when more derived types exist than were returned; omitted otherwise
  notes?: string[];      // Only when a loaded project was never restored (see Compile Verification)
}
```

### GetSymbolAtPosition

The symbol living at a `file:line(:column)` position — the bridge from a diagnostic, stack trace,
or grep hit to the symbol-name-based tools above. **Read-only.**

#### Request

```typescript
{
  project?: string; // Optional — name, directory, .csproj, .sln, or .slnx; auto-discovered from cwd if omitted
  file: string;     // File name or path suffix (same matching as SearchSymbols' `file`)
  line: number;     // 1-based
  column?: number;  // 1-based; omit to resolve the most relevant symbol on the line
}
```

Without a `column`, declarations on the line win over referenced symbols (so a method's declaration
line returns that method); with a `column`, whatever is bound at that exact position wins, falling
back to the enclosing declaration (a position on the modifiers or return type still means that
declaration). An out-of-range `line`/`column` is a `ValidationError`; an unknown file, or a position
with no symbol (e.g. a blank or comment line), is a `NotFoundError`.

#### Response

```typescript
{
  resolvedPath: string;       // Absolute .sln/.csproj that was actually loaded
  name: string;
  fullName: string;
  kind: string;               // e.g. "method", "class", "local"
  signature: string;          // Already carries the accessibility keyword
  containingType?: string;    // Simple (unqualified) container name; omitted for top-level symbols
  isDeclaration: boolean;     // True when the position sits on the symbol's own declaration
  documentation?: string;     // XML <summary> text, whitespace-collapsed; omitted when absent
  definitionFile?: string;    // Relative to resolvedPath's directory, forward slashes; omitted when metadata-only
  definitionLine?: number;    // 1-based; omitted when metadata-only
  notes?: string[];      // Only when a loaded project was never restored (see Compile Verification)
}
```

### EditMember

Replace, add, or delete a single type member; returns a unified diff. **Defaults to preview mode**
(`previewOnly: true`) — no files are written unless you pass `previewOnly: false`
(`readOnlyHint: false`, `destructiveHint: true` as a worst-case annotation), and such a call is
subject to the [Write Confirmation](#write-confirmation) gate.

#### Request

```typescript
{
  project?: string;    // Optional — name, directory, .csproj, .sln, or .slnx; auto-discovered from cwd if omitted
  symbol: string;      // The member (replace/delete), or the container type (add)
  operation: string;   // "replace" | "add" | "delete"
  newSource?: string;  // C# member declaration(s) — required for "replace" and "add"; several allowed (see below)
  previewOnly?: boolean; // If true (default), only return a diff; pass false to write
  allowIntroducedErrors?: boolean; // If false (default), an edit that introduces compiler errors is refused
  max?: number;          // Max diagnostics per verification list (default 20); the rest are counted in `omitted`
}
```

A constructor is named `Type.Type` (or `Type..ctor` / `Type.#ctor`), like a method — with a
parameter list such as `Type.Type(int)` when the type declares several, which are otherwise refused
as ambiguous and listed. The spelling resolves to a constructor for every tool that takes a
`symbol`, and never falls back to the type: a type with no constructor declared in source answers
`NotFoundError`. A `replace` whose target resolves to a type while `newSource` is a single member
is refused with `ValidationError` **even with `allowIntroducedErrors: true`** — it would delete
the whole type (#305).

#### Response

```typescript
{
  project: string;
  resolvedPath: string;    // Absolute .sln/.csproj that was actually loaded
  operation: string;
  target: string;          // Fully-qualified name of the member/type edited
  changedFiles: string[];  // Path(s) modified (or that would be), relative to resolvedPath's directory, forward slashes
  patch: string;           // Unified diff
  previewOnly: boolean;
  applied: boolean;        // True only when previewOnly was false, there were changes, and verification did not refuse
  verification?: object;   // The compiler's verdict — see Compile Verification
  notes: string[];
}
```

The text `replace` and `add` insert takes the line ending the file already uses (its first line
break), whatever `newSource`, `Environment.NewLine` or an `.editorconfig` `end_of_line` says, so an
edit never leaves the file with mixed line endings (#308).

`newSource` may hold several members (#309). For `replace` the first one takes the target's place
and the rest are inserted right after it, so a method and the helper extracted from it land in one
compile-verified edit; `add` appends them all. Code that does not parse as members is still
refused with `ValidationError` (`'newSource' has a syntax error: …`).

`add` writes `newSource` with its leading comments and doc comments, and keeps the indentation of
its continuation lines (a multi-line parameter list) relative to its first line (#306, #307).

### RenameSymbol

Rename a symbol and update every reference across the solution using Roslyn's rename engine;
returns a unified diff. **Defaults to preview mode** (`previewOnly: true`)
(`readOnlyHint: false`, `destructiveHint: true` as a worst-case annotation). A `previewOnly: false`
call is subject to the [Write Confirmation](#write-confirmation) gate.

#### Request

```typescript
{
  project?: string;      // Optional — name, directory, .csproj, .sln, or .slnx; auto-discovered from cwd if omitted
  symbol: string;
  newName: string;       // Must be a valid C# identifier
  previewOnly?: boolean; // If true (default), only return a diff; pass false to write
  allowIntroducedErrors?: boolean; // If false (default), a rename that introduces compiler errors is refused
  max?: number;          // Max diagnostics per verification list (default 20); the rest are counted in `omitted`
}
```

#### Response

```typescript
{
  project: string;
  resolvedPath: string;    // Absolute .sln/.csproj that was actually loaded
  symbol: string;          // Fully-qualified name that was renamed
  newName: string;
  changedFiles: string[];  // Relative to resolvedPath's directory, forward slashes
  patch: string;           // Unified diff across all changed files
  oldNameMentions: string[]; // C# lines still containing the old name after the rename, as `file:line: text` (first 20): comments, strings, longer identifiers. Empty = none left
  previewOnly: boolean;
  applied: boolean;        // True only when previewOnly was false, there were changes, and verification did not refuse
  verification?: object;   // The compiler's verdict — see Compile Verification
  notes: string[];
}
```

`oldNameMentions` is what a semantic rename leaves behind. It carries the line's text because a
bare `file:line` still sent the caller to the file to see what the line was.

## Tool Annotations

Every tool declares the standard MCP annotation hints (`readOnlyHint`, `destructiveHint`,
`idempotentHint`) via `[McpServerTool(ReadOnly = ..., Destructive = ..., Idempotent = ...)]`:

| Tool | readOnlyHint | destructiveHint | idempotentHint |
|------|:---:|:---:|:---:|
| `AnalyzeSolution` | `true` | `false` | `true` |
| `ListDiagnostics` | `true` | `false` | `true` |
| `ApplyFixes` | `false` | `true`\* | `false` |
| `CheckCompilation` | `true` | `false` | `true` |
| `SuggestFixExamples` | `true` | `false` | `true` |
| `CreatePatch` | `true` | `false` | `true` |
| `SearchSymbols` | `true` | `false` | `true` |
| `GetSymbolInfo` | `true` | `false` | `true` |
| `FindReferences` | `true` | `false` | `true` |
| `FindImplementations` | `true` | `false` | `true` |
| `GetCallGraph` | `true` | `false` | `true` |
| `GetTypeHierarchy` | `true` | `false` | `true` |
| `GetSymbolAtPosition` | `true` | `false` | `true` |
| `EditMember` | `false` | `true`\* | `false` |
| `RenameSymbol` | `false` | `true`\* | `false` |

\* The `destructiveHint` on `ApplyFixes`, `EditMember`, and `RenameSymbol` is a static, worst-case annotation: it is `true` because the
tool *can* write files when `previewOnly: false` is passed, even though the default call
(`previewOnly` unset, i.e. `true`) writes nothing. The MCP SDK's annotation model has no way to
express "destructive only for a specific parameter value" — see the doc comment on
`ApplyFixesTool.ApplyFixes` in source for the full rationale.

These hints are per-tool metadata, not a guarantee about any individual call's outcome. See the
README's [Tool Compatibility Policy](../README.md#tool-compatibility-policy) for the stability
guarantees around tool names, parameters, and response shapes that sit underneath them.

### Always-loaded entry points

Claude Code defers MCP tools behind a `ToolSearch` round trip by default. `search_symbols`,
`get_symbol_info`, `find_references` and `get_call_graph` opt out of it by carrying
`_meta: { "anthropic/alwaysLoad": true }` in `tools/list`, so they are callable from the first turn
with no client configuration. Measured on this repository (Sonnet, MCP merely available, same
read-only task): a navigation tool was the first call in 4 sessions of 8 when deferred, 15 of 15
when loaded. Only those four are marked, because an always-loaded schema is paid in every session.
Other clients ignore the key; set `"alwaysLoad": false` on the server entry to defer them again.

## Compile Guard

The compile guard is **not an MCP tool** — it is a second entry point onto the same verification
engine `check_compilation` uses, reached by the agent harness rather than by the model. Nothing in
`tools/list` changes when it is enabled.

Enable with `RoselineMCP:Guard=true` (default `false`). See
[SECURITY.md](../SECURITY.md#known-risk-the-compile-guard-endpoint) first.

### The `guard` verb

```
roseline-mcp guard                # reads a PostToolUse hook envelope on stdin
roseline-mcp guard --print-hook   # prints the settings.json block, exit 0
```

**Input** — the subset of the harness's `PostToolUse` envelope that is read; every other field is
ignored, and an absent one takes the silent path rather than raising:

```json
{
  "hook_event_name": "PostToolUse",
  "tool_name": "Edit",
  "cwd": "/the/agent/working/directory",
  "tool_input": { "file_path": "/abs/path/Widget.cs" }
}
```

> `cwd` is read for diagnostics only. Resolution anchors on `tool_input.file_path`, because the
> agent's working directory is not the server's — the divergence `resolvedPath` exists to expose.

**Exit-code contract.** `stdout` is never written: the harness parses it as the hook's JSON result.

| Exit | Meaning | stderr |
|---|---|---|
| `0` | say nothing | empty |
| `2` | the edit introduced compiler errors | the rendered report |

Every one of these takes exit `0`: a `hook_event_name` other than `PostToolUse`; a missing, relative
or non-`.cs` `file_path`; malformed input; no server listening; a server that does not answer within
`GuardTimeout`; a malformed reply; a verdict with nothing introduced — including on an already-red
branch, whose pre-existing errors are never attributed to the caller.

### The endpoint wire protocol

One newline-delimited JSON request, one newline-delimited JSON response, per connection, over a Unix
domain socket at `GuardEndpoint` (default `${TMPDIR}/rg-<user>.sock`, mode `0600`).

**Request**

```json
{ "filePath": "/abs/path/Widget.cs" }
```

**Response**

```json
{
  "silent": false,
  "report": "RoselineMCP compile guard — this edit introduced 2 compiler errors:\n  …",
  "resolvedPath": "/abs/path/App.sln"
}
```

| Field | Type | Notes |
|---|---|---|
| `silent` | `bool` | `true` means say nothing; `report` is then absent |
| `report` | `string?` | the rendered introduced-errors text, capped at 8,000 characters |
| `resolvedPath` | `string?` | the `.sln`/`.csproj` the verdict is about, when one was resolved |

The server answers `{"silent": true}` to anything it cannot confidently act on — malformed JSON, a
blank or relative `filePath`, a file under no project — rather than returning an error envelope. The
guard's contract is that anything other than a real verdict means silence.

### The `steer` verb

```
roseline-mcp steer                # reads a PreToolUse hook envelope on stdin
roseline-mcp steer --print-hook   # prints the settings.json block, exit 0
```

A second hook client, independent of the guard endpoint: it never talks to the server and needs no
switch. It denies a **raw-text dig into C#** before it runs and names the RoselineMCP call that
answers the question instead.

| Tool call | Decision |
|---|---|
| `Read` of a `.cs` file; `Grep` with a `.cs` path, glob or `type: cs`; `Bash` running `grep`/`rg`/`ag`/`ack`/`awk`/`sed`/`cat`/`head`/`tail`/`less`/`more` on C# | **denied, every time** |
| The same `Bash` command carrying `ROSELINE_RAW=1` | allowed — the stated escape hatch, for what RoselineMCP cannot answer |
| `Edit`/`MultiEdit` of a `.cs` file | **denied once per session**, then allowed (`edit_member` rewrites members, not `using` directives) |
| `Write`, non-C# files, `git`, `dotnet`, everything else | allowed, silently |
| An unreadable or non-`PreToolUse` envelope | allowed, silently |

The deny is written to stdout as `hookSpecificOutput.permissionDecision: "deny"` with the reason;
the exit code is always `0`. Why it exists: the server instructions make an agent call RoselineMCP
in every session of the benchmark, but about one session in ten still issues a `grep` alongside, as
a habit or a hedge. Only a hook can make that a guarantee — see
[AGENT-BENCHMARK.md](AGENT-BENCHMARK.md). ⚠️ It removes the agent's safety net by design: with
`grep` denied, an incomplete RoselineMCP answer is no longer cross-checked (this is how a gap in
`text` search — documentation comments — surfaced as three wrong answers before it was fixed).

## Service Interfaces

### IFixExampleService

```csharp
public interface IFixExampleService
{
    Task<FixExamplesResponse> SuggestAsync(
        string? project, string id, string? file, int? line,
        int maxExamples, int maxCandidates, CancellationToken cancellationToken = default);
}
```

Backs `suggest_fix_examples`. Read-only; returns `FixExamplesResponse` (`ResolvedPath`, `Rule`, `HasFixer`,
`Alert`, `Examples`, `CandidatesScanned`, `Truncated`, `Notes`) built from `RuleInfo`, `AlertSite` and `FixExample`.

### ISolutionAnalyzerService

```csharp
public interface ISolutionAnalyzerService
{
    Task<AnalyzeSolutionResponse> AnalyzeSolutionAsync(
        string pathOrGit,
        string? branch = null,
        string? includePattern = null,
        string? excludePattern = null,
        string? severity = null,
        int maxDiagnostics = 100);

    Task<ListDiagnosticsResponse> ListDiagnosticsAsync(
        string? project,           // null → auto-discovered via IProjectLoader
        List<string>? ids = null,
        List<string>? files = null,
        int max = 100);
}
```

### ICodeFixService

```csharp
public interface ICodeFixService
{
    Task<ApplyFixesResponse> ApplyFixesAsync(
        string? project,            // null → auto-discovered via IProjectLoader
        List<string> ids,
        bool previewOnly = false,  // NOTE: this C# default is `false`; the MCP `ApplyFixes`
                                    // tool always passes an explicit value and defaults to
                                    // `true` at that boundary — see the ApplyFixes tool section above.
        bool allowIntroducedErrors = false,
        int max = 20,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default);
}
```

### IPatchService

```csharp
public interface IPatchService
{
    CreatePatchResponse CreatePatch(
        string before,
        string after,
        string? fileName = null);

    CreatePatchResponse CreatePatchWithOptions(
        string before,
        string after,
        string? fileName = null,
        int contextLines = 3,
        bool ignoreWhitespace = false,
        bool ignoreCase = false);
}
```

### IDiagnosticFilterService

```csharp
public interface IDiagnosticFilterService
{
    // Both patterns are plain case-sensitive substring (Contains) matches, not regex/glob.
    bool ShouldAnalyzeProject(string projectName, string? includePattern, string? excludePattern);
    bool ShouldIncludeDiagnostic(Diagnostic diagnostic, string? severityFilter);
    bool FilterByIds(Diagnostic diagnostic, List<string>? ids);
    // Substring (case-insensitive) match against the diagnostic's file path, not a glob.
    bool FilterByFiles(Diagnostic diagnostic, List<string>? files);
    int GetSeverityPriority(string severity);
    // Single source of truth: backed by ICodeFixProviderFactory.GetFixableDiagnosticIds(),
    // i.e. whatever Roslyn/Roslynator code fix providers were actually discovered at runtime.
    bool IsFixableDiagnostic(string id);
    // Same, plus the providers carried by the project's own AnalyzerReferences (null = process-wide only).
    bool IsFixableDiagnostic(string id, Project? project);
}
```

### ICodeFixProviderFactory

```csharp
public interface ICodeFixProviderFactory
{
    // Process-wide map: Roslyn built-ins, then the bundled Roslynator catalog (first-wins per ID).
    CodeFixProvider? GetProviderForDiagnostic(string diagnosticId);
    IEnumerable<string> GetFixableDiagnosticIds();
    // Process-wide map first, then the providers carried by the project's own AnalyzerReferences —
    // reflected once per reference object through the reference's own IAnalyzerAssemblyLoader,
    // so no assembly is loaded that the diagnostics pass does not already load. null = map only.
    CodeFixProvider? GetProviderForDiagnostic(string diagnosticId, Project? project);
    IEnumerable<string> GetFixableDiagnosticIds(Project? project);
    void LoadProviders();
}
```

### ICodeNavigationService

Read-only structural/semantic navigation (backs the seven navigation tools).

```csharp
public interface ICodeNavigationService
{
    Task<SymbolSearchResponse> SearchSymbolsAsync(
        string? project, string? query, string? file, string[]? kinds, int max,
        CancellationToken cancellationToken = default, bool implementations = false, string? derivedFrom = null, string? text = null);

    Task<SymbolInfoResponse> GetSymbolInfoAsync(
        string? project, string symbol, bool includeSource,
        CancellationToken cancellationToken = default);

    Task<SymbolAtPositionResponse> GetSymbolAtPositionAsync(
        string? project, string file, int line, int? column,
        CancellationToken cancellationToken = default);

    Task<ReferencesResponse> FindReferencesAsync(
        string? project, string symbol, bool includeDefinition, int max,
        CancellationToken cancellationToken = default, string? path = null, bool members = false);

    Task<ImplementationsResponse> FindImplementationsAsync(
        string? project, string symbol, int max,
        CancellationToken cancellationToken = default);

    Task<CallGraphResponse> GetCallGraphAsync(
        string? project, string method, string direction, int depth, int max,
        CancellationToken cancellationToken = default);

    Task<TypeHierarchyResponse> GetTypeHierarchyAsync(
        string? project, string type, string direction,
        CancellationToken cancellationToken = default);
}
```

### ICodeEditService

Surgical, symbol-aware edits (backs `EditMember` and `RenameSymbol`). Preview by default — writes
only when `previewOnly` is `false`.

```csharp
public interface ICodeEditService
{
    Task<EditMemberResponse> EditMemberAsync(
        string? project, string symbol, string operation, string? newSource, bool previewOnly,
        bool allowIntroducedErrors = false, int max = 20,
        CancellationToken cancellationToken = default);

    Task<RenameSymbolResponse> RenameSymbolAsync(
        string? project, string symbol, string newName, bool previewOnly,
        bool allowIntroducedErrors = false, int max = 20,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default);
}
```

### IVerificationService

Compiles a candidate `Solution` in memory and reports what the change did to the compiler's verdict
— the machinery behind the write tools' refusal gate and behind `CheckCompilation`. Compiler
diagnostics only, by design.

```csharp
public interface IVerificationService
{
    Task<VerificationVerdict> VerifyAsync(
        Solution? baseline,       // null → absolute verdict (check_compilation)
        Solution candidate,
        string? baseDirectory,    // required: LoadedProject.BaseDirectory of the same response
        int max = 20,
        CancellationToken cancellationToken = default);
}
```

`touched` is deliberately **not** a parameter: the changed-project set is derived internally from
`candidate.GetChanges(baseline)`, because a caller that under-reported it would silently narrow the
scope and let the gate pass broken code.

`baseDirectory` is deliberately **required** (no default), for the same reason read the other way:
it is the anchor every reported `errors[].file` hangs off, and a default would silently reinstate a
re-derived one. Without a default, a call site that forgets it does not compile. `null` is legal and
means "no path to anchor on" (an in-memory workspace), leaving the paths absolute.

The production registration passes `DiagnosticComputationService.CompilerOnly`, never the
analyzer-aware implementation. Per-project results are cached, keyed by the project's **file path**
(stable across reloads, unlike the `ProjectId` GUIDs a reload mints afresh) plus **both** its
dependent semantic version and its dependent version — the semantic version alone is blind to
method-body edits, which is exactly how a write introduces a compiler error. Entries hold projected
`DiagnosticDetail` values only, never `Diagnostic`/`Compilation`/`Location`, which would root a
`SyntaxTree` into a workspace whose memory is never returned to the OS.

### IProjectLoader

Loads a project (and its solution, when found) into a workspace for navigation/edits. Accepts
a project name, directory, `.csproj` path, `.sln`, or `.slnx` path; when `project` is `null`/whitespace the
solution/project is auto-discovered from the working directory, nearest level first (the working
directory itself, then each parent up to 3 in order, then immediate subdirectories — throwing
`ArgumentException` only when nothing is found or a single level itself has multiple candidates).
In production the interface resolves to `CachingProjectLoader`, a
decorator that reuses the loaded workspace across calls and reloads it whenever the solution's files
change on disk (disable via `RoselineMCP:WorkspaceCache = false`); returned handles should always be
disposed — disposal releases owned workspaces and is a no-op for cached, shared ones.

```csharp
public interface IProjectLoader
{
    Task<LoadedProject> LoadAsync(string? project, CancellationToken cancellationToken = default);
}
```

## Models

### DiagnosticDetail

```csharp
public class DiagnosticDetail
{
    public string Project { get; set; }
    public string File { get; set; }
    public int Line { get; set; }
    public int Column { get; set; }
    public string Id { get; set; }
    public string Severity { get; set; }
    public string Message { get; set; }
}
```

### DiagnosticSummary

```csharp
public class DiagnosticSummary
{
    public int Error { get; set; }
    public int Warning { get; set; }
    public int Info { get; set; }
    public int Hidden { get; set; }
}
```

### DiagnosticStats

```csharp
public class DiagnosticStats
{
    public Dictionary<string, int> ById { get; set; }
    public Dictionary<string, int> BySeverity { get; set; }
}
```

### ApplyFixesResponse

```csharp
public class ApplyFixesResponse
{
    public string Project { get; set; }
    public List<string> FixersApplied { get; set; }  // JSON: "fixersApplied"
    public List<string> ChangedFiles { get; set; }    // JSON: "changedFiles"
    public string Patch { get; set; }
    public List<string> Notes { get; set; }
    public int FixedCount { get; set; }               // JSON: "fixedCount"
    public bool PreviewOnly { get; set; }              // JSON: "previewOnly"
    public bool Applied { get; set; }                  // JSON: "applied"
    public VerificationVerdict? Verification { get; set; }  // JSON: "verification"
    public AnalyzerLoadReport? AnalyzerLoad { get; set; }   // JSON: "analyzerLoad", omitted when null
}
```

### AnalyzerLoadReport

The `analyzerLoad` block of `ListDiagnostics`, `AnalyzeSolution` and `ApplyFixes`: what the
analyzer pass could and could not load. **Omitted from the wire when every consulted reference
contributed** — an absent block means "nothing to report", a present one always names something,
or reports `analyzersRan: false` when the analyzer pass did not run (`RoselineMCP:RunAnalyzers =
false`), so "off" stays distinguishable from "all fine" — and from a project that simply carries no
analyzer references, which is `analyzersRan: true, referencesConsulted: 0` and, being clean, is
omitted. The presence rule is: `notes[]` non-empty, **or** `referencesWithoutAnalyzers > 0`, **or**
`analyzersRan: false`. On `AnalyzeSolution` it is merged across the analyzed projects: the reference counters are
summed (they count reference *consultations*), `analyzersLoaded` is the **largest** per-project
count (each project runs the whole bundled catalog, so a sum would inflate it by the project
count), `analyzersRan` is true if any project's pass ran, and each reference is named once.

```csharp
public class AnalyzerLoadReport
{
    public bool AnalyzersRan { get; set; }            // JSON: "analyzersRan" — false when the analyzer pass did not run
    public int ReferencesConsulted { get; set; }      // JSON: "referencesConsulted" — 0 when off, or when the project carries none;
                                                      // a reference the loader removed (reason "unresolved") still counts, even when off
    public int ReferencesContributing { get; set; }   // JSON: "referencesContributing" — yielded ≥ 1 analyzer (partial loads count)
    public int ReferencesWithoutAnalyzers { get; set; } // JSON: "referencesWithoutAnalyzers" — loaded, declare no C# analyzer (counted, not named);
                                                      // referencesConsulted == referencesContributing + referencesWithoutAnalyzers + (references that failed entirely)
    public int AnalyzersLoaded { get; set; }          // JSON: "analyzersLoaded" — distinct analyzers that ran (bundled + project); max across projects
    public List<AnalyzerLoadNote> Notes { get; set; } // JSON: "notes" — one per reference that failed to load, in whole or part (analyzer side first, then fixer side)
}

public class AnalyzerLoadNote
{
    public string Reference { get; set; }   // JSON: "reference" — the reference's display name
    public string Reason { get; set; }      // JSON: "reason" — "load-failure" | "unresolved" | "exception" | "fixer-load-failure"
    public string? ErrorCode { get; set; }  // JSON: "errorCode" — Roslyn's FailureErrorCode for a load-failure
                                            // (ReferencesNewerCompiler, UnableToLoadAnalyzer, UnableToCreateAnalyzer, …); omitted otherwise
    public string? Message { get; set; }    // JSON: "message" — Roslyn's or the exception's message; omitted when there is none
}
```

| `reason` | What happened | `errorCode` / `message` |
|---|---|---|
| `load-failure` | Roslyn raised `AnalyzerLoadFailed` — the assembly or one of its analyzer types could not be loaded. The universal case is an analyzer built against a **newer** `Microsoft.CodeAnalysis` than the server's (`ReferencesNewerCompiler`; the message names both versions). A reference that lost only *some* of its analyzer types keeps the rest running, counts as contributing, and is still named — its message starts with `partial —` and says how many loaded. | present |
| ~~`no C# analyzers`~~ | no longer emitted as a note. A reference that loaded and declares no C# analyzer — a source-generator-only assembly, a code-fix-only assembly, an analyzer's support library — is **counted** in `referencesWithoutAnalyzers`, not named (33 of 44 references on this repository; the names stay in the server's Debug log). | n/a |
| `unresolved` | the reference's analyzer assembly is **not on disk**, so Roslyn resolved it to a sentinel that carries no analyzers and no generators. Distinct from a reference counted in `referencesWithoutAnalyzers`, which loaded and declared none. Routine in a git worktree whose `obj/` was populated elsewhere, or after a partial restore. | `message` only (the absent path) |
| `fixer-load-failure` | the reference's `CodeFixProvider` types could not be loaded or instantiated (fixers bound to a newer `Microsoft.CodeAnalysis.Workspaces` while the same package's analyzers load fine, a `ReflectionTypeLoadException`, a throwing constructor). Its fixable IDs drop out of `suggestedFixableIds` and `ApplyFixes` answers `No code fix provider found` — this note says that is "the fixer could not load", not "no fixer exists". Reported on `ListDiagnostics` and `ApplyFixes` only (`AnalyzeSolution` does not consult fixers). | `errorCode` = the exception type name; `message` = the count and the first loader message |
| `exception` | `GetAnalyzers` itself threw — or, for the one entry whose `reference` is `(analyzer pass)`, the analyzer pass as a whole failed after every reference loaded and the response fell back to compiler diagnostics: every analyzer diagnostic is missing, whatever the counters say. | `message` only |

A failure is remembered per reference object: Roslyn raises the event only on its first attempt
and caches the empty answer, and the workspace cache hands the same references to every later
call — so the second `ListDiagnostics` against a cached project still names the failure.

An `unresolved` reference is **removed from the loaded `Solution`** before `SymbolFinder` or
`Renamer` ever see it, because Roslyn's own project-state checksum cannot serialize it: it throws
`Unexpected value '…UnresolvedAnalyzerReference'`, which used to abort `find_references`,
`find_implementations`, `get_call_graph`, `get_type_hierarchy` and `rename_symbol` outright (#242).
The removal is semantics-free — such a reference carries no analyzers and no generators, so no
diagnostic and no generated type is lost — and it is not silent either: the paths travel on the
loaded handle and are reported here, as one `unresolved` note per reference, counted in
`referencesConsulted` but never in `referencesContributing`.

### VerificationVerdict

```csharp
public class VerificationVerdict
{
    public string? ResolvedPath { get; set; }          // check_compilation only
    public bool? Compiles { get; set; }                // absolute over the scope; null = nothing compiled
    public List<DiagnosticDetail>? Errors { get; set; }        // absolute mode
    public List<DiagnosticDetail>? Introduced { get; set; }    // the gate
    public List<DiagnosticDetail>? Resolved { get; set; }
    public int Preexisting { get; set; }
    public int Omitted { get; set; }
    public List<string>? Scope { get; set; }
    public bool ScopeComplete { get; set; }            // always serialized
    public List<string>? Notes { get; set; }
}
```

See [Compile Verification](#compile-verification) for the semantics, the scope rule and the
guarantee boundary.

### CreatePatchResponse

```csharp
public class CreatePatchResponse
{
    public string Patch { get; set; }
    public bool HasChanges { get; set; }
    public int LinesAdded { get; set; }
    public int LinesRemoved { get; set; }
    public string FileName { get; set; } = "file.txt";
    public string Summary { get; set; }
}
```

### SymbolSummary

The compact per-symbol shape shared by `SearchSymbols`, `FindImplementations`, and
`GetTypeHierarchy` (JSON property names in `camelCase`). Every nullable field below is omitted from
the JSON when null.

```csharp
public class SymbolSummary
{
    public string Name { get; set; }
    public string? FullName { get; set; }       // Omitted in the single-file outline
    public string Kind { get; set; }            // "class", "method", ...
    public string Signature { get; set; }       // Already carries the accessibility keyword
    public string? File { get; set; }           // Relative to resolvedPath's directory; omitted in the outline
    public int? Line { get; set; }              // 1-based
    public string? ContainingType { get; set; } // Emitted ONLY in the single-file outline, as the simple type name
}
```

**Solution-wide** results (`SearchSymbols` with a `query`, `FindImplementations`, and the
`GetTypeHierarchy` base/interface/derived lists) emit `name`, `fullName`, `kind`, `signature`,
`file`, and `line` — never `accessibility` (already inside `signature`) nor `containingType`
(already the prefix of `fullName`). The **single-file outline** (`SearchSymbols` with `file`,
`query` omitted) instead emits `name`, `kind`, `signature`, `line`, and `containingType` (the
simple, unqualified type name), dropping `file` and `fullName`.

### Navigation & edit response models

All navigation/edit responses use `camelCase` JSON property names. Their fields are documented in
the [MCP Tools](#mcp-tools) sections above. The seven navigation responses below (all but the two
edit ones) also carry `notes?: string[]`, present only when a loaded project was never restored (see
[Compile Verification](#compile-verification)). The C# types are:

- `SymbolSearchResponse` — `project`, `query`, `file`, `line?: LineInfo` (`number`, `text`, `references[]`), `textMentions?[]`, `totalFound`, `truncated` (always present), `symbols: SymbolSummary[]` (each type gains `implementations?` when asked)
- `SymbolInfoResponse` — `name`, `fullName`, `kind`, `signature`, and (omitted when empty/absent) `modifiers[]`, `baseTypes[]`, `interfaces[]`, `documentation`, `definitionFile`, `definitionLine`, `members[]` (types), `source` (no `accessibility` — it is inside `signature`)
- `SymbolAtPositionResponse` — `name`, `fullName`, `kind`, `signature`, `isDeclaration`, and (omitted when empty/absent) `containingType` (simple name), `documentation`, `definitionFile`, `definitionLine`
- `ReferencesResponse` — `symbol`, `fullName`, `totalReferences`, `truncated` (always present), `references: ReferenceLocation[]` (`file`, `line`, `member?`, `target?`, `snippet`), `textMentions?[]`, `implementations?[]`, `targets?: ReferenceTarget[]` (`name`, `signature`, `references`, `fromOtherTypes`)
- `ImplementationsResponse` — `symbol`, `fullName`, `kind`, `totalFound`, `truncated` (always present), `implementations: SymbolSummary[]`
- `CallGraphResponse` — `method`, `fullName`, `direction`, `depth`, `truncated` (always present), `callers?`, `callees?` of `CallGraphNode` (`fullName` with simple parameter-type names, `file`, `line`, `truncated?`, `children?`; no per-node `signature`)
- `TypeHierarchyResponse` — `type`, `fullName`, `direction`, `baseTypes?`, `interfaces?`, `derivedTypes?` (all `SymbolSummary[]`), `derivedTypesTruncated?` (omitted when not truncated)
- `EditMemberResponse` — `project`, `operation`, `target`, `changedFiles[]`, `patch`, `previewOnly`, `applied`, `notes[]`
- `RenameSymbolResponse` — `project`, `symbol`, `newName`, `changedFiles[]`, `patch`, `oldNameMentions[]`, `previewOnly`, `applied`, `notes[]`

## Error Handling

Tools never throw to the MCP protocol layer — every failure (validation, not-found, cancellation,
timeout, or unexpected exception) is caught and returned as a JSON object with a stable, closed
set of `type` values. Raw CLR exception type names (`ex.GetType().Name`) are **never** surfaced;
every failure is classified first.

### Error Response Format

A failure is reported as the envelope's `ok: false` branch, with everything nested under `error`:

```typescript
{
  ok: false;         // Always false on failure. Note: this is in-band — the MCP-protocol isError
                     // flag stays false, since the tool never throws to the protocol layer.
  error: {
    type: string;     // One of: "ValidationError" | "NotFoundError" | "AnalysisError" |
                       // "CancelledError" | "TimeoutError" | "InternalError"
    message: string;  // Human-readable message. For InternalError, this is always the fixed string
                       // "An unexpected internal error occurred. Check the server logs for details."
                       // — the real exception message/stack trace is logged server-side only, never returned.
    hint?: string;    // Suggests the concrete fix: on some ValidationErrors, and on a navigation failure in a never-restored project
                       // (e.g. the accepted enum values, or which tool to call first)
    correlationId: string;  // Per-invocation GUID, always present. Lets a user reporting a failure
                             // hand you one ID that ties back to the full server-side log entry for
                             // that call (see "Tracing Individual Tool Calls" in the README).
    resolvedPath?: string;  // The absolute .sln/.csproj that answered this call — the same value the
                             // success responses carry. Present whenever the failure happened AFTER a
                             // project was resolved — for ANY type, including InternalError (the
                             // message is scrubbed; the path is not secret), TimeoutError, and a
                             // ValidationError the server raised post-load. OMITTED — never "" —
                             // when nothing was ever resolved: a bad argument rejected before the
                             // work starts, or a failure in loading itself. What decides it is WHEN
                             // the failure happened, not which `type` it got.
                             // See "Which checkout answered?" below.
  };
}
```

#### Which checkout answered?

Two checkouts of one repository — a git worktree and its main checkout — are otherwise reported
identically: same project name, same relative file paths. When `project` is omitted,
RoselineMCP auto-discovers from **the server process's** working directory, which is not the
agent's; a worktree under `.claude/worktrees/<name>` sits below the discovery walk's reach, so the
main checkout answers instead.

`resolvedPath` names the file actually opened, not just "the checkout": it is the `.sln` when the
project's solution was loaded and lists it, and the `.csproj` when the project was opened directly
— including when a `.csproj` exists on disk but is not listed in its nearest ancestor `.sln`, in
which case the `.sln` never contributed the loaded project and reporting it would be wrong.

The navigation, `ApplyFixes`, edit and verification tools all anchor their relative file paths on
that same `resolvedPath`'s directory, so joining the two yields a real path. See **Relative file
paths** above for the one carve-out where that does not apply (`ListDiagnostics`/`AnalyzeSolution`
report absolute paths, so there is nothing to join).

On the success path that mismatch surfaces as a `resolvedPath` you did not expect. On the failure
path it surfaces as `NotFoundError: Symbol not found: 'X'` — and without this field there is nothing
in the response to tell that apart from "the symbol does not exist". Compare `error.resolvedPath`
against the checkout you meant, and pass an absolute path as `project` to target a specific one.

**For the write tools that is not the primary outcome, because disclosure comes too late.**
`ApplyFixes`, `EditMember` and `RenameSymbol` change a file; `resolvedPath` reaches you in the
response to the call that already changed it, and there is no earlier turn at which you could have
read it and stopped. Nor is `NotFoundError` the likely shape: two checkouts of one repository mostly
hold the *same* code, so the symbol exists in both, resolution succeeds, the edit applies, and the
response is an ordinary `ok: true` with real `changedFiles` — in the tree you did not mean. So those
three tools, called with `previewOnly: false` and a `project` that is not a **fully-qualified path**
— omitted, blank, `"."`, `"src/App"`, a bare project name, a relative `"App.sln"` — are **refused
before anything is written and before anyone is asked** — the target is resolved, cheaply and without
loading MSBuild, precisely so the refusal can name it — when the resolved checkout belongs to a repository with
linked worktrees — detected from the on-disk metadata: a `.git` *file* (a linked worktree, or a
submodule checkout) or a `.git` directory whose `worktrees/` has entries (a main checkout that has
them):

```jsonc
{
  "ok": false,
  "error": {
    "type": "ValidationError",
    "message": "Refusing to write: 'project' does not name a checkout. The resolved target '/…/RoselineMCP.sln' belongs to a repository with linked git worktrees, and an omitted, relative or bare-name 'project' resolves against the SERVER's working directory — not necessarily yours. Pass an absolute 'project' path naming the checkout you intend.",
    "correlationId": "…"
  }
}
```

Three things this refusal deliberately does **not** do. It does not consult
`RoselineMCP:ConfirmDestructiveWrites` — the incident it exists to prevent happened with that switch
off, which is the supported setting for unattended hosts. It does not touch **reads**, which keep
warning through `resolvedPath` alone: a wrong-checkout read is wrong information, not lost data, and
refusing them would break navigating a worktree's own code. And it never refuses an **absolute**
`project`, because that is the one spelling that actually names a checkout: a caller who passes one
has already said which tree they mean.

That exemption is exactly as wide as the protection it grants, and no wider (#245). A relative path
(`"."`, `"src/App"`), a bare project name and a relative `"App.sln"` all resolve against
`Directory.GetCurrentDirectory()` — the *server's* working directory, the one fact the caller does
not know — so they land in exactly the tree an omitted `project` would have, and are refused on the
same terms. The predicate is `Path.IsPathFullyQualified`, not `Path.IsPathRooted`: on Windows
`\src\App.csproj` (root-relative — resolved against the *current drive*) and `C:App.csproj`
(drive-relative — resolved against *drive C's current directory*) are both rooted and both still
cwd-dependent. The cost is a caller in a single checkout of a worktree-bearing repository who passes
bare names; one absolute path fixes it, and the message names that fix.

The refusal's failure envelope carries `error.resolvedPath`, naming the checkout it declined to
write to, so the tree can be read off the response rather than parsed out of the message.

One accepted cost: `git worktree prune`, not deleting the directory, is what clears a
`.git/worktrees/<name>` entry, so a repository that *once* had worktrees can be refused until it is
pruned. A false positive costs one absolute `project`; the false negative it replaces costs a file.

A `TimeoutError` carries the field for the same reason: being pointed at an unexpectedly large
checkout is a leading cause of one, so the answer to "why did that take 120 s?" is often the path
itself.

### Error Types

| `type` | Meaning | Example trigger |
|--------|---------|------------------|
| `ValidationError` | Caller-supplied input was missing, malformed, or otherwise invalid | Unrecognized `severity` string; `ApplyFixes` called with an empty `ids` array |
| `NotFoundError` | The requested solution, project, or file could not be located | `FileNotFoundException`, `DirectoryNotFoundException`; for `search_symbols{file}` and `get_symbol_at_position`, a file missing from the loaded solution. When the workspace raised load failures (`WorkspaceFailed`: a project or document MSBuild could not open) the message ends with a bounded summary — the count and the first three messages, each cut at 200 characters (#254); with none, the message is unchanged |
| `AnalysisError` | Failure while analyzing, building, or fetching the target | MSBuild workspace load failure (including a project whose own `global.json` pins an uninstalled .NET SDK: Roslyn's BuildHost takes its SDK from that `global.json`, not from the SDK RoselineMCP registered, and the error adds a `hint` naming the remedies), Git clone failure/timeout, permission denied — a read-only source file the write tools cannot open, or a directory the server cannot read |
| `CancelledError` | The caller's own cancellation token was triggered before completion | Client disconnects/cancels mid-call |
| `TimeoutError` | The call exceeded the configured wall-clock timeout | `RoselineMCP:DefaultTimeout` elapsed (120,000 ms by default; 0 disables it) |
| `InternalError` | Unexpected, unclassified failure | Any exception not mapped to the categories above |

### Error Examples

```json
{
  "ok": false,
  "error": {
    "type": "NotFoundError",
    "message": "Solution file not found: /path/to/missing.sln",
    "correlationId": "3fa1c2b4e6a94f1c8b2d1e0a5c7d9f21"
  }
}
```

No `resolvedPath` above: the solution was never loaded, so no checkout answered. Contrast a lookup
that failed *inside* a loaded solution — the field names the checkout that was searched:

```json
{
  "ok": false,
  "error": {
    "type": "NotFoundError",
    "message": "Symbol not found: 'UserService'. Use search_symbols to discover exact names in this solution.",
    "correlationId": "3fa1c2b4e6a94f1c8b2d1e0a5c7d9f21",
    "resolvedPath": "/Users/me/repo/MySolution.sln"
  }
}
```

```json
{
  "ok": false,
  "error": {
    "type": "ValidationError",
    "message": "No diagnostic IDs provided.",
    "hint": "Call ListDiagnostics first to discover fixable diagnostic IDs for this project, then pass one or more of them, e.g. ids: [\"RCS1213\"].",
    "correlationId": "3fa1c2b4e6a94f1c8b2d1e0a5c7d9f21"
  }
}
```

```json
{
  "ok": false,
  "error": {
    "type": "TimeoutError",
    "message": "Operation timed out after 120000ms",
    "correlationId": "3fa1c2b4e6a94f1c8b2d1e0a5c7d9f21"
  }
}
```

## Performance Characteristics

There is no built-in request rate limiting — callers are responsible for their own throttling if
needed. Each MCP tool call is bounded by a configurable wall-clock timeout instead (see
`RoselineMCP:DefaultTimeout` above and `docs/ARCHITECTURE.md`). Rough complexity per call:

- **AnalyzeSolution**: proportional to the number of projects times diagnostics per project;
  projects within a solution are analyzed concurrently, bounded by the processor count. Running
  analyzers (the default) adds a `CompilationWithAnalyzers` pass per project — noticeably slower
  than compiler-only on large solutions; set `RoselineMCP:RunAnalyzers = false` when only
  compiler diagnostics are needed
- **ListDiagnostics**: proportional to diagnostics in the target project (plus one analyzer pass
  unless `RoselineMCP:RunAnalyzers = false`)
- **ApplyFixes**: proportional to files touched times diagnostics fixed per file; when the fix
  provider supports FixAll at project scope (most built-in and Roslynator fixers do), all
  occurrences of a diagnostic ID are fixed in a single batch pass. Providers without FixAll
  support fall back to occurrence-by-occurrence fixing, re-analyzing the solution after every
  applied fix
- **CreatePatch**: proportional to the number of lines in the two inputs

### Recommendations

1. **Use filtering**: Apply `include`/`exclude` (substring match) to reduce `AnalyzeSolution` scope
2. **Limit results**: Use `maxDiagnostics`/`max` to cap response size
3. **Preview first**: Leave `ApplyFixes`' `previewOnly` at its default (`true`) to review changes
   before passing `false` to write them
4. **Batch operations**: Group related diagnostic IDs into a single `ApplyFixes` call

## Supported Diagnostic IDs

Diagnostics come from three sources, all surfaced through the same tools: the C# compiler, the
**bundled Roslynator analyzers** (shipped inside RoselineMCP as an `analyzers/` folder next to
`RoselineMCP.dll` and executed via `CompilationWithAnalyzers`), and **the target project's own
analyzer references** (whatever the analyzed repository has installed — StyleCop, custom rules,
…). Fixability is always determined at runtime: `suggestedFixableIds` reflects the code fix
providers actually discovered from the Roslyn built-ins, the bundled Roslynator fixer
assemblies, **and the target project's own analyzer references** — an ID whose fixer ships inside a
package the project references is fixable too (e.g. the SDK's `SYSLIB1045` regex-generator fixer,
or the `RS*` Roslyn-API fixers of `Microsoft.CodeAnalysis.Analyzers`), with the bundled provider
winning when both carry one. Setting `RoselineMCP:RunAnalyzers` to `false` limits everything to
compiler diagnostics. A reference that cannot be loaded (built against a newer Roslyn than the
server's) contributes nothing — and is **named** in the response's `analyzerLoad` block rather
than silently shrinking the diagnostic set.

### Roslyn (CS/BC)
- CS0168: Variable declared but never used
- CS0219: Variable assigned but never used
- CS0649: Field never assigned
- CS1591: Missing XML documentation
- And 1000+ more...

### Roslynator (RCS)
Bundled and executed by default — reported by `AnalyzeSolution`/`ListDiagnostics` and fixable via
`ApplyFixes` when Roslynator ships a fixer for the rule (most rules; 248 Roslynator IDs, and 652 across all families, have a registered fixer, pinned by
`FixerCoverageTests`). Examples:
- RCS1001: Add braces
- RCS0063: Remove unnecessary blank line
- RCS1104: Simplify conditional expression
- RCS1213: Remove unused member declaration
- And 500+ more... (rules disabled by default in Roslynator, e.g. most RCS0xxx formatting rules,
  stay disabled unless the analyzed project enables them via `.editorconfig`)

Diagnostics with no registered fixer (most of the compiler's `CS*` surface and the `CA*` family)
are what [`SuggestFixExamples`](#suggestfixexamples) serves.

### IDE (IDE)
- IDE0001: Simplify name
- IDE0059: Remove unnecessary value assignment
- IDE0060: Remove unused parameter
- And 100+ more...

## Versioning

The package follows Semantic Versioning. Per the
[Tool Compatibility Policy](../README.md#tool-compatibility-policy):
- **Major**: Breaking changes — renamed/removed tool names or parameters, changed
  required/optional status, or removed/renamed response fields
- **Minor**: New tools, or new optional parameters/response fields
- **Patch**: Bug fixes and non-behavioral improvements

See [`CHANGELOG.md`](../CHANGELOG.md) for the release history and current version, and its
"Breaking Changes" headings for anything that shipped as a major bump.