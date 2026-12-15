# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project Overview

**RoselineMCP** is a .NET 10/11 (multi-targeted; builds with the .NET 11 SDK) MCP (Model Context Protocol) server that provides comprehensive code analysis and automated fixing capabilities for C# solutions using Roslyn analyzers and code fix providers.

## Documentation Alignment (required)

**Whenever you change code, you MUST check that the documentation is still aligned — and update
whatever drifted in the same change.** A code change is not done until its docs match. This is a
hard rule; treat stale docs as a bug in the change.

When you add/remove a tool, or change a tool's parameters, response shape, annotations, or behavior,
review and update every surface that mirrors it:

- `docs/API.md` — per-tool request/response contract and the response-envelope section
- `CLAUDE.md` — the "MCP Tools Available" list and the "Adding New MCP Tools" example/pattern
- `README.md` — the tool list and any usage snippets
- `website/src/data/tools.ts` and `website/src/pages/tools.astro` — the public tools reference
  (name, title, kind, params, `data` payload, capability pills). Both pages **derive their counts**
  from that array — `toolCountPhrase` (the two headings) and `codeIntelligenceToolPhrase`
  (`index.astro`'s blurb), plus `toolCount` in `tools.astro`'s meta description — so a tool added to
  an existing group needs no page edit and the copy cannot go stale. A tool in a **new group**, or
  with a new `ToolKind`, still does: `groupBlurb` is kept in `index.astro` *and* `tools.astro`, and
  `kindLabel` in `tools.astro`; a missing key renders as nothing rather than failing. Never restate a
  count in a page's prose — that is how `tools.astro` came to announce "Thirteen tools" above
  fourteen cards (#197). Forgetting `tools.ts` itself is now **machine-checked**, not just swept for:
  `RoselineMCP.Tests/Release/WebsiteToolsDataContractTests.cs` pins the array's wire names against
  the reflected `[McpServerTool]` set (the same reflection `ToolDescriptionContractTests` uses), so
  adding, removing or renaming a tool without updating `tools.ts` is a red test naming the file, not
  a page that quietly drifts (#208)
- `mcpb/manifest.json` — the `tools[]` array (names + descriptions)
- `CHANGELOG.md` — **nothing to edit by hand.** release-please generates each release's entries
  from Conventional Commits, so a user-facing change is described by your PR *title*; write it to
  read well as a changelog line. Expand it, if the one-liner is not enough, in the open release PR

For non-tool changes, still check the docs that describe what you touched (architecture notes,
security considerations, config, the release process below). When unsure whether a doc is affected,
grep for the symbol/behavior name across `docs/`, `README.md`, `CLAUDE.md`, and `website/`.

## Architecture

### Service Layer Architecture

The application uses a dependency injection-based service architecture with clear separation of concerns:

1. **Interface Contracts** (`Interfaces/`): All services have corresponding interfaces for testability
2. **Service Implementations** (`Services/`): Business logic separated by responsibility
   - `SolutionAnalyzerService`: Roslyn-based solution/project analysis
   - `CodeFixService`: Automated code fix application
   - `AnalyzerCatalog`: Loads the bundled Roslynator analyzer/fixer assemblies from the
     `analyzers/` folder next to RoselineMCP.dll (the packages are analyzer-asset-only, so the
     csproj mirrors them there at build time)
   - `DiagnosticComputationService`: The one shared "compiler + analyzer diagnostics" pass
     (`CompilationWithAnalyzers`) used by all three diagnostics tools — bundled catalog plus the
     target project's own analyzer references, deduped by analyzer type; disabled via
     `RoselineMCP:RunAnalyzers = false` (compiler-only). Returns a `DiagnosticComputationResult`:
     the diagnostics **and** an `AnalyzerLoadReport` naming every reference that contributed
     nothing. Roslyn reports a reference it cannot load (built against a newer
     `Microsoft.CodeAnalysis` than ours — the SDK's own NetAnalyzers are the universal case) by
     returning an *empty array* and raising `AnalyzerFileReference.AnalyzerLoadFailed`, never by
     throwing; the service subscribes to that event around each `GetAnalyzers` call and
     **remembers** a failure per reference object, because Roslyn raises it once and then serves
     the cached empty answer silently (the workspace cache hands the same references to every
     later call) under a per-reference lock (a solution's projects are analyzed in parallel).
     Reasons: `load-failure` (with Roslyn's `errorCode` — `ReferencesNewerCompiler` names both
     versions; a *partial* failure keeps the analyzers that loaded and is still named),
     a reference that loads and declares no C# analyzer (generator-only, fixer-only and support
     assemblies — accurate, not alarming) is **counted** in `referencesWithoutAnalyzers`, never
     named (it was 33 notes of ~3 KB on every response), `unresolved` (the analyzer assembly is not on disk at all, so Roslyn handed back a
     sentinel carrying no analyzers and no generators — the reference `ProjectLoader` removes; see
     the `Unified project loading` bullet), `exception` (also the `(analyzer pass)` entry when the
     whole pass failed and the response fell back to compiler diagnostics). `analyzersRan: false` is the off state.
     `DescribeAnalyzerLoad(project)` yields the same report without a diagnostics pass — what
     `ApplyFixes` uses when none of its IDs had a fixer, so "no fixer" and "the reference carrying
     it never loaded" stay distinguishable
   - `VerificationService`: Compiles a candidate solution in memory and reports what the change did
     to the compiler's verdict — the gate behind the three write tools and the payload of
     `check_compilation`. Compiler-only by design (`DiagnosticComputationService.CompilerOnly`);
     caches per-project results keyed by **file path + both** the dependent semantic version and the
     dependent version (the semantic version alone is blind to method-body edits), storing detached
     `DiagnosticDetail` values only — with **absolute** file paths, because the anchor is not part
     of the key: relativization against the caller's `baseDirectory` happens on the way *out* of the
     cache, so one warm entry serves a `.sln`-anchored call and a `.csproj`-anchored one without
     handing the second caller the first's anchor (#199)
   - `DiagnosticFilterService`: Filtering and categorization of diagnostics
   - `CodeFixProviderFactory`: Dynamic loading of Roslyn and Roslynator fix providers. Two layers:
     a **process-wide map** built once in the constructor (the Roslyn built-ins, then the
     `AnalyzerCatalog` assemblies — first-wins per ID), and a **per-project overlay** of the
     `CodeFixProvider` types carried by the target project's own `AnalyzerReferences`, reflected
     once per reference object (`ConditionalWeakTable`) through the reference's own
     `IAnalyzerAssemblyLoader` — so it adds no assembly the diagnostics pass does not already load.
     Lookup order is map first, overlay second: an ID both can fix resolves to the bundled
     provider. The `Project`-taking overloads (`GetProviderForDiagnostic(id, project)`,
     `GetFixableDiagnosticIds(project)`) are what `ApplyFixes` and `suggestedFixableIds` use; the
     no-project members are the `null` case. The decision is recorded in `SECURITY.md`. A
     reference whose provider types cannot be loaded or instantiated (a `ReflectionTypeLoadException`,
     an assembly bound to a newer `Microsoft.CodeAnalysis.Workspaces`, every constructor throwing) is
     remembered per reference object at overlay build and read back by `DescribeFixerLoad(project)` as
     a `fixer-load-failure` note; `ListDiagnostics` and `ApplyFixes` append those after the
     analyzer-side notes (`IDiagnosticFilterService.DescribeFixerLoad` is the pass-through that
     keeps `SolutionAnalyzerService` free of the factory)
   - `PatchService`/`DiffService`: Unified diff generation for code changes
   - `MSBuildService`: MSBuildWorkspace management and initialization. When a workspace reports the
     SDK's workload resolver failing (`MSBuildWorkloadSdkResolver` — a broken workload install,
     MSB4242), it sets `WorkloadResolverDisabled` and creates every later workspace with the global
     property `MSBuildEnableWorkloadResolver=false`; `ProjectLoader.LoadAsync` and `AnalyzeSolution`
     reload once when their own load flipped it. Without this every project loads with no documents,
     so every navigation tool answers "0 found"/"Symbol not found" (it looked like a worktree bug)

3. **MCP Tool Layer** (`Tools/`): Static methods with `[McpServerTool]` attributes that bridge MCP protocol to services
4. **Model Layer** (`Models/`): DTOs for structured responses

### Key Architectural Patterns

- **Workspace Isolation (AnalyzeSolution)**: `AnalyzeSolution` creates a new MSBuildWorkspace per
  operation to prevent state pollution
- **Unified project loading**: `ListDiagnostics`, `ApplyFixes`, and all navigation/edit tools load
  their `project` through the single shared `IProjectLoader` (`ProjectLoader`) — one resolution
  behavior (auto-discovery, `.sln` support, exact-name project selection) everywhere. Being that
  single point is also what makes it the right place for one guard: `LoadAsync` removes the analyzer
  references Roslyn cannot checksum (`AnalyzerReferenceFilter`) — an `<Analyzer Include>` whose dll
  is absent resolves to a sentinel whose checksum throws, aborting all four relationship tools *and*
  `rename_symbol` (#242) — and carries their paths on `LoadedProject.UnresolvedAnalyzerReferences`,
  which is what keeps the removal named rather than silent (`analyzerLoad`'s `unresolved` reason).
  `CachingProjectLoader` passes the list through `CacheEntry`/`WrapShared` like `resolvedPath`.
  The same point records the `WorkspaceFailed` messages of each load (first 5) on
  `LoadedProject.WorkspaceFailures`, threaded the same way; the two `File not found in the loaded
  solution` errors append a bounded summary of them, and only when there are any (#254)
- **Workspace Cache (IProjectLoader-backed tools)**: `IProjectLoader` resolves to
  `CachingProjectLoader`, which reuses the loaded MSBuildWorkspace across tool calls. Each entry is
  fingerprinted (last-write-time + length of the `.sln`, every `.csproj`, every document, every analyzer reference path — including ones the loader stripped as unresolved, so a DLL that later appears busts the cache (#248) — plus
  their directories' mtimes to catch added/removed files) and re-stat'd on every load — any change
  on disk disposes the cached workspace and reloads fresh, so RoselineMCP's own
  `ApplyFixes`/`EditMember`/`RenameSymbol` writes self-invalidate it. Bounded (4 entries, LRU);
  disable with `RoselineMCP:WorkspaceCache = false` to load a fresh workspace per call.
  A bare stat match is not on its own trusted as proof of "unchanged": two writes whose length
  happens to match can produce an identical `(LastWriteTimeUtc, Length)` stamp if they land inside
  the OS's file-timestamp update granularity — the same defect class #233 found in `GuardService`,
  and a real trigger here (`rename_symbol` swapping a same-length identifier). Each **stamp**
  (per file/directory, not the fingerprint as a whole) decides for itself, once at capture, whether
  its own last write was still fresher than a short window (`RacyWindow`, 2 seconds) relative to the
  capture itself — modeled on git's "racily clean index" handling — and only a stamp captured that
  way also records a content signature (a file's SHA-256; a directory's sorted listing). A later
  check trusts a bare stat match for every stamp captured outside the window, exactly as before —
  the steady-state cost is unchanged — and falls back to comparing that signature for the rare stamp
  captured inside it: cheap (one small file, not a full workspace reload) and, unlike forcing a
  reload on every check for as long as the file stays inside the window, it terminates rather than
  cascades — a matching signature is a genuine cache hit, so a burst of calls right after a write
  (the `rename_symbol` → `check_compilation` sequence this server exists to serve) pays exactly one
  reload, for the write itself, not one per call (#235; the reload-every-time design was reviewed and
  rejected during the same fix for exactly this cascade).
  ⚠️ That switch is for isolation/debugging only — **it does not save memory**. Measured
  2026-07-25: disposing per call costs +26% resident memory and ~45× second-call latency, because
  a disposed workspace's memory is never returned to the OS. Releasing cached workspaces on idle
  was measured and rejected for the same reason; do not re-propose it without reading
  `docs/ARCHITECTURE.md` § Memory Management first
- **Compile-verified writes**: the three write tools compile the candidate change in memory and
  **refuse** it when it introduces compiler errors (`applied: false`, nothing written, diff and
  errors returned). The gate is `introduced`, never `compiles` — an already-broken repository stays
  editable. Escape hatch: `allowIntroducedErrors: true`. Verification runs **before** the
  write-confirmation elicitation, so a human is never asked to approve a write that is about to be
  refused **or that carries no changes at all** — both checks live once in
  `ToolExecutionHelper.RunVerifiedWriteAsync`, which all three tools call. An **unrestored**
  project is left out of the verdict and named in a note (#294). Unrestored means there is no
  `project.assets.json` one or two levels above `CompilationOutputInfo.AssemblyPath`, *and* the
  before-state already has missing-type or missing-name errors (`CS0246`/`CS0234`/`CS0012`/`CS0103`).
  Without this, a fresh worktree reported `compiles: false` and bogus `resolved` entries. A project
  with no packages compiles without a restore, which is why both conditions are required. Both
  live in `RestoreState`. The navigation tools use it too, across the loaded solution, judged on
  declaration diagnostics only and cached per compilation: their responses carry `notes`, and a
  failure carries the same text as `error.hint`, because there unresolved types silently degrade
  signatures (`= default` printed as `= null`) and references. A project whose compilation cannot
  resolve `System.Object` (`RestoreState.MissesCoreLibrary` — a non-SDK .NET Framework project with
  no reference assemblies) gets its own `Base class library not resolved:` note instead, naming the
  SDK-style + `Microsoft.NETFramework.ReferenceAssemblies` remedy; it stays in the verdict, and the
  navigation tools check it only on compilations the call already built (#325)
- **Client disconnect frees the confirmation wait** (#261): the SDK cancels nothing in flight on
  stdin EOF, so `Program.cs` uses `WithStreamServerTransport` over a stdin wrapped by
  `ClientDisconnect`, whose token `ConfirmDestructiveWriteAsync` links into its wait. It surfaces as
  `OperationCanceledException` — never `Proceed`, never `TimedOut` — and is independent of
  `ConfirmDestructiveWritesTimeout` (including `0`). Absent outside the real host (unit tests)
- **Steering hook (opt-in, `roseline-mcp steer`)**: a `PreToolUse` hook client (`Guard/SteerClient.cs`) that never
  talks to the server. It denies a raw-text dig into C# — `Read`/`Grep` of `.cs`, `grep`/`sed`/`cat`… in Bash —
  every time (escape hatch: `ROSELINE_RAW=1` in the Bash command) and an `Edit` of a `.cs` file once per
  session, naming the RoselineMCP call to make instead. `RoselineToolGuidance.Instructions` states the same
  rule in prose; measured, the prose gets RoselineMCP called in every session and the hook is what stops the
  parallel `grep`. Printed by `steer --print-hook`, never installed. With grep denied nothing cross-checks an
  incomplete answer: a coverage gap in a navigation tool becomes a wrong answer, not a slower one
- **Compile guard (opt-in, `RoselineMCP:Guard`)**: the same verdict, applied to **every** file
  write rather than only RoselineMCP's own. `GuardEndpoint` (an `IHostedService`, registered only
  when the switch is on) serves a local Unix-domain socket; the `roseline-mcp guard` verb
  (`Guard/GuardClient.cs`) is the `PostToolUse` hook client that queries it and exits `2` with the
  report on stderr, or `0` and silent. `GuardService` keeps a per-**solution** Roslyn `Solution`
  snapshot and edits it **forward** from disk — it never reloads to build a baseline, because two
  independent loads share no lineage and `GetChanges` then reports every pre-existing error as
  introduced (measured: `introduced: 1, preexisting: 0` on two loads of identical broken code).
  The baseline's document text is **pinned at establishment** (stat, then `WithDocumentText` from
  the file): `MSBuildWorkspace` documents are lazy, so otherwise the first verify reads the
  already-edited file as the "before" state and the first edit is silently absorbed (#266).
  It reports; it cannot block — `PostToolUse` has no blocking decision
- **Service Injection**: Tools receive services as first parameters via DI container
- **Typed Envelope**: Every tool returns a `ToolResult<T>` envelope (`{ ok, data, error }`) — the
  payload nested under `data` on success, error details under `error` on failure — and sets
  `UseStructuredContent = true` so the SDK also advertises an `outputSchema` and emits structured content.
  `error` carries `{ type, message, hint?, correlationId, resolvedPath? }`. `resolvedPath` names the
  absolute `.sln`/`.csproj` that answered, mirroring the success responses — the `.sln` when the
  project's solution was loaded and lists it, otherwise the `.csproj` opened directly (e.g. a
  project absent from its nearest ancestor `.sln`); it is **omitted — never
  `""` — when the failure happened before any project was resolved** (a bad argument rejected at the
  tool boundary, a load that itself failed), because "never resolved" is a different claim from
  "resolved to nothing". What decides presence is **when** the failure happened, not its `type`: an
  `InternalError` carries the path (only the *message* is scrubbed), so do a `TimeoutError` and a
  `ValidationError` the service raised after loading. The path travels from the service to
  `Error<T>`/`Cancellation<T>` on `Exception.Data` (`ResolvedPathStamp`) — the tool's `catch` block
  never sees the service's `loaded` handle. Every site that loads a project must stamp; a test pins
  the two counts together, since a missed site would drop the field silently
- **Error Resilience**: All tools return the failure envelope (`ok: false`) with error details, never
  throwing to the MCP layer
- **Streaming Prevention**: Stderr logging ensures clean stdio communication for MCP protocol

## Common Commands

### Build and Test
```bash
# Build the solution
dotnet build

# Run all tests
dotnet test

# Run tests with coverage (writes RoselineMCP.Tests/TestResults/coverage.cobertura.xml)
dotnet test --coverage --coverage-output-format cobertura --coverage-output coverage.cobertura.xml \
  --results-directory RoselineMCP.Tests/TestResults

# Run a specific test
dotnet test --filter "FullyQualifiedName~SolutionAnalyzerServiceTests"

# Run tests in a specific project (note the --project flag: a bare path is not accepted)
dotnet test --project RoselineMCP.Tests/RoselineMCP.Tests.csproj
```

> `dotnet test` runs in **Microsoft.Testing.Platform (MTP) mode**, opted into by the `test`
> section of `global.json`. xunit.v3 4.x is MTP-only — it has no VSTest bridge — so VSTest
> options no longer apply: `--logger` is rejected outright (exit code 5), and the coverlet
> `-p:CollectCoverage=true` properties are accepted by MSBuild but silently do nothing, because
> MTP never invokes the `VSTest` target coverlet hooks into. Filters are the exception:
> `--filter "FullyQualifiedName~X"` still works through xunit's VSTest-syntax shim, alongside the
> native `--filter-class` / `--filter-method` / `--filter-trait` / `--filter-query`.

### Running the MCP Server
```bash
# Run in development mode
dotnet run --project RoselineMCP/RoselineMCP.csproj -f net11.0

# Run with specific environment
DOTNET_ENVIRONMENT=Development dotnet run --project RoselineMCP/RoselineMCP.csproj -f net11.0

# Watch mode for development
dotnet watch run --project RoselineMCP/RoselineMCP.csproj -f net11.0
```

### Package Management
```bash
# Restore all packages
dotnet restore

# Add a new package
dotnet add RoselineMCP/RoselineMCP.csproj package PackageName

# Update packages
dotnet list package --outdated
```

## MCP Tools Available

> The diagnostics tools (1–3) report compiler **and** analyzer diagnostics: the bundled
> Roslynator analyzers plus the target project's own analyzer references are executed via
> `CompilationWithAnalyzers` (`DiagnosticComputationService`). `RoselineMCP:RunAnalyzers = false`
> makes them compiler-only. All three carry an `analyzerLoad` block naming every analyzer
> reference that failed to load and why (`referencesConsulted`, `referencesContributing`,
> `referencesWithoutAnalyzers` — references that loaded and declare no C# analyzer, counted not named,
> `analyzersLoaded`, `analyzersRan`, `notes[] { reference, reason, errorCode?, message? }` with reasons
> `load-failure`, `unresolved`, `exception` and, on tools 2 and 3, `fixer-load-failure`) — **omitted when
> every consulted reference contributed and nothing failed** (present when `notes[]` is non-empty,
> `referencesWithoutAnalyzers > 0`, or `analyzersRan` is false), so an absent block means "nothing to
> report" and a present one always says something (`analyzersRan: false` when the pass is off). Degraded coverage is
> named, never silent.

### 1. AnalyzeSolution
Analyzes entire C# solutions for diagnostics with filtering options.
- **Parameters**: pathOrGit, branch, include, exclude, severity, maxDiagnostics
- **Returns**: Solution summary, project counts, top diagnostics with location details,
  `analyzerLoad` (merged across the analyzed projects: reference counters summed, `analyzersLoaded` the largest per-project count, each reference named once; no fixer-side notes)

### 2. ListDiagnostics  
Gets detailed diagnostics for specific projects with statistics. Loads via `IProjectLoader`, so
`project` is **optional** (same auto-discovery and `.sln` support as the navigation tools).
- **Parameters**: project (optional), ids[], files[], max
- **Returns**: `resolvedPath` (the absolute `.sln`/`.csproj` actually loaded), diagnostics list, statistics by ID/severity, suggested fixable IDs (fixers from the Roslyn built-ins, the bundled catalog **and the project's own analyzer references** — bundled wins on a shared ID), `analyzerLoad`

### 3. ApplyFixes
Applies automated code fixes for specified diagnostic IDs. Loads via `IProjectLoader`, so
`project` is **optional** (same auto-discovery and `.sln` support as the navigation tools).
**Project-scoped**: a `.sln` target fixes its primary project only — the scope is enforced on the
write path (after every fix the working solution is rebuilt from the anchor project's changed
documents alone, carried by `DocumentId`, so what is verified is what is written — a linked file is
written from the anchor's copy regardless of project order) and reported in `notes[]` (which project
was fixed and which of the solution's were skipped — only when the caller's target was the solution,
never when they named a `.csproj` — plus any linked file whose write reaches a sibling), on every
path including preview.
- **Parameters**: ids[], project (optional), previewOnly, allowIntroducedErrors, max
- **Returns**: `resolvedPath` (the absolute `.sln`/`.csproj` actually loaded), changed files (relative to `resolvedPath`'s directory, forward slashes), unified diff patch, applied fixers list, `notes[]` (scope + per-ID status), `applied`, `verification`, `analyzerLoad` (from the first diagnostics pass — so "no diagnostics found for X" can be told apart from "the analyzer that reports X never loaded"). Fixers are resolved through the same three layers as `ListDiagnostics`' fixable IDs

### 14. CheckCompilation
Answers "does this compile right now, and what broke" against on-disk state — the replacement for a
`dotnet build` round trip in the edit loop. **Compiler diagnostics only** (unlike tools 1–3), so it
is fast enough for the inner loop; read-only.
- **Parameters**: project (optional), max (default 20)
- **Returns**: the verification verdict — `resolvedPath`, `compiles`, `errors[]`, `omitted`,
  `scope[]`, `scopeComplete`, `notes[]`

### 15. SuggestFixExamples
For a diagnostic no code fixer can repair: returns *key examples* - sites in the same solution, in the
same syntactic/symbol shape (`ShapeKey`), where the diagnostic does **not** fire - plus the rule's
title, description and help link. Read-only; the analyzer is the predicate (set difference against
the one diagnostics pass), and the agent writes the edit itself.
- **Parameters**: id (required), project (optional), file, line, maxExamples (default 3), maxCandidates (default 2000)
- **Returns**: `resolvedPath`, `rule`, `hasFixer`, `alert` (absent when the ID does not fire), `examples[]`,
  `candidatesScanned`, `truncated`, `notes[]`

### 4. CreatePatch
Generates unified diff patches between text versions.
- **Parameters**: before, after, fileName
- **Returns**: Unified diff, line counts, change summary

### Code Navigation Tools (read-only, token-efficient)
These return precise structure instead of whole files (backed by `ICodeNavigationService` /
`CodeNavigationService`, which loads via `IProjectLoader`). Each response carries `notes?` (a failure, `error.hint`)
when a project of the loaded solution was never restored or misses its base class library — see *Compile-verified writes*. All take an **optional** `project`
(name, directory, `.csproj` path, `.sln`, or `.slnx` path); when omitted, RoselineMCP auto-discovers the
solution/project from its working directory, nearest level first — the cwd itself wins when it has
exactly one candidate, then each parent directory (up to 3) in order, then immediate
subdirectories — failing with an actionable message only when nothing is found or a single level
itself has multiple candidates. AppleDouble shadow files (`._App.sln`, `._App.csproj` — what macOS
leaves beside a file after an exFAT/SMB/zip round-trip) are never candidates, at any level or in the
bare-name sweep. The containing solution is loaded when present — found by walking up from the
resolved `.csproj`; an ancestor directory holding more than one `.sln` is refused with the same
ambiguity error rather than guessed at — but only for an **inferred** target (auto-discovery, a bare
name, or a directory). An **explicitly-named** `.csproj` path never fails over that ambiguity: the
caller already said which project they mean, so `LoadAsync` degrades to loading it standalone (the
same fallback already used when a resolved `.sln` simply doesn't list the project) instead of
refusing the call (#213) — and symbol search/resolution spans
every project in it — a symbol declared only in a sibling project the anchor doesn't reference
(e.g. the Tests project) is still found, and references/renames span projects.

⚠️ **The working directory is the *server's*, fixed at spawn — not the agent's.** They diverge
whenever the two are different checkouts, whether the agent walked into one or was spawned in one:
a git worktree (`.claude/worktrees/<name>`) sits below the level walk's reach, so an omitted
`project` silently resolves the **main checkout** — on a *read*. (A `project` naming a checkout's
root **directory** — no `.csproj`, exactly one `.sln`/`.slnx` — resolves to that solution.) On a **write** it is now refused
instead (#240, see *Write-target ambiguity* below). Two checkouts of the
same repo are otherwise reported identically (same project name, same relative paths), so every
response from a tool with an optional `project` — tools 2, 3, 5–13 and 14 — carries **`resolvedPath`**,
the absolute `.sln`/`.csproj` that actually answered — the `.sln` when the solution was loaded and
contains the project, otherwise the `.csproj` that was opened directly (e.g. a project not listed in
its nearest ancestor `.sln`). Pass an absolute path as `project` to target a
specific checkout. (`AnalyzeSolution` is excluded: `pathOrGit` is required, so it never
auto-discovers.)

**Relative paths hang off `resolvedPath`.** The navigation tools' `file`/`definitionFile`,
`ApplyFixes`/`EditMember`/`RenameSymbol`'s `changedFiles` **and unified-diff headers**, and
`verification.errors[]`/`CheckCompilation`'s `errors[]`, are all
relativized against the directory of *that same response's* `resolvedPath` —
`LoadedProject.BaseDirectory`, the one authoritative anchor. Four services used to each
re-derive `Solution.FilePath ?? Project.FilePath`, which stopped agreeing with `resolvedPath` once
#151 fixed it (#181 fixed three, #199 the fourth). Concretely: the solution's directory when the
`.sln` answered, the project's own when the `.csproj` did — including a project absent from its
nearest ancestor `.sln`. So `Path.GetDirectoryName(resolvedPath)` joined with such a path is a real
file on disk, and a returned `patch` applies from that directory rather than from the repo root.

The anchor reaches `VerificationService` as the **required** `baseDirectory` parameter on
`IVerificationService.VerifyAsync`, threaded from each of its five call sites (`CodeEditService` ×2,
`CodeFixService`, `CheckCompilationTool`, `GuardService`). Required, with no default, deliberately:
a default would silently reinstate the re-derived anchor, so forgetting it is a compile error rather
than a wrong path. `null` is the legal in-memory case and leaves paths absolute. No shipped code
re-derives the anchor any more — `Solution.FilePath ?? …` survives only as
`LoadedProject.ResolvedPath`'s own definition.

⚠️ **One thing this does *not* cover**, so don't state the rule more widely than it holds:
`ListDiagnostics`/`AnalyzeSolution` report `file` as an **absolute** path (`DiagnosticDetail.File =
location.Path`) — pre-existing, unrelated to the anchor, and a wire-shape change if touched.


That remedy covers **failures too**, and they are the common shape of this mistake: querying the
wrong checkout usually produces `NotFoundError: Symbol not found: 'X'`, not a wrong-but-successful
answer. The failure envelope's `error.resolvedPath` names the checkout that was searched, so
"the symbol is not there" stays distinguishable from "you asked the wrong tree".

- **5. SearchSymbols** — `project`, `query` (wildcard/substring), `file` (outline), `kinds[]`, `max`, `implementations` (each returned type also lists its implementers — name, kind, file — so mapping many interfaces is one call), `derivedFrom` (only types implementing or deriving from the named type, matched by name so framework types work — the always-loaded answer to "who implements `IDisposable`"). `file` may be a folder (a search scope), or `File.cs:203` (a stack frame): `symbols` are then the declarations enclosing that line and `line` gives its text and the members it references. `text` searches string literals and comments, documentation comments included, instead of symbol names (whole word, any case; rows in `textMentions[]`) — what no symbol names, so that grep is never the only answer. Returns symbol summaries or a file outline. `truncated` is always present here and on tools 7–9: `false` is the statement that the list is whole (an omitted flag made agents re-read the source to check).
- **6. GetSymbolInfo** — `project`, `symbol`, `includeSource`. Returns kind/modifiers/signature/baseTypes/interfaces/docs/definition (+ optional source); accessibility is inside `signature`, and empty/absent fields are omitted. A type also returns `members[]` (every member's signature), and its source only up to `CodeNavigationService.MaxTypeSourceLines` (80) — beyond, a note says so. A bare name shared by one type and by members named after it (`Color Color`) resolves to the type (`SymbolResolver.ResolveAllAsync`).
- **7. FindReferences** — `project`, `symbol`, `includeDefinition`, `max`, `path` (file-prefix filter, e.g. to leave tests out), `members` (on a type: search every declared member; rows gain `target`, and `targets[]` gives each member's signature + `references`/`fromOtherTypes` counts, unused included). Returns use sites (file/line/`member` — the enclosing `Type.Member`, so "which methods call this" is one call/snippet), plus `textMentions[]` (string literals and comments naming the symbol, `file:line: text` — the receipt that stops the follow-up grep) and `implementations[]` for an interface/virtual/abstract/override member — the declarations implementing or overriding it, which are not use sites but which a rename edits.
- **8. FindImplementations** — `project`, `symbol`, `max`. Returns implementations/overrides/derived types, in-source only (a framework interface would otherwise list every referenced assembly's implementers).
- **9. GetCallGraph** — `project`, `method`, `direction` (callers|callees|both), `depth` (1-3), `max`. Returns a cycle-safe call tree with a top-level `truncated` (true only when `max` cut the walk). A node's own `truncated` marks a cycle only; a depth-limit node just has no `children`. Callees cover invocations and `new T(...)`, lambdas and local functions included.
- **10. GetTypeHierarchy** — `project`, `type`, `direction` (base|derived|both). Returns base chain, interfaces, derived types.
- **13. GetSymbolAtPosition** — `project`, `file` (name or path suffix), `line` (1-based), `column` (optional, 1-based). Resolves a file:line(:column) — from a diagnostic, stack trace, grep, or `find_references` — to the symbol there (declared or referenced; line-only prefers declarations). Returns name/fullName/kind/signature/containingType/`isDeclaration`/definition location (+ optional docs); empty/absent fields are omitted.

### Code Editing Tools (write, `previewOnly` defaults to true)
Surgical edits (backed by `ICodeEditService` / `CodeEditService`, reusing `IDiffService`). Like
`ApplyFixes`, nothing is written unless `previewOnly: false` is passed explicitly. `project` is
optional here too (same auto-discovery and `.sln` support as the navigation tools).

Every write is **compile-verified** before it touches disk: the candidate change is compiled in
memory and refused when it introduces compiler errors (`applied: false`, nothing written, the diff
and the introduced errors returned). Pass `allowIntroducedErrors: true` to override, and `max`
(default 20) to bound the reported diagnostics.

- **11. EditMember** — `project`, `symbol`, `operation` (replace|add|delete), `newSource`, `previewOnly`, `allowIntroducedErrors`, `max`. Returns changed files + unified diff + `verification`. A constructor is `Type.Type` (or `Type..ctor`/`Type.#ctor`, with a parameter list for an overload) — resolved by `SymbolResolver` for every tool, never falling back to the type; replacing a type with a single member is refused regardless of `allowIntroducedErrors` (#305). `newSource` may hold several members: `replace` puts the first in the target's place and inserts the rest right after it, `add` appends them all (#309).
- **12. RenameSymbol** — `project`, `symbol`, `newName`, `previewOnly`, `allowIntroducedErrors`, `max`. Roslyn solution-wide rename; returns changed files + unified diff + `verification` + `oldNameMentions[]` (the C# lines still holding the old name, as `file:line: text`).

> `MoveMember` (moving a member between types) is intentionally **not** implemented — it is a
> refactor rather than a token-saver and is the highest-risk to get subtly wrong. Consider it a
> documented follow-up.

## Adding New MCP Tools

When implementing new tools:
1. Add method to appropriate tool class in `Tools/` with `[McpServerTool(UseStructuredContent = true)]`
2. Use `[Description("...")]` on method and all parameters for documentation
3. Accept required services as first parameters (injected automatically)
4. Return a `ToolResult<T>` envelope — the payload on success, a classified failure envelope on error
5. Handle exceptions and return the failure envelope (never throw to the MCP layer)
6. State one `Limitations:` clause and one `Example:` line in the `[Description]`, reusing
   `RoselineToolDescriptions.ProjectAutoDiscoveryLimit` when `project` is optional. Keep the whole
   description ≤ 165 words — `ToolDescriptionContractTests` enforces all three (and the tool count,
   so a new tool trips it until you opt it in deliberately)
7. Leave the tool deferred unless it is a navigation entry point: `[McpMeta(RoselineToolGuidance.AlwaysLoadMetaKey, true)]`
   exempts a tool from Claude Code's `ToolSearch` deferral and is pinned to four tools by
   `ToolDescriptionContractTests` — each one added costs its schema in every session

Example:
```csharp
[McpServerTool(UseStructuredContent = true)]
[Description("Tool description — what it does, and when to prefer it over Read/Grep. "
    + "Limitations: the failure mode a caller cannot infer (capped by max, not atomic, preview-only, …)."
    + RoselineToolDescriptions.ProjectAutoDiscoveryLimit
    + " Example: new_tool{param:'value'} -> what comes back.")]
public static async Task<ToolResult<Result>> NewTool(
    IRequiredService service,
    [Description("Parameter description")] string param,
    ILoggerFactory? loggerFactory = null,
    McpServer? server = null,
    CancellationToken cancellationToken = default)
{
    using var invocation = ToolExecutionHelper.BeginInvocation(nameof(NewTool), loggerFactory, server);
    try
    {
        var result = await service.ProcessAsync(param, cancellationToken);
        invocation.MarkSuccess();
        return ToolResult<Result>.Success(result);
    }
    catch (Exception ex)
    {
        invocation.MarkFailure(ex.Message);
        // ToolExecutionHelper.Error<T> classifies the exception into the closed error-type set and
        // returns { ok: false, error: { type, message, correlationId, resolvedPath? } } —
        // never rethrowing. resolvedPath is read off ex.Data and stays absent when nothing resolved.
        return ToolExecutionHelper.Error<Result>(ex, invocation.CorrelationId, invocation.Logger);
    }
}
```

## Testing Strategy

### Unit Test Structure
- Tests located in `RoselineMCP.Tests/`
- Mirror the main project structure (Services/, Tools/)
- Use xUnit as the test framework
- Mock dependencies using interfaces

### Running Tests
```bash
# Run with detailed output
dotnet test --output Detailed

# Run with test filter
dotnet test --filter DisplayName~CodeFix

# Generate test reports (TRX for CI; xunit also ships html/junit/ctrf/xml reporters)
dotnet test --report-trx --report-trx-filename test-results.trx
dotnet test --report-xunit-html --report-xunit-html-filename test-results.html
```

## Dependencies

### Core MCP and Hosting
- **ModelContextProtocol** (2.4.0): MCP server implementation
- **Microsoft.Extensions.Hosting**: Application hosting and DI
- **Microsoft.Extensions.DependencyInjection**: Service registration

### Roslyn Analysis and Fixes
- **Microsoft.CodeAnalysis.CSharp**: Core Roslyn compiler
- **Microsoft.CodeAnalysis.Workspaces.MSBuild**: Solution/project loading
- **Microsoft.Build.Locator**: MSBuild resolution
- **Microsoft.CodeAnalysis.Features**: Code fix providers

### Analyzers and Rules
- **Roslynator.Analyzers**: Additional C# analyzers (RCS1xxx) + their fixers
- **Roslynator.CodeAnalysis.Analyzers**: Analyzers for Roslyn-API code (RCS9xxx)
- **Roslynator.CodeFixes**: Code fix providers for compiler (CS) diagnostics
- **Roslynator.Formatting.Analyzers**: Formatting rules (RCS0xxx, mostly disabled by default)

These four packages are **analyzer-asset-only** (no `lib/` folder), so RoselineMCP.csproj mirrors
their `analyzers/dotnet/roslyn4.7/cs/*.dll` into an `analyzers/` folder in the build/publish/tool
output (see the `RoslynatorAnalyzerAsset` item group). At runtime `AnalyzerCatalog` loads them
from there via `Assembly.LoadFrom`; nothing references them as ordinary lib dependencies.

### Utilities
- **DiffPlex**: Unified diff generation

### Testing
- **xunit.v3** (4.x): Test framework *and* runner — it hosts itself on Microsoft.Testing.Platform,
  which is why the test project sets `<OutputType>Exe</OutputType>` and why there is no
  `xunit.runner.visualstudio` and no `Microsoft.NET.Test.Sdk`
- **Microsoft.Testing.Extensions.CodeCoverage**: the single coverage producer (cobertura output)
- **Microsoft.Testing.Extensions.TrxReport**: TRX report for CI

> These two extension packages are versioned against `Microsoft.Testing.Platform` (2.5.3, pulled
> in by xunit.v3 4.x). Bump them together with xunit.v3, never one alone.

## Environment Configuration

The application supports environment-specific configuration through:
- `appsettings.json`: Base configuration, loaded from the install directory
  (`AppContext.BaseDirectory`, next to the binary) — never from the process working directory, so
  a target repository's own `appsettings.json` cannot reconfigure the server
- `appsettings.{Environment}.json`: Environment-specific overrides (same directory)
- `ROSELINE_` prefixed environment variables — double prefix for the `RoselineMCP` section, e.g.
  `ROSELINE_RoselineMCP__EnableDiagnosticLogging=true`
- Command-line arguments (highest precedence)

Configuration is read once at startup; no reload-on-change file watchers are registered.

The `RoselineMCP` section carries nine operator switches — `DefaultTimeout`,
`EnableDiagnosticLogging`, `WorkspaceCache`, `RunAnalyzers`, `ConfirmDestructiveWrites`,
`ConfirmDestructiveWritesTimeout`, `Guard`, `GuardEndpoint` and `GuardTimeout`. The
`ConfirmDestructiveWrites*` pair governs the write-confirmation elicitation. Leave
`ConfirmDestructiveWrites` `true` (the default) for interactive installs; set
`ROSELINE_RoselineMCP__ConfirmDestructiveWrites=false` on unattended hosts (CI, headless agents)
whose client can elicit but has no human to answer. `ConfirmDestructiveWritesTimeout` (default
`300000`, 5 minutes) bounds how long that prompt is waited on: on expiry the call returns a preview
with a note instead of writing, so an unanswered confirmation can no longer block a tool call
forever. It is deliberately a separate clock from `DefaultTimeout` — that is an analysis budget,
and human think-time must not be charged against it. `0` or less restores the unbounded wait.

The `Guard*` trio governs the **compile guard** (see Architecture). `Guard` is `false` by default;
setting it `true` makes the server open a local, per-user endpoint (`0600`) that the
`roseline-mcp guard` hook client queries. `GuardEndpoint` overrides the derived socket path.
`GuardTimeout` (default `10000`) bounds how long the *client* waits before giving up **silently** —
a third distinct clock, for the same reason as the one above: it bounds a hook the agent harness
will itself kill, not an analysis.

Logging levels adjust automatically:
- **Development**: Debug level for RoselineMCP namespace
- **Production**: Information level for RoselineMCP namespace

## Security Considerations

- **Read-only by default**: `ApplyFixes`' `previewOnly` parameter defaults to `true` at the MCP
  tool boundary — no file is written to disk unless the caller explicitly passes
  `previewOnly: false`. Behind that opt-in sits a *second*, best-effort guard: the write tools
  elicit a human confirmation before writing. It is best-effort by design (a client that cannot
  elicit still writes), but silence is not consent — an elicitation the client accepts and never
  answers expires after `RoselineMCP:ConfirmDestructiveWritesTimeout` (default 5 minutes) and
  downgrades the call to a preview rather than writing or hanging. An operator can disable the
  gate outright with `RoselineMCP:ConfirmDestructiveWrites = false` — after which the explicit
  `previewOnly: false`, plus the write-target ambiguity refusal below (which that switch does not
  reach), is what stands between a tool call and a disk write. See `SECURITY.md`.
- **Write-target ambiguity is refused, unconditionally** (#240, #245): a write tool called with
  `previewOnly: false` and a `project` that is not an absolute path — omitted, blank, `"."`, a bare
  project name, a relative `.sln` — fails with `ValidationError` — nothing
  resolved for real, nothing elicited, nothing written — when the resolved checkout carries
  linked-worktree metadata (`ProjectLoader.HasLinkedWorktreeAmbiguity`: a `.git` *file*, i.e. a
  linked worktree or a submodule; or a `.git` directory whose `worktrees/` has entries, i.e. a main
  checkout that has them). Sibling checkouts of one repo hold the same projects at the same relative
  paths, so an omitted `project` resolves a *plausible* target in the wrong tree and the write
  succeeds there — `resolvedPath` discloses it only in the response to the call that already changed
  the file. The check lives in `ToolExecutionHelper.RunVerifiedWriteAsync` **above** the
  `previewOnly || !CanAskHuman(...)` short-circuit, which is the whole point: below that line is
  exactly what `ConfirmDestructiveWrites = false` turns off. Reads are untouched (warn-only via
  `resolvedPath`), previews are untouched, and an **absolute** `project` is never refused — the one
  spelling that names a checkout. The predicate is `Path.IsPathFullyQualified`, not
  `Path.IsPathRooted`: Windows' `\src\App.csproj` and `C:App.csproj` are rooted yet still resolve
  against a current directory, which is the property the guard exists to detect.
- **Compile-verified writes**: before any write tool touches disk, the candidate change is compiled
  in memory and refused if it introduces compiler errors. The guarantee is precise and deliberately
  narrow: **the verified change set compiles, and no refused edit is ever written** — *not* that the
  working tree always compiles after any outcome. Both multi-file writers apply changes file by
  file, so an interrupted rename leaves some files written and some not (covered by
  `CodeEditServiceTests.RenameSymbol_Multi_File_Write_Is_Not_Atomic`). `allowIntroducedErrors: true`
  waives the gate; `scopeComplete: false` says the gate could not see every dependent.
- **Real Git support**: `pathOrGit` accepts `http://`/`https://` Git URLs. RoselineMCP performs a
  shallow (`--depth 1`), read-only clone into a fresh temp directory using the system `git`
  executable, and deletes that directory once the operation finishes. Any other scheme (local
  path, `ssh://`, `git://`, `file://`, ...) is never treated as a Git remote.
- **MSBuild is not a sandbox**: loading a `.sln`/`.csproj` via `MSBuildWorkspace` is a design-time
  MSBuild evaluation, not a safe parse — it can execute build logic embedded in the project
  (`<Exec>` tasks, custom `UsingTask` assemblies, imported `.targets`/`.props`). Analyzing a fully
  untrusted repository or URL carries a real code-execution risk on the host running RoselineMCP.
  See `SECURITY.md` for the full write-up and operator recommendations.
- **Analyzer execution is code execution**: the diagnostics tools run Roslyn analyzers by default —
  the bundled Roslynator set *and* the target project's own analyzer references, which are
  third-party code executed in-process at analysis time. `RoselineMCP:RunAnalyzers = false`
  disables the **diagnostic analyzer** pass (compiler-only diagnostics). See `SECURITY.md`.
- **Code-fix providers are loaded from the project's `AnalyzerReferences` too — by decision.**
  The lookup adds no assembly the analyzer pass does not already load (each reference's assembly
  comes through its own `IAnalyzerAssemblyLoader`); it instantiates additional `CodeFixProvider`
  *types* from resident assemblies. `RunAnalyzers = false` does not govern it. Recorded in
  `SECURITY.md` so the choice stops being implicit.
- **Source generators run regardless of `RunAnalyzers`**: generators ship through the same
  `AnalyzerReferences` but execute as part of building *any* compilation, not as part of the
  diagnostics pass — so every semantic path runs them, including all navigation tools (via
  `SymbolResolver`), `ApplyFixes` and `AnalyzeSolution`. They cannot be suppressed without breaking
  semantic analysis: stripping `AnalyzerReferences` removes the generated types too, so every symbol
  resolving through generated code would report as a compile error. `RunAnalyzers = false` narrows
  the code-execution surface of an untrusted repository; isolation, not the switch, is the
  mitigation. See `SECURITY.md`.
- **`check_compilation` builds a compilation**, so it carries the same code-execution surface as
  every other semantic path: source generators shipped through the target project's
  `AnalyzerReferences` run as part of building it. It does *not* run diagnostic analyzers.
- **`suggest_fix_examples` is read-only and deliberately outside the write/compile-verification gate**:
  it proposes no edit and builds no candidate solution. It runs the diagnostic analyzers exactly as
  `list_diagnostics` does (so it carries the same code-execution surface and honours
  `RoselineMCP:RunAnalyzers`); the edit the agent then writes still goes through `edit_member` /
  `apply_fixes` and their compile gate.
- **No dedicated path-traversal sanitization**: solution/project paths are resolved with plain
  `File.Exists`/`Directory.Exists` checks, not canonicalized against an allowed root. Treat
  `pathOrGit`, `project`, and `branch` as trusted operator input rather than sandboxed against
  arbitrary/hostile callers.
- `AnalyzeSolution` creates a fresh `MSBuildWorkspace` per operation (see "Workspace Isolation"
  above). Every other project-loading tool (`ListDiagnostics`/`ApplyFixes`/navigation/edit) loads
  through `IProjectLoader` and reuses a cached, read-only workspace across calls (see "Workspace
  Cache" above): Roslyn `Solution` snapshots are immutable, and the cache is invalidated by an
  on-disk fingerprint check on every call, so no stale state leaks between calls — including after
  `ApplyFixes`' own writes. Set `RoselineMCP:WorkspaceCache = false` to disable caching entirely.
- Changes from `ApplyFixes` are always returned as a unified diff patch in the response, in
  addition to (optionally) being written to disk.

## Releasing a New Version

Releases are cut by [release-please](https://github.com/googleapis/release-please)
(`.github/workflows/release-please.yml`). **There is no tag to push and no version to pick** — both
are derived from the Conventional Commits on `dev`. Full detail in `PUBLISH.md`.

1. **Land everything first** with Conventional Commit PR titles. The repo squash-merges, so the PR
   title *is* the commit release-please parses: the type selects the version bump (`feat:` → minor,
   `fix:` → patch, `!`/`BREAKING CHANGE` → major) and the changelog section. A bare title produces
   no release entry — but this is now enforced rather than conventional (#164): the `PR title`
   workflow (`.github/workflows/pr-title.yml`) fails any PR whose title is not a Conventional
   Commit, and `squash_merge_commit_title` is `PR_TITLE` (`.github/repo-setup.yml`), so that
   reviewed title is always what lands on `dev` — regardless of how many commits the PR carries.
   Squash is also the only merge method enabled on the repository, so the "PR title becomes the
   commit" premise is a mechanism, not a convention, end to end.
2. **release-please opens or updates a release PR** (`chore(dev): release X.Y.Z` — the scope is the
   target branch, not `main`) on every push to
   `dev`, carrying the version bump, the regenerated `CHANGELOG.md`, and the three JSON manifest
   version fields (`.mcp/server.json` ×2, `mcpb/manifest.json` — see `release-please-config.json`).
3. **Review the release PR.** Check the version it chose, and expand any generated changelog entry
   whose one-line commit subject loses something that mattered — it is an ordinary PR and editing it
   before merge is the intended workflow.
4. **Merge it. That is the release.** The same run tags `vX.Y.Z`, creates the GitHub Release, and
   then — gated on `release_created` — runs `publish` (pack → verify the packed `.mcp/server.json`
   → NuGet via Trusted Publishing → `.mcpb` → attach assets → trigger the docs rebuild),
   `publish-registry` (wait for NuGet to index → `mcp-publisher login github-oidc` → publish), and
   `docker` (multi-arch to Docker Hub + GHCR).
5. **Verify after the run**: NuGet has `X.Y.Z`, the GitHub Release exists with both assets, the MCP
   Registry entry shows `X.Y.Z`, the image is on both registries, and the docs `/releases` page
   lists it.

**Invariants (do not violate):**
- The MCP server name and the README `<!-- mcp-name: … -->` marker are **case-sensitive** and must
  match the GitHub org login exactly: `io.github.Atypical-Consulting/roseline-mcp`. A mismatch makes
  the registry publish `403`.
- `.mcp/server.json` must stay valid against the current published schema — check with
  `mcp-publisher validate .mcp/server.json` before releasing if you touched it.
- **Never** run `dotnet nuget push`, push a `vX.Y.Z` tag, or create the GitHub Release manually —
  release-please owns all three. A hand-pushed tag now fires *nothing*: the publishing jobs are
  gated on `release_created`, not on a tag.
- **Publishing must never be moved back to a tag-triggered workflow.** GitHub does not fire
  `on: push: tags` / `on: release` for a `GITHUB_TOKEN`-created tag, so such a workflow would never
  run again — silently. Pinned by `RoselineMCP.Tests/Release/ReleaseWorkflowTests.cs`.
- **`issues: write` must stay in the workflow's permissions.** release-please identifies a merged
  release PR solely by the `autorelease: pending` label and has to create it; without the
  permission the release PR merges and is never recognised — no tag, no Release, no publish, and no
  failed step.
- **The nuget.org Trusted Publishing policy names the workflow file** (`release-please.yml`).
  Renaming or replacing that workflow invalidates the policy and the push 403s *after* the tag and
  Release already exist.
- **Recover a failed publish with "Re-run failed jobs", never "Re-run all jobs"** — the latter
  re-runs release-please, which sees the release already created, reports `release_created: false`,
  and skips every publishing job.
- The registry entry is immutable per version: to change published metadata (e.g. `websiteUrl`),
  ship a new version.
- `CHANGELOG.md` has **no `## [Unreleased]` section** any more; release-please generates each
  release's entries. Do not reintroduce one — it would sit below the newest generated release and
  read as stale.