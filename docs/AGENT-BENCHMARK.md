# End-to-end agent benchmark — does RoselineMCP save tokens *in practice*?

[`BENCHMARKS.md`](../BENCHMARKS.md) measures raw service latency, and the
[token-savings benchmark](../RoselineMCP.TokenBenchmark) measures a single number in isolation: the
tokens one tool call emits versus reading the corresponding file (a **median 85%** reduction per
task on this repo's own source; pooled, size-weighted: 93%). That's a *unit* measurement. It answers
"how compact is one tool response?" — not "does an AI agent, doing a real task end to end, actually
consume fewer tokens because RoselineMCP is installed?"

This document answers the end-to-end question with a controlled A/B test, and reports the result
honestly — including where the MCP does **not** help.

> **How to read the headline numbers.** The **~50%** end-to-end reduction below comes from the
> *forced-use* cell (`Read`/`Grep`/`Glob` removed), so it is a **ceiling**, not the expected
> everyday saving. In the realistic mode — the MCP merely available and the model self-directing
> (see the [follow-up](#follow-up--making-the-model-actually-use-the-tools)) — the measured saving
> on the same large-repo task is **~13%** (437k vs. 500k tokens, **n = 1**).

> **What this document does *not* show: that the compile-verified edit loop improves quality.** Every
> table above measures cost. The one experiment aimed at correctness
> ([the quality A/B](#does-the-compile-gate-change-quality-pre-registered-run-once-inconclusive),
> six sessions) was **inconclusive**: neither pre-registered axis improved, and the treatment arm's
> gate had no effect on any run, so it neither supports nor refutes the claim. Do not cite the token figures as
> evidence of a correctness benefit.

## Method

Each cell is one real Claude Code session (`claude -p`, Claude Sonnet), run on a **fresh git clone**
of the target repo, differing only in which tools are available:

- **Control** — vanilla Claude Code (`Read`/`Grep`/`Glob`), **no MCP servers**.
- **+MCP** — the same, plus RoselineMCP. In the *comprehension* rows the agent was **forced** to
  navigate through RoselineMCP (`Read`/`Grep`/`Glob` removed) so the tools are actually exercised;
  in the *greenfield/brownfield* rows the MCP was merely **available** (the realistic default).

Quality is an objective gate — `dotnet test` / injected acceptance tests / a graded structural
answer — not a subjective judgement. "Tokens" is total input tokens (regular + cache) from the
session's reported usage. Two further quantities are defined here because they are easy to
conflate — they are related but **not interchangeable**:

- **Turns** — assistant turns in the session: the agent-loop iterations (one model response each).
  This is the quantity per-session cost grows with, because every turn re-reads the context that
  carried over from the previous one.
- **Tool calls** — individual tool invocations. Several can occur in a single turn, so a session
  has at least as many turns as it has *sequential* round trips, but its tool-call count can exceed
  its turn count.

**n = 1 per cell**: treat single-digit-percent gaps as noise; the 2×
gap on the large repo is not noise.

## Results

Quality was **identical in every cell** — every run produced passing tests / the correct answer.
So RoselineMCP was never a *correctness* factor here; the only variable that moved is token cost.

| Scenario | Target files | Control (tokens / $) | +MCP (tokens / $) | Tool calls (MCP) | Turns | Token Δ |
|---|---|---|---|---|---|---|
| **Greenfield** — build a small library from a spec | brand new | 453,554 / $0.42 | 440,268 / $0.39 *(available)* | **0** | — | −3% (noise) |
| **Brownfield** — add a feature to a *small* solution | ~30-line | 691,499 / $0.61 | 457,918 / $0.46 *(available)* | **0** | — | −34%, but see below |
| **Comprehension** — map a *small* solution | ~30-line | 453,722 / $0.46 | 350,189 / $0.64 *(forced)* | **11** | — | −23% tok / +37% $ |
| **Comprehension** — map a *large* solution (RoselineMCP) | 700-line | 499,675 / $0.50 | **239,357 / $0.37** *(forced)* | **3** | — | **−52% tok / −27% $** |

*Turns (—): not recorded.* These four sessions are gone and their turn counts were never kept, so
the cell is empty rather than reconstructed. That gap is why the column now exists; see
[Why turns matter](#why-turns-matter-and-where-turn-control-does-not-belong) and
[Reproducing](#reproducing). A tool-call count of `0` still answers "was the MCP used at all?".

## What it means

1. **The benefit scales with file size — that is the whole story.** On large source files
   (RoselineMCP's own ~700-line services) navigating structurally instead of reading whole files
   **roughly halved** the tokens for the same correct answer, using 3 tool calls in total (the
   control's turn count was not recorded, so "fewer turns" is an unrecorded observation, not a
   measurement) — under forced use, i.e. the ceiling. This is where the unit benchmark's per-call savings
   (85% median) convert into real end-to-end savings. On tiny files it is
   **break-even to slightly worse** — reading a 30-line file is already cheap, so the fixed cost of
   the MCP's tool schemas plus per-call round-trips cancels the saving.

2. **The model does not reach for the MCP on its own** on small/simple work. In the greenfield and
   brownfield rows the MCP was installed *and* the system prompt nudged the agent to prefer it — yet
   it made **zero** RoselineMCP calls and used `Read`. (The brownfield −34% was therefore run-to-run
   variance between two `Read`-based runs, **not** the MCP.) The tools were only exercised when
   `Read`/`Grep` were removed. **An MCP that isn't invoked delivers nothing.**

3. **Greenfield sees no effect**, as expected — fresh code has no existing structure to navigate.

## Takeaways

RoselineMCP is a **large-codebase navigation tool**. Used against big files it delivers a real,
measured ~50% end-to-end token reduction at equal quality **when forced to navigate through the
tools** — that is the ceiling; realistic self-directed use lands at ~13% (n = 1, see the follow-up
below). On small repos it is roughly break-even; for greenfield work it is irrelevant. The
highest-leverage improvement is **adoption** — making the
tool descriptions actively steer the model to prefer structural navigation over reading large files,
so the win materialises in normal use rather than only when the agent is forced.

## Why turns matter, and where turn control does not belong

Cost is not only a function of how big each tool response is. *"More with Less: An Empirical Study
of Turn-Control Strategies for Efficient Coding Agents"* (Gao & Peng, ICSE 2026,
[arXiv:2510.16786](https://arxiv.org/abs/2510.16786)) reports, on SWE-bench across three frontier
models — **these are that paper's findings, not RoselineMCP measurements**:

- agent cost grows **quadratically with the number of turns**, because context carries over from
  turn to turn, and controlling the *total* number of turns is under-explored;
- a **fixed** turn cap at the 75th percentile of the unconstrained baseline cuts cost by
  **24%–68%** with minimal impact on resolution rate;
- a **dynamic** strategy (extensions granted on request) does a further **12%–24%** better than the
  fixed cap.

One hint inside this document is worth testing, as a **hypothesis at n = 1, not a finding**: the
11-call comprehension cell is the only `+MCP` cell where dollars rose (+37%) while tokens fell
(−23%), which is the shape a spend-follows-round-trips model predicts — but the 11-call and 3-call
cells are different repos and different tasks, so they are confounded, and one run per cell cannot
separate a structural effect from a lucky run.

**Scope boundary: RoselineMCP will not implement turn control.** The server is called by the
client's loop; it does not call, cannot see the loop, and cannot cap, budget or extend it. The
paper's better (dynamic) strategy needs the agent to be able to request an extension, which
requires sitting inside the loop. The lever RoselineMCP *does* own is the tool surface: it decides
how many round trips a unit of understanding costs. The repo has pulled it once — making `project`
optional took the same task from **8 calls / 594k tokens to 3 calls / 437k tokens** (see the
[follow-up table](#follow-up--making-the-model-actually-use-the-tools)).

## Follow-up — making the model actually use the tools

The finding above (the model won't call the MCP by default) turned out to be fixable in-product.
Three levers, each tested on the large-repo comprehension task in **plain mode** — the MCP available,
**no external nudge**, so it reflects real product behavior:

| Build | roseline tool calls (unprompted) | failed on `project` | Read | Tokens |
|---|---|---|---|---|
| Baseline — neutral descriptions, no server instructions | **0** | — | many | — |
| + server `instructions` + decision-rule descriptions | 8 | **4** | 0 | 594k |
| + optional `project` / `.sln` path accepted | **3** | **0** | 0 | **437k** |

Reading the arc: an MCP that is merely *installed* is invisible — the model reaches for `Read`. What
flips it:

1. **Server-level `instructions`** stating a decision policy ("prefer these tools over reading whole
   files, especially on large ones") — the single biggest lever; the client injects it every session.
2. **Descriptions written as decision rules** ("prefer over Read/Grep to answer 'where is this
   used'"), not feature lists.
3. **Low-friction arguments.** With the tools adopted but `project` *required*, the model wasted 4
   calls guessing it (it naturally tried the `.sln` path, which used to fail) and burned more tokens
   than reading. Making `project` optional (auto-discovered) and accepting a `.sln` path collapsed it
   to 3 clean calls that now beat vanilla `Read` (437k vs 500k, **~13%**, n = 1) — all self-directed.

Even so, self-directed use (437k) doesn't reach the *forced-minimal* path (239k, the ~50% ceiling):
fixed tool-schema/instruction overhead plus a little extra exploration remain, so ~13% is the
realistic figure today. The tools are a large-codebase win; the steering is what makes the model
take it.

### A fourth lever — skip the tool-search round trip (n = 5 per arm)

Claude Code defers MCP tools: the model sees their names, and pays a `ToolSearch` turn before the
first call. Re-measured on Sonnet 5.5, same repo, a read-only "which methods call
`IProjectLoader.LoadAsync`" task, the MCP merely available, counting sessions whose **first** tool
call was a RoselineMCP tool:

| Tools | First call is RoselineMCP |
|---|---|
| Deferred (default) | 4 of 8 |
| `"alwaysLoad": true` in the client's server entry | 10 of 10 |
| `_meta["anthropic/alwaysLoad"]` set by the server on four tools, no client config | 5 of 5 |

The server now sets it on the four navigation entry points. This measures *adoption only*: on this
grep-friendly task every arm gave the same correct answer and plain `grep` stayed cheaper (about
70k input tokens against about 110k), so being called is necessary, not sufficient.

### What the tool returns decides the bill (seven tasks, n = 3)

Once the tools are called, cost is turns × context. Seven read-only tasks on this repo, each with a
ground-truth answer graded by set equality, Sonnet 5.5, MCP merely available. Mean input tokens
(regular + cache) per session. Five tasks were used to iterate; two were held out.

| Task | `grep` only | before | after |
|---|--:|--:|--:|
| d1 — callers of `IProjectLoader.LoadAsync` | 75,160 | 89,578 | **49,543** |
| d2 — methods declared in `ProjectLoader.cs` | 69,704 | 58,500 ¹ | 58,258 ² |
| d3 — each interface in `Interfaces/` → implementing classes | 85,581 | 86,697 ³ | **50,088** |
| d4 — exception types thrown by one method body | 70,245 | 48,389 | 48,791 |
| d5 — direct callees of one method | 81,921 | 69,160 | **47,431** |
| t1 — callers of `SymbolResolver.ResolveOrThrowAsync` (held out) | 61,486 | 73,596 | **48,117** |
| t2 — exception types thrown by another method body (held out) | 63,372 | 47,256 | 47,954 |

"Before" is 4.3.1 plus the dedup and always-load fixes; for d3–d5 it also includes `member`/`path`,
which those tasks do not exercise. ¹ n = 14. ² n = 3, one session re-read the file with `sed`; over
13 sessions with the completeness flag the rate is 1 in 13 against 5 in 14 before. ³ One of the 3
"before" sessions — which grepped rather than call a tool — missed a nested private class. Every
other session in the table answered correctly, including all "after" sessions.

Every change that moved a number removed a **turn**, and each for the same reason — the result made
the agent go back for something:

1. **`find_references` names the enclosing `Type.Member` of each row.** "Which methods call X"
   needed a second call to turn lines into methods (d1, t1: 3 turns → 2).
2. **`find_references` takes a `path` prefix.** The agent passed `path: "RoselineMCP/"` unprompted;
   test and benchmark rows were never serialized (15k → 5k characters).
3. **`search_symbols` takes `implementations: true`.** Mapping sixteen interfaces to implementers
   was sixteen `find_implementations` calls, so the agent grepped instead. Returning names alone
   still cost a follow-up call to check each implementer's kind and project (75.6k); with `kind` and
   `file` per implementer it is one call (d3).
4. **`truncated` is always stated, `false` included.** An omitted flag reads as *unknown*. On
   `get_call_graph` the agent re-read the method to check the callee list was whole (d5: 8 of 9
   sessions, then 1 of 9 once the flag and the coverage of "callees" were stated); on a file
   outline it re-read the end of the file (d2). The call graph also stopped marking every
   depth-limit node `truncated: true`, and now sets the top-level flag when `max` cuts the walk —
   previously a silent truncation.

How the cause of (4) was found is worth keeping: asking the agent to explain itself *in the task
prompt* changed its behaviour (one call, three sessions of three). **Resuming the finished session**
and asking afterwards did not, and it named the missing guarantee.

What did *not* help: dropping `outputSchema` (Claude Code does not forward it — 23,160 first-turn
tokens either way); putting the root method's signature and location in the call-graph response,
advertised or not (the second call was never about identity). The fixed cost of the MCP is about
3.5k tokens per turn (19.7k without it), of which about 2.4k is the four always-loaded schemas.

Limits: one solution of three projects, one model, tasks written by the author of the changes,
n = 3 per cell unless noted. t1 was also used as the held-out check of an earlier round, so only t2
is a strictly fresh task — and t2 exercises none of the new code.

### A second batch: the first five tasks had stopped discriminating (eleven more tasks)

After the round above, all five iteration tasks sat at one tool call — about 48k, the floor for a
two-turn session. Seven new tasks covering other questions showed the MCP *above* plain `grep`
again (86.6k against 74.5k), so the work continued on those. Same protocol; "before" is the state
at the end of the previous section. e1–e6 and f1 were used to iterate, g1–g4 were held out.

| Task | `grep` only | before | after |
|---|--:|--:|--:|
| e1 — each interface method → the tool class calling it | 74,163 | 100,691 | **49,317** |
| e2 — types implementing `IDisposable` | 84,765 | 128,438 | **55,448** |
| e3 — interface types a constructor takes | 60,896 | 87,037 | **49,042** |
| e4 — test files a rename of an interface method would touch | 54,565 | 66,034 | **51,509** |
| e5 — test methods referencing a class | 86,728 | 48,662 | 49,288 |
| e6 — public/internal methods of a static class unused elsewhere | 85,700 | 88,677 | **58,229** |
| f1 — apply a rename across the solution (8 files) | 70,491 | 115,702 ¹ | **82,111** |
| g1 — types deriving from `DiagnosticAnalyzer` (held out) | 70,915 | 107,366 | **48,418** |
| g2 — interface types another constructor takes (held out) | 60,602 | 56,598 | **48,802** |
| g3 — main-project files a rename would touch (held out) | 40,586 | 52,546 | 55,294 |
| g4 — apply another rename (5 files) (held out) | 73,431 ² | 104,407 | **75,884** |

n = 3 per cell ("before" and `grep` on e1–e6: n = 2). All answers correct. ¹ With
`ConfirmDestructiveWrites=false`, the documented setting for a host with no human: headless
`claude -p` declines the write confirmation, and without the switch two sessions of three applied
nothing and the third redid the rename by hand (286k). ² The three `grep` sessions also edited
`CLAUDE.md`, which names the method in prose — arguably the better answer; `rename_symbol` reports
C# lines only. The d1–d5 tasks replayed on the final code: 49.6k mean, 15 of 15 single call.

What moved the numbers, by class:

1. **A call that names one thing must not fail.** `System.IDisposable` was "ambiguous" with itself
   (one symbol per `System.Runtime` version in a multi-targeted solution); `CodeFixService` was
   ambiguous with a test-base property of the same name (now: a bare name shared by one type and
   its namesake members is the type); a folder passed as `file` was "not found" (now a search
   scope). Each cost one turn, about 24k tokens.
2. **The always-loaded tool has to carry the answer.** `find_implementations` is deferred by Claude
   Code, so "who implements `IDisposable`" went to `search_symbols('*')` and then `grep`.
   `search_symbols{derivedFrom}` answers it in one call (e2, g1). `find_implementations` itself
   returned 756 implementers for that interface, 748 of them from referenced assemblies; it is now
   in-source only.
3. **A type's answer is its members.** `get_symbol_info` on a class returned either its whole
   source (840 lines) or no member at all. It now lists `members[]` and withholds the source of a
   type over 80 lines (e3, g2).
4. **One call per member is a fan-out the agent will not pay.** `find_references{members:true}`
   covers every member of a type, each row naming its `target`, with a per-member summary
   (signature, `references`, `fromOtherTypes`). With row data but no summary the agent still made a
   second call for each member's accessibility (e6: 91.5k, then 58.2k).
5. **Receipts for what a search or a write does not cover.** After a complete `find_references`
   the agent grepped for string mentions, and once those were reported, for the classes
   implementing the interface: `textMentions` and `implementations` together stop it (e4: 11 of 11
   single call; with `implementations` alone 4 of 9). After an applied, compile-verified
   `rename_symbol` it grepped for the old name: `oldNameMentions` stops it — but only once each
   entry carried the line's text (bare `file:line`: 1 of 3; with text: 7 of 7).

Two things to take from the method rather than the result. The after-the-fact question has to be
**asked again after each fix**: the first answer named strings, the second implementers, and a
receipt for one alone looked useless. And **every task has to be replayed after a description
changes**: adding one parameter description made the agent pass a folder to an unrelated parameter
(d3: 50k → 75k until folders were accepted), and shortening a description to fit the 165-word
contract brought the string doubt back.

Not replicated: g3. The held-out rename-impact task was already one call in two sessions of three
before the change and costs slightly more after it (the response is larger); `grep` is cheapest
there. What stays expensive: any task needing a deferred tool pays a `ToolSearch` turn (f1, g4).

Limits, as before: one solution, one model, author-written tasks, n = 3. The held-out tasks were
run once on the penultimate commit (60.1k) and once more on the final one (57.1k, reported above);
the last change was made after seeing the first run.

### Is it called every time? (seventeen tasks; the previous ones had stopped asking)

Every task above is phrased as a navigation question, and on those the tools were already called.
Eleven tasks phrased the way work actually arrives showed something else: on the code merged at the
end of the previous section, RoselineMCP was called in **18 of 33** sessions, and only 11 answered
without also running `grep`, `Read` or `Edit` on C#. A session is counted *pure* when RoselineMCP was
called, no such fallback ran, and the answer is right. r1–r11 were used to iterate, s1–s6 held out;
Sonnet 5.5, n = 3, MCP merely available.

| Task | before | after | after + `steer` hook |
|---|--:|--:|--:|
| r1 — a question anchored on a file path | 2/3 | 3/3 | 3/3 |
| r2 — where an exception is thrown (asked in French) | 0/3 | 3/3 | 3/3 |
| r3 — a stack frame, `File.cs:line 203` | 0/3 | 3/3 | 3/3 |
| r4 — the namespace of a class | 3/3 | 3/3 | 3/3 |
| r5 — a concept, the name unknown | 0/3 | 3/3 | 3/3 |
| r6 — who reads a configuration key (a string) | 0/3 | 3/3 ¹ | 3/3 |
| r7 — which files use a class | 0/3 | 3/3 | 3/3 |
| r8 — does the project compile | 3/3 | 3/3 | 3/3 |
| r9 — change one line in a method | 0/3 | 3/3 ¹ | 3/3 |
| r10 — add a method to a class and its interface | 0/3 | 3/3 | 3/3 |
| r11 — the interfaces a class implements | 3/3 | 3/3 | 3/3 |
| **dev: pure / called / mean tokens** | **11/33 · 18/33 · 74.9k** | **33/33 · 33/33 · 66.1k** | **33/33 · 33/33 · 61.4k** |
| s1–s6 (held out): pure / called / tokens | 1/18 · 2/18 · 70.6k | 14/18 · 18/18 · 61.2k | 18/18 ² · 18/18 · 64.1k |
| Haiku 5.5 on r1–r11 (n = 2): pure / called | 14/22 · 19/22 | 21/22 ³ · 22/22 | 22/22 · 22/22 |

All answers right except where noted. ¹ The last full run; across the three full runs of the final
instructions the rate was 30, 30 and 33 of 33 — r6 and r9 are where the misses fall. ² By calls that
*ran*: the hook denied 4 attempts. Three of these 18 answers were **wrong** on the first run — see
below. ³ The one miss answered with the fully-qualified name.

What moved it, in order of effect:

1. **A rule, not a preference.** Asked afterwards why they had grepped, sessions answered "habit" and
   added that no description needed to change. The first half was right. The instructions said
   *prefer these tools*; they now say *never start with grep or Read on a `.cs` file*, with one line
   per situation that triggers the habit (a known name, a word, a file:line, a body to read, a
   compile check, an edit). Five task classes went from 0/3 to 3/3 on that change alone.
2. **The three questions no tool answered.** A stack frame: `get_symbol_at_position` on a statement
   line returns a local variable, where the frame asks which member the line is in and what it
   calls — `search_symbols{file:'File.cs:203'}` now returns both (r3: 74–101k tokens down to 48k).
   A string: a configuration key is not a symbol — `search_symbols{text}` searches literals and
   comments. An edit: the instructions named `edit_member` without saying Claude Code defers it, and
   a loaded `Edit` beat a tool that needed a `ToolSearch` first; saying so was enough (r10).
3. **A new capability needs its coverage stated in the schema.** With `text` search available, two
   sessions of three still fired a `grep` *in the same turn*, before seeing a row. One sentence in
   the parameter description — it scans every `.cs` file and finds what grep finds — took it to 5/5.
4. **The hook, for the remainder.** What survives every wording is that same-turn hedge.
   `roseline-mcp steer` is a `PreToolUse` hook that denies it before it runs. With it, no raw-text
   dig into C# executed in any of 73 sessions.

**The hook has a cost, and the held-out set is what showed it.** On s3 — files mentioning an MSBuild
property name — the text search missed a mention inside a `///` documentation comment. Without the
hook the agent's hedge `grep` had been silently correcting it; with the hook the `grep` was denied
and all three answers were wrong. Documentation comments are now searched (and `find_references`'
`textMentions` with them), and s3 re-run is 3/3. The class remains: *"only RoselineMCP" turns every
coverage gap into a wrong answer instead of a slower one.* That is the argument for leaving the hook
opt-in.

Replaying the earlier tasks after rewriting the instructions caught, once more, a regression the new
tasks could not see: the rewrite had dropped the routes for "every member of a type" and "the
implementers of several interfaces" (e1 and e6 back to two calls, one d3 session back to `grep`).
With them restored, the twelve earlier tasks are at 54.1k mean, every session a single tool call
after any `ToolSearch`.

Limits: one solution, tasks and grading by the author, n = 3 (n = 2 on Haiku); the held-out tasks
were run once, then s3 a second time after its fix. Two "wrong" marks in these runs were a stray
line of prose around a correct answer; they are counted as right above. Hosts other than Claude Code
were not measured: the instructions travel with the server, the hook does not. And "called every
time" is a statement about these seventeen task shapes, not a proof.

## Does the compile gate change *quality*? (pre-registered; run once, inconclusive)

Everything above measures cost. The line that matters most in it is this one: **quality was
identical in every cell.** RoselineMCP has never been a correctness factor, only a cost one — which
is a ceiling, not a plateau, and it is the ceiling the compile-verified edit loop (#133) exists to
break.

This section was written **before the experiment ran**, so the criterion cannot be chosen after
seeing the data. It records what would count as the bet paying off, and what would count as it
failing. The criterion, task and `n` below are exactly as written before the run; the
[Results](#quality-ab-results) section records what happened, including that the treatment arm did not
exercise the mechanism.

> **Status: run once (6 sessions, 2026-10-09), inconclusive.** Neither axis improved, but no guard output
> reached the agent in any of the 3 treatment runs, so this measures nothing about the gate. Read
> [Results](#quality-ab-results) before citing it — in either direction.

> **Update (compile guard, #168) — this changes what the treatment arm *is*, not what counts as
> success.** As written below, the treatment assumes the agent routes its writes through
> RoselineMCP's write tools, since that is the only place the gate used to fire. This document's own
> central finding says that assumption does not hold: *"An MCP that isn't invoked delivers nothing"*
> — with the server merely available the agent made **0** RoselineMCP calls and used `Read`. Write-tool
> adoption has never been measured, but it runs on the same mechanism. So the treatment arm risked
> measuring a gate that mostly never fired.
>
> The compile guard (`RoselineMCP:Guard=true`, plus the `PostToolUse` hook) applies the verdict after
> **every** file write regardless of which tool made it, which is what lets the treatment arm be run
> in realistic mode rather than a forced one. Two consequences for whoever runs this:
>
> - **Enable the guard in the treatment arm and leave it off in the control.** That keeps the single
>   variable "does the agent get told", which is what the criterion above is about.
> - **The guard reports, it does not block.** `PostToolUse` carries no blocking decision, so the
>   mechanism under test is feedback-in-the-same-turn, not prevention. The named risk below — that a
>   gate can *raise* turns-to-green by interrupting a state the agent would have repaired on its own —
>   applies unchanged, and arguably more sharply, since the guard fires more often than the write gate
>   ever did.
>
> **The falsification criterion above is untouched, deliberately.** It was written before the data
> and it stays that way; nothing here relaxes it, and nothing here is a result.

### Falsification criterion — written first

The bet is that refusing writes which introduce compiler errors makes an agent *finish in a working
state more often*, not merely more cheaply.

**The bet pays off only if the treatment improves at least one of:**

1. **Broken final states** — runs whose final tree does not compile. Treatment < control.
2. **Turns to green** — assistant turns from the first edit until the tree compiles again.
   Treatment < control.

**The bet has failed if neither moves.** In that case this document says so plainly, in the same
words it uses here, and the feature is a cost/ergonomics change rather than a correctness one. A
token saving alone does **not** rescue it: cost is what the rest of this document already measures,
and if that is all that moves, the honest conclusion is that the gate did not change quality.

An outcome worth naming in advance because it is neither of the above: the gate could *raise* turns
to green by refusing an intermediate state the agent would have repaired on its own two turns later.
That would be a real cost, and it must be reported as one rather than folded into "no effect".

### The task

**A public signature change consumed by another project**, on a **multi-project** fixture.

Both halves of that are load-bearing:

- *Public signature change*, because that is the edit whose breakage an agent cannot see from the
  file it is editing — exactly what a file-scoped or project-scoped check misses.
- *Multi-project*, because on a single-project repo the gate has nothing to catch: the compiler
  error appears in the same project the agent just edited and the very next build would show it.
  Measuring there would be measuring the gate where it cannot fail, which is how a feature gets a
  flattering number that means nothing.

The fixture must therefore have a consumer project that the agent is *not* asked to touch, so
forgetting it is a realistic failure rather than a contrived one.

### Protocol

- **n ≥ 3 per cell.** The existing tables in this document are n = 1 and say so; a quality claim
  cannot rest on that, because the outcome is a small integer count and a single run cannot
  distinguish 0 from 1 broken states.
- **Control** — RoselineMCP available, compile gate **off**
  (`ROSELINE_RoselineMCP__ConfirmDestructiveWrites=false` and `allowIntroducedErrors: true`), so the
  only variable is the gate itself and not the presence of the tools.
- **Treatment** — the same, gate on (the shipped default).
- **Record per run:** does the final state compile (objective, `dotnet build`); turns to green;
  count of intermediate states that did not compile; total tokens.

Recording tokens too keeps the result honest in both directions: a quality win bought with a large
token regression is a trade-off to state, not a victory to announce.

### Quality A/B results

Six `claude -p` sessions (Claude Sonnet, `claude-sonnet-5-5`), run 2026-10-09, one per row, **none
re-run, none dropped**. Build under test: a `dev`-based worktree build carrying #145 and #168
(`3.1.2-alpha.0.10`). Fixture and harness are committed under
[`RoselineMCP.Benchmarks/Fixtures/QualityAb/`](../RoselineMCP.Benchmarks/Fixtures/QualityAb)
(`make-fixture.sh`, `prompt.txt`, `run-cell.sh`, `snap.sh`, `prime.sh`, `analyze.py`).

| Run | Final tree compiles | Broken intermediate states | Turns to green | Turns | Tool calls | Tokens | $ |
|---|---|--:|--:|--:|---|--:|--:|
| control 1 | yes | 0 | 0 | 6 | Bash 4, find_references 1, ToolSearch 1 | 124,366 | 0.0696 |
| control 2 | yes | 1 | 0 | 5 | Bash 4, find_references 1, edit_member 1, ToolSearch 1 | 103,872 | 0.0670 |
| control 3 | yes | 1 | 0 | 5 | Bash 4, find_references 1, edit_member 1, ToolSearch 1 | 104,621 | 0.0702 |
| treatment 1 | yes | 0 | 0 | 5 | Bash 4 | 94,389 | 0.0498 |
| treatment 2 | yes | 1 | 1 | 5 | Bash 4 | 93,713 | 0.0479 |
| treatment 3 | yes | 0 | 0 | 5 | Bash 4 | 96,223 | 0.0578 |

Total cost of the six sessions: **$0.3623**. "Turns" is the distinct-assistant-message count (the
method above); tokens are input + cache-creation + cache-read + output from the result event.
"Broken intermediate states" counts distinct snapshot trees, taken after every `Edit`, `Write`,
`MultiEdit`, `Bash` or RoselineMCP call, whose `dotnet build` failed. "Turns to green" is measured
from the first such tree to the first later one that builds; `0` means broken and repaired inside one
turn (or never broken). Both are bounded by that observer: a break repaired *within* one tool call
(for instance one `sed` over three files) is invisible to it.

**Verdict against the pre-registered criterion, which was not changed.**

- **Axis 1, broken final states:** 0 of 3 versus 0 of 3. A tie at zero, so, as pre-registered, this
  axis is uninformative rather than passed.
- **Axis 2, turns to green:** treatment 0, 1, 0 versus control 0, 0, 0. Treatment is **not** lower, so
  the axis did not move in the direction the bet needs.
- Neither axis improved. The criterion as written says "the bet has failed if neither moves"; read literally, that is the outcome here. This document declines to draw that conclusion, for the reason below: the treatment never exercised the gate, so "neither moved" is the absence of a test, not a test with a null answer. The
  third pre-registered outcome (the gate raising turns to green) shows up as treatment 2 (1 turn
  against 0), but it cannot be attributed to the gate, see below.

**This run does not test the gate, and should not be cited as evidence about it.** The treatment arm
is only a treatment if the mechanism fires, and the sanity check the protocol calls for failed:

1. **No guard output reached the agent in any treatment run** (inferred from the transcripts: no hook feedback, and the agents' only write channel was `Bash`). All three agents edited with `Bash` (`sed -i`,
   `cat > file <<EOF`) and never used `Edit`, `Write` or a RoselineMCP write tool. The guard hook
   receives no `file_path` for a `Bash` call and stays silent by contract, so it never judged a single
   write. The #168 note above, that the guard applies "regardless of which tool made the write", holds
   for the file-writing tools and not for shell writes (that note is left as written above). In none of the three runs did the guard output
   reach the agent. The one intermediate break in treatment 2 (consumers updated before `Core`) was
   therefore the agent's own ordering, not something the gate caused or prevented.
2. **The control arm is not a clean control.** Waiving the gate required telling the agent to pass
   `allowIntroducedErrors: true` on RoselineMCP write calls, which was done with an
   `--append-system-prompt` line in the control arm only (the user prompt is byte-identical). That
   line also made the control agents reach for RoselineMCP (3 of 3 used `find_references`, 2 of 3
   `edit_member`) while the treatment agents used none. The two intermediate breaks in the control
   arm are `edit_member` writes with the gate waived, which is the control behaving as designed.
3. **The fixture lets the agent avoid the failure.** `OrderPricing.ComputeTotal` has three call sites,
   all visible to one `grep`. Every run found them first and fixed them in one or two shell commands,
   so there was little room for a break to be left behind. All six final trees compile, which is a
   ceiling effect, not evidence that the gate is unnecessary.

Two setup facts found while building the harness, relevant to anyone re-running it. They are product
behaviour, not part of this measurement, and are filed (#266) rather than fixed here:

- **The guard is silent on the first write it sees for a solution** (it takes its baseline from disk
  after that write), which is by design, and, separately, **a verify that is the first to read the
  baseline's file-backed documents reads the already-edited file as the "before" state**. Measured on
  an in-project `return "x";`: `introduced = 0`, `preexisting = 1`, silent, even though
  `check_compilation` reports the error. The harness therefore primes the guard (`prime.sh`: one call
  to establish the baseline, one whitespace-only touch to materialise the documents, touch undone)
  before the agent's first prompt. **Update: #266 is fixed** — the guard now pins the baseline text at
  establishment, so the priming is no longer required for the guard to report the first edit (the
  paragraph above is the record of the run as measured). Note also that the `PostToolUse` matcher
  does not cover shell writes (`Bash` carries no `file_path`), so `sed`/heredoc edits never reach the
  guard. With the priming the guard reports the fixture's `Core` signature
  change as three `CS7036` errors in `Consumer`. Without it, treatment would have been silent even for
  an agent that used `Edit`.
- Priming is an intervention the treatment arm gets and a real user does not; it favours the gate, and
  no guard report ever reached the agent.

**What a conclusive run needs** (a new pre-registration, not an amendment of this one): a treatment
that actually routes the agent's writes through something the gate covers (the forced mode used
elsewhere in this document, or a fixture where shell edits are impractical), a control that differs
from it in the gate alone, and a task with enough call sites that leaving one behind is a realistic
failure. Until then the 3.0.0 correctness claim stays **unevidenced**: this run neither supports nor
refutes it.

## Reproducing

Drive two `claude -p` sessions over the same prompt and a fresh clone, toggling the MCP with
`--mcp-config`/`--strict-mcp-config`, capture `--output-format json` usage, and score with
`dotnet test`:

```bash
# control: vanilla, no MCP
claude -p "<task>" --output-format json --permission-mode bypassPermissions \
  --mcp-config empty.json --strict-mcp-config

# treatment: RoselineMCP available (add --disallowedTools Read Grep Glob to force its use)
claude -p "<task>" --output-format json --permission-mode bypassPermissions \
  --mcp-config roseline.mcp.json --strict-mcp-config
```

Compare `usage` (input/output/cache tokens, `total_cost_usd`) between the two, and confirm both
produce equal quality (build + tests). Single runs are noisy — repeat the run you intend to cite.

### Capturing turns and tool calls

`claude -p --output-format json` reports a `num_turns` field in the result object, alongside
`usage` and `total_cost_usd` (checked against a trivial prompt: `"num_turns": 1`). Record it
per run:

```bash
claude -p "<task>" --output-format json ... > run.json
jq '{turns: .num_turns, cost: .total_cost_usd, usage: .usage}' run.json
```

To count **tool calls** (and cross-check turns) run with `--output-format stream-json --verbose`
and read the transcript; the method that produced the number is the `jq` below, so state it
beside the figure:

```bash
claude -p "<task>" --output-format stream-json --verbose ... > run.jsonl

# turns = distinct assistant messages (one message may be split across several lines)
jq -r 'select(.type=="assistant") | .message.id' run.jsonl | sort -u | wc -l

# tool calls, per tool; RoselineMCP calls are the mcp__roseline__* names
jq -r 'select(.type=="assistant") | .message.content[]? | select(.type=="tool_use") | .name' run.jsonl \
  | sort | uniq -c
```

On a two-`Bash`-call probe session the distinct-message count matched `num_turns` (3), and the
tool-call listing showed `2 Bash`. This makes the hand-counted `11` / `3` above mechanically
reproducible in future runs.

**What would make the metric conclusive:** `n ≥ 3` per cell, and matched tasks (same repo, same
prompt, control vs. +MCP). The current tables meet neither bar: they are `n = 1`, and the 11-call
and 3-call cells are different repos.

**Relation to #166.** Its six pre-registered `claude -p` sessions recorded these two variables
(turns, tool calls) as well; see [Results](#quality-ab-results).
