# Security Policy

## Supported Versions

RoselineMCP is currently pre-1.0/early-stage software distributed as a NuGet
global tool. Security fixes are applied to the latest published release on
the `dev` branch. There is no long-term support (LTS) branch at this time.

| Version | Supported          |
| ------- | ------------------ |
| Latest  | :white_check_mark: |
| Older   | :x:                |

## Reporting a Vulnerability

**Please do not report security vulnerabilities through public GitHub
issues, discussions, or pull requests.**

Instead, report vulnerabilities privately using GitHub's private
vulnerability reporting feature:

1. Go to the [Security tab](https://github.com/Atypical-Consulting/RoselineMCP/security) of this repository.
2. Click **"Report a vulnerability"**.
3. Fill in as much detail as you can, including:
   - A description of the vulnerability and its potential impact
   - Steps to reproduce (a minimal solution/project that triggers the issue is ideal)
   - The RoselineMCP version, .NET SDK version, and OS you tested on
   - Any relevant MCP tool call and parameters (e.g. `AnalyzeSolution`, `ApplyFixes`) involved

If you are unable to use GitHub's private reporting for any reason, you may
open a regular issue asking a maintainer to provide an alternative private
contact channel — please do not include vulnerability details in that issue.

### Response Time

We aim to acknowledge new reports within **7 days** and to provide an
initial assessment (severity, affected versions, and a remediation plan or
timeline) within that same window. Timelines for a fix or patch release will
depend on severity and complexity, and we will keep the reporter updated
throughout the process.

## Known Risk: MSBuild Design-Time Evaluation

RoselineMCP loads solutions and projects via `MSBuildWorkspace` in order to
run Roslyn analyzers and code fix providers. **Loading a `.csproj`/`.sln`
this way is a design-time MSBuild evaluation, not a sandboxed parse.**
MSBuild evaluation can execute build logic embedded in the project files it
loads, including but not limited to:

- `<Exec>` tasks and other inline shell/process invocations
- Custom MSBuild task assemblies (`UsingTask`) referenced by the project
- Imported `.targets`/`.props` files, including ones pulled in transitively
  via NuGet packages or `Directory.Build.props`/`Directory.Build.targets`

This means analyzing a **fully untrusted** repository (e.g. an arbitrary
Git URL supplied to `AnalyzeSolution`) carries a real risk of arbitrary code
execution on the host running RoselineMCP, independent of the "no code
execution" guarantees that apply to the *analyzed application code itself*.
RoselineMCP does not attempt to sandbox or disable MSBuild task execution
during workspace loading.

**Analyzer execution is a second, related surface.** The diagnostics tools
(`AnalyzeSolution`, `ListDiagnostics`, `ApplyFixes`) run Roslyn analyzers by
default: the Roslynator analyzers bundled with RoselineMCP *and* whatever
analyzer assemblies the target project itself references. A referenced
analyzer is arbitrary .NET code executed in-process at analysis time — an
untrusted repository can therefore run code through its analyzer references
even before any build target fires. Setting `RoselineMCP:RunAnalyzers` to
`false` disables the **diagnostic analyzer** pass (bundled and
project-referenced alike), reducing the diagnostics tools to compiler-only
diagnostics; MSBuild evaluation itself (above) still applies.

**`RunAnalyzers=false` does not stop source generators.** Generators are
shipped through the same `AnalyzerReferences` as analyzers and are equally
arbitrary in-process .NET code, but they run as part of *building a
compilation* rather than as part of the diagnostics pass — so the switch does
not reach them. Any tool that needs semantic information builds a compilation,
which means generators from the target repository execute on:

- **every navigation tool** (`SearchSymbols`, `GetSymbolInfo`, `FindReferences`,
  `FindImplementations`, `GetCallGraph`, `GetTypeHierarchy`,
  `GetSymbolAtPosition`), via `SymbolResolver`;
- `ApplyFixes`, via `CodeFixService`;
- `AnalyzeSolution`, via `SolutionAnalyzerService`.

Suppressing them is not offered, because it would not be honest: stripping a
project's `AnalyzerReferences` before compiling removes the generated types
along with the generators, and every symbol that resolves through generated
code would then be reported as a compile error. Semantic analysis of a modern
.NET project requires running its generators.

(The loader does remove one narrow class of analyzer reference — the ones whose
assembly is **not on disk**, which Roslyn's project-state checksum refuses and
which therefore aborted every relationship query and rename, issue #242. Those
carry no analyzers and no generators, so removing them executes no less code
and loses no generated type; it is not a suppression mechanism and cannot be
used as one. The removed paths are named in `analyzerLoad` as `unresolved`.)

`RunAnalyzers=false` therefore **narrows** the code-execution surface of an
untrusted repository; it does not close it. MSBuild evaluation and source
generators both remain. Isolation — not the switch — is the mitigation.

**Code-fix providers are loaded from the project's `AnalyzerReferences` too —
by decision, not by accident.** `ListDiagnostics` (for `suggestedFixableIds`)
and `ApplyFixes` (to fix) look up providers in the Roslyn built-ins and the
bundled Roslynator catalog first, then in the assemblies the target project
itself references. This adds **no assembly to the process that the analyzer
pass does not already load and execute**: each reference's assembly is
obtained through that reference's own `IAnalyzerAssemblyLoader` — the loader
Roslyn used to run its analyzers — and what the overlay adds is the
instantiation of additional *types* (`CodeFixProvider` subclasses) from
assemblies already resident. Like analyzers, a provider is arbitrary in-process
.NET code; unlike analyzers, it runs only when `ApplyFixes` is asked to fix an
ID it serves (instantiation to read `FixableDiagnosticIds` happens on the
first lookup). `RunAnalyzers=false` does **not** govern this lookup: it switches
off the *diagnostic* pass, and with no analyzer diagnostics there is nothing
for a project-referenced fixer to fix — but `suggestedFixableIds` still lists
what it could fix, and the lookup still instantiates the provider types. The
mitigation is the same one: isolation for untrusted repositories.

**What could not be loaded is reported, never silent.** Roslyn signals an
analyzer reference it cannot load — an assembly built against a newer
`Microsoft.CodeAnalysis` than the server's, a corrupt file — by returning zero
analyzers and raising `AnalyzerLoadFailed`, not by throwing. The diagnostics
responses carry an `analyzerLoad` block naming every reference that
failed to load, with Roslyn's reason (references that merely carry no C# analyzer are counted, not named).
A reference whose code-fix providers fail to load is reported there too (`fixer-load-failure`), not only logged. That matters for security reviews
as much as for correctness: a diagnostics run whose coverage silently shrank by
an entire analyzer family (the SDK's `CA*` rules, say) looked exactly like a
clean run.

**`previewOnly: false` is the caller's consent; the server asks no human.** The
three write tools (`ApplyFixes`, `EditMember`, `RenameSymbol`) write nothing
unless the caller passes `previewOnly: false`. When it does, the write goes
ahead if it compiles and its target is unambiguous (below) — the server sends no
confirmation prompt of its own. Human approval belongs to the MCP client: all
three tools advertise `destructiveHint: true`, so require approval for them in
the client's tool permissions if you want to review each call. Earlier versions
elicited a confirmation; the `RoselineMCP:ConfirmDestructiveWrites` and
`ConfirmDestructiveWritesTimeout` settings that governed it no longer exist and
are ignored if still set.

**One pre-write refusal is unconditional: a `project` that does not name a
checkout, in a repository with linked worktrees.** Auto-discovery is anchored to the *server process's*
working directory, fixed at spawn. When several checkouts of one repository are
in play — sibling git worktrees, the shape an agent fleet produces, where one
server process serves callers working in different trees — they hold the same
projects at the same relative paths, so an omitted `project` resolves a real,
plausible target in whichever checkout the *server* was started in. For a read
that is wrong information, disclosed after the fact by `resolvedPath`. For a
write it is a file changed in a tree nobody named, disclosed only in the
response to the call that already changed it. So `ApplyFixes`, `EditMember` and
`RenameSymbol` called with `previewOnly: false` and a `project` that is not an
absolute path — omitted, blank, relative, a bare project name, a relative
`.sln` — are refused (`ValidationError`, nothing written) when
the resolved checkout carries linked-worktree metadata — a `.git` *file* (a
linked worktree, or a submodule checkout) or a `.git` directory whose
`worktrees/` has entries. The check reads that metadata directly and never
spawns `git`, so a stale entry left by a hand-deleted worktree (cleared by
`git worktree prune`) can over-refuse; that costs one absolute `project`, while
the miss it replaces costs a file. It consults no configuration, `previewOnly`
previews are untouched, reads are untouched, and an **absolute** `project` is
never refused — that being the one spelling which names a checkout. A relative
path, a bare project name and a relative `.sln` all resolve against the server's
own working directory, so they land in exactly the tree an omitted `project`
would have, and are refused on the same terms; the predicate is
`Path.IsPathFullyQualified`, so Windows' root-relative `\src\App.csproj` and
drive-relative `C:App.csproj` are refused too. An operator running one server
against several checkouts no longer has to *require* absolute paths for writes —
the server enforces them in any checkout carrying linked-worktree metadata. Two
plain clones side by side carry none, so there the rule is still the operator's
to impose.

**`ApplyFixes` writes one project, whatever its target.** Given a `.sln`, the
service collects and writes the anchor project's documents alone (a
`FixAllProvider` is third-party code, so the collector is filtered rather than
trusted), and the response names the skipped projects in `notes[]` on every
call. The one write that reaches past the anchor is a linked file
(`<Compile Include="..\Shared\Config.cs" Link="Config.cs"/>`): it is the
anchor's own document, but one file on disk, so the response says which other
projects compile it. `EditMember` rewrites exactly one file, which can belong to
a sibling project of the one named; `RenameSymbol` can rewrite files across every
project in the solution.

**Recommendations for operators:**

- **This is the primary mitigation, not a fallback:** only point RoselineMCP at
  repositories and branches you trust, or run it in an isolated/ephemeral
  environment (container, VM, CI sandbox) when analyzing third-party code. No
  configuration switch substitutes for it — `RunAnalyzers=false` narrows the
  surface but leaves MSBuild evaluation and source generators running.
- Review project files before analysis when working with untrusted input —
  including their `AnalyzerReferences`, which carry analyzers, generators and
  code-fix providers alike.
- Treat the `pathOrGit`/`branch` parameters of `AnalyzeSolution` as a code
  execution surface, not just a data source, when reasoning about threat
  models.
- If a human should review writes, require approval for `apply_fixes`,
  `edit_member` and `rename_symbol` in the MCP client's tool permissions.

If you find a way to escalate this into a more severe issue (e.g. bypassing
intended read-only guarantees for the *output* of analysis, or path
traversal outside the designated workspace), please report it as described
above.

## Compile Verification and the Write Gate

Since 3.0.0 the three write tools (`apply_fixes`, `edit_member`, `rename_symbol`) compile the
candidate change **in memory** before anything reaches disk, and refuse it when it introduces
compiler errors. Two things follow that matter for a threat model.

**What it guarantees, stated narrowly.** *The verified change set compiles, and no refused edit is
ever written.* It is **not** "the working tree always compiles after any outcome". Both multi-file
writers apply changes file by file, so a cancellation or I/O failure partway through a twelve-file
rename leaves some files written and some not — a state neither the baseline nor the candidate
describes. That boundary is covered by a test
(`CodeEditServiceTests.RenameSymbol_Multi_File_Write_Is_Not_Atomic`) rather than assumed away, and
it is not a defence you should build on.

**It is a correctness gate, not a security boundary.** `allowIntroducedErrors: true` waives it from
the tool call, so it constrains mistakes, not an adversarial caller. The guards that constrain a
caller are the explicit `previewOnly: false` opt-in and the worktree-ambiguity
refusal. `scopeComplete: false` in the verdict means the gate could not prove it saw every
dependent (a bare `.csproj` with no containing solution) — the write still proceeds, and the caller
is told the check was partial rather than handed a false green.

**`check_compilation` carries the same execution surface as every other semantic path.** It builds a
`Compilation`, so **source generators** referenced by the target project run, exactly as they do for
the navigation tools, `apply_fixes` and `analyze_solution` (see *Analyzer execution is code
execution* above). It does **not** run diagnostic analyzers — it is compiler-only — so it is a
strictly *narrower* surface than `list_diagnostics`, not a new one.

## Known Risk: The Compile Guard Endpoint

The compile guard (`RoselineMCP:Guard`, **off by default**) makes the server listen on a local
socket so the `roseline-mcp guard` hook client can ask it about a file. That is a new surface, and
it is the only one in RoselineMCP that accepts input from something other than its MCP client.

**What an attacker gets by reaching it.** One request carries one absolute file path, and the server
resolves the owning `.csproj`/`.sln` and loads it. Loading a project is a **design-time MSBuild
evaluation** — the same code-execution risk documented under *MSBuild Design-Time Evaluation* above,
and source generators referenced by that project run as part of building the compilation. So a local
process that can write to the socket can make this server evaluate build logic of its choosing,
anywhere on the filesystem the server user can read. The reply leaks compiler error text for that
solution.

**What constrains it.**

- **Off unless enabled.** With `Guard=false` nothing binds and no socket file is created. This is
  not a "refuses connections" state; there is nothing to connect to.
- **Local only.** A Unix domain socket, never a TCP port. Nothing is reachable off the machine.
- **Per-user, mode `0600`.** The derived path is `${TMPDIR}/rg-<user>.sock` and the file is chmod'ed
  owner-only immediately after bind, so another account on the same machine cannot open it. On
  Windows the socket file inherits the containing directory's ACL instead — the mode bit is a Unix
  mechanism and there is no equivalent applied there.
- **One shape of request.** A single JSON object with one string field. Anything else — malformed
  JSON, a missing field, a relative path — is answered with `{"silent": true}`.

**What does *not* constrain it.** There is no allow-list of roots: the guard will resolve any
absolute path whose directory tree contains a `.csproj`, exactly like `project` on every other tool
(*No dedicated path-traversal sanitization*, above). If you set `TMPDIR` to a shared directory, or
point `GuardEndpoint` at a world-writable path, you have removed the per-user isolation yourself.

**Recommendation.** Enable it on a workstation where you already trust the repositories you open.
Leave it off on multi-tenant or shared-account machines, and off wherever RoselineMCP analyses
untrusted code — there, the isolation advice in *MSBuild Design-Time Evaluation* is the mitigation,
and the guard widens what can trigger that evaluation.

## Known Risk: Git Clone SSRF Mitigation Is Not TOCTOU-Proof

When `AnalyzeSolution` is given an `http(s)://` `pathOrGit` URL, RoselineMCP
resolves the URL's host via DNS and rejects the request up front if any
resolved address is loopback, link-local (including the
`169.254.169.254` cloud metadata address), or in a private (RFC1918) range.
This blocks straightforward SSRF attempts against internal services.

This check is performed once, before the clone starts, and is **not**
immune to DNS-rebinding: the system `git` executable performs its own DNS
resolution when it actually connects, which happens moments later and can
return a different (internal) address than the one validated. Closing that
gap fully would require routing the clone through a connection pinned to
the validated address rather than shelling out to `git`, which is a larger
networking change than this mitigation covers. Operators analyzing
untrusted Git URLs should still apply the same isolation recommended above
for the MSBuild execution risk.
