# How FsiMcp works

## Two processes

The MCP server owns a worker process (`fsi-mcp --worker`) that hosts `FsiEvaluationSession` from
FSharp.Compiler.Service. .NET cannot unload assemblies from the default load context or stop a runaway
thread, so an in-process host would keep running the *old* dll after a rebuild and could hang forever on
`while true do ()`. Replacing the worker solves both, in about a second.

The worker reads requests from stdin and sends replies through an inherited anonymous pipe.
The server continuously drains and discards raw worker stdout, including native logs and direct
`Console.OpenStandardOutput()` writes. Normal `Console.Out` and `Console.Error` output is captured.

## Loading a project

`load_project` asks MSBuild for the runtime closure instead of rewriting reference-assembly paths:

```
dotnet msbuild <project> -restore -t:Build -getProperty:TargetPath -getItem:ReferencePath -getItem:Compile
    -getItem:ReferenceCopyLocalPaths -getItem:RuntimeCopyLocalItems
    -getItem:RuntimeTargetsCopyLocalItems -getItem:NativeCopyLocalItems
```

This is where hand-written `references.fsx` files (pointing at metadata-only reference assemblies, with
hard-coded TFMs and machine paths) tend to break:

- `-getItem` without a target only *evaluates* the project; these items are filled by targets.
- A library's `ReferenceCopyLocalPaths` has no NuGet packages (libraries don't copy them to `bin`);
  `RuntimeCopyLocalItems` does.
- A portable app's closure lists `lib/` *and* every `runtimes/<rid>/lib/` variant of an assembly; the one for
  this machine's RID is chosen (normally `deps.json` does that at startup).
- Native libraries (e.g. `lmdb.dylib`, `e_sqlite3`) are served through `AssemblyLoadContext.ResolvingUnmanagedDll`.
- `FrameworkReference Microsoft.AspNetCore.App` maps to the installed ASP.NET Core shared framework.
- The project's own build outputs are copied to a temp folder before loading, so a session never holds files
  a rebuild writes to (Windows locks loaded dlls; on Unix a rebuild truncates mapped files).

A failed build returns only the compiler errors and keeps the current session running.

Freshness compares the loaded assembly timestamp with the project file, MSBuild Compile items and
local source paths found in referenced projects’ portable PDBs. Missing inputs also trigger a warning.
This check cannot detect unsaved changes, preserved timestamps or references without local source paths.

### Projects that use FSharp.Compiler.Service

FsiMcp hosts F# 11 on .NET 10 or later. The project's SDK builds the project, while FSI and
`check_project` use the compiler bundled with FsiMcp. Checking a file in memory does not run it.

If the project references a different version of `FSharp.Compiler.Service`, `load_project` reports
both versions. The compiled project uses its own compiler service in a separate assembly load
context. Interactive expressions use FSI's copy. The two copies define distinct types, so keep
compiler objects such as `FSharpChecker` inside the project and return ordinary data to FSI.
Both contexts share the host's `FSharp.Core`.

## Output for an LLM

- `let` bindings echo only their type (`val x: T`); evaluate an expression to see a value.
- Values print with limits (20 items, depth 6); long output keeps its head and tail.
- `printfn` from user code or background threads never reaches the JSON-RPC stream: it is captured per
  call, and output written between calls arrives with the next one.
- `eval` takes `timeout_seconds` (default 120). On timeout or stack overflow the worker is replaced and the
  agent is told that bindings were lost.
- `check_project` results also carry `structuredContent` for clients that read it: its `diagnostics` (path,
  line, column, severity, code, message). `load_project` adds `structuredContent` with its `references` and
  `targetPath`, `sources` and `buildTimeMs` only when called with `return_references: true`; otherwise its result is text only, as in 0.2.0.
  The `references` are for an editor: the project's own build and package files, also for an assembly the
  session runs from this tool's own copy (whose folder a tool update deletes).
  `eval` does the same with `return_structured: true` (its outcome and cost: `ok`, `restarted`, `stats`;
  when the session was lost to a timeout or crash, `restarted` is true and `stats` are the wall time until
  then and zeros), and `load_project` with `return_references: true` also reports the prelude's outcome
  (`prelude: { loaded, message, seconds } | null`; `seconds` is the wall time of loading the prelude script alone,
  not the build, and `prelude` is null when none is set).
  `measure` returns `structuredContent` on success (see Measuring); its errors and refusals are text only,
  except that a `measure` which lost the session returns `{ "restarted": true }` with its error text.

## Session options

`load_project` takes options that stay in force for later loads, resets and timeout restarts until changed:

- `prelude`: an `.fsx` file `#load`ed into every new session, with its module and its top-level `open`s
  opened, so its helpers are usable unqualified. `""` removes it (also accepted by `reset`).
- `gc_server`: run the session under Server GC, as ASP.NET apps do. Allocation-heavy code can run about twice
  as fast under it, so time code under the GC it will really run with.
- `artifacts_path`: a directory for build output (`bin`, `obj`), so nothing is written under the project.
  A relative path resolves against the server's working folder. `""` clears it.
- `env`: environment variables for the session process.

## Checking a project

`check_project` type-checks a project without touching the F# Interactive session, and without building it
except when a non-F# referenced project needs it (below). It asks MSBuild for the compiler arguments with a design-time run (`ResolveAssemblyReferencesDesignTime`,
`ResolveProjectReferencesDesignTime`, `ResolvePackageDependenciesDesignTime`,
`FindReferenceAssembliesForReferences`, `CoreCompile` with `ProvideCommandLineArgs` and `SkipCompilerExecution`),
then type-checks the sources with `FSharpChecker` in the server process.

- Referenced F# projects are checked from their sources, as an editor (Ionide) does: each gets its own
  design-time run, and is attached to the project that references it as an `FSharpReference`, recursively
  (a project reached twice, as in a diamond, is checked once). They are never built, so a project can be
  checked while a project it references does not compile: errors in a referenced project are not reported
  and do not stop the check, and an edit to a referenced project's files is seen on the next check. The
  diagnostics are the checked project's only. FCS pairs a referenced project with the `-r:` argument that
  names its output: `ReferencePath`'s `ReferenceAssembly` (under `obj/.../ref/`) when one is produced, else
  its implementation assembly. A multi-targeted reference is run for the target framework the referencing
  project picked (`SetTargetFramework`). A referenced project whose design-time run fails is read from its
  last build when that output exists (the result then says so in a `note:` line); otherwise the check
  fails with that project's error. A referenced F# project that provides a generative type provider, or
  an assembly FCS can't supply from memory, is read from its built dll, which `check_project` doesn't
  build: build it once yourself.
  The checker keeps up to 20 projects' check state (FCS's default is 3), so a repeat check of a
  larger solution re-checks only what changed.
- `overlays` replace the contents of files for this check only, so an agent can test an edit before saving
  it. They apply to any file, in the checked project or a referenced F# project. A path that is no project's
  file is added to the checked project, and checked last.
- The arguments are cached per project, configuration, artifacts path and target framework. The cache is
  refreshed when the project file or `Directory.Build.props`, `Directory.Build.targets` or
  `Directory.Packages.props` changes, for the project or any project it references (directly or further
  down): a package or project reference added to a referenced project reaches the referencing project's
  arguments.
- Other references (C#, VB projects) are read from their build output. One that has never been built, or that
  changed since it was last built, is built first (just that project). The design-time run also returns
  `ReferencePath`; its project-reference items name the referenced project and its output assembly. A
  reference is stale when a source or project file (`.cs`, `.csproj`, `.vb`, `.vbproj`, `.fs`, `.fsi`,
  `.fsproj`) under its folder (skipping `bin/`, `obj/`, hidden folders, the artifacts path and nested
  projects' folders) is newer than that assembly. The build is the same one `load_project` runs; it is tried
  once per change, so a reference that fails to build is checked as last built rather than rebuilt on every
  check.
- Without `artifacts_path`, the one remembered from `load_project` is used.
- A client that gives up sends `notifications/cancelled`: the check stops (its MSBuild run is killed, or
  the type-check is cancelled) and frees the server for the next call.

## Profiling

`profile` evaluates code like `eval` (same session) while the server records the worker over EventPipe;
the diagnostics libraries live in the server process, never in the session that hosts your project.

- `mode: "cpu"` (default) samples every thread about once a millisecond and counts only threads running
  managed code, so idle pool threads do not drown the table. It reports methods by self time, and frames
  from your own assemblies by total time. "(waiting for a garbage collection)" is time threads spent stopped
  for the GC: a large share means allocations are the real cost.
- `mode: "alloc"` records the runtime's allocation samples (about one per 100 KB) and reports bytes by type,
  and by type at the nearest frame in your code, which is where to look.

Slow (>= 0.5 s) or allocation-heavy (>= 100 MB) evals also end with `[time · bytes allocated · GC counts]`.
Allocation volume is a much steadier A/B signal than time.

## Measuring

`measure` gives the time and the bytes allocated per call of an expression, for comparing small code
(a list against an array, one parser against another):

1. The expression is bound in the session as a thunk, `fun () -> (expr)`, under a hidden name
   (`__fsimcp_measure_<n>`, never listed by `bindings`), so it is compiled once and sees the session's
   bindings. A compile error is returned with positions in the expression itself, and nothing is kept.
   An expression whose value is a function is refused: apply it first. A generic result such as
   `failwith ".."` or `[]` is measured as `obj`; a generic struct such as `Ok 5` or `ValueNone` would be
   boxed on every call, so it is refused until it is given a type (`(Ok 5 : Result<int, string>)`).
2. Warm-up: four rounds of 30 calls and a 150 ms pause, so tiered compilation (tier 0, instrumented,
   tier 1 with dynamic PGO) can settle, then about 300 ms of calls. A second copy of the thunk, compiled
   separately, is warmed the same way and longer (1.3 s of calls) before that: the code the expression
   calls must settle before the thunk itself is compiled at tier 1, or the first measure of an expression
   in a session can read slower and allocate more than every later one (416 B against 0 B per call for
   `Array.init 100 id |> Array.sum`, whose array .NET 10 can put on the stack). A round that takes more
   than 200 ms (not counting the very first call, which pays for JIT and loading) ends that warm-up at
   once: at that cost per call the JIT matters little, and a few calls are enough. An expression of
   300 ms per call is warmed with two calls of each copy.
3. Batches take about 1 ms each, and a run has at least 10 of them.
4. Batches run until `iterations` calls (10 to 1,000,000; fewer, negative included, run 10), or by
   default for about 1 s (at least 10 calls). Each batch's time per call is recorded; the result is the median and the 90th percentile over
   batches.
5. Bytes per call are `GC.GetAllocatedBytesForCurrentThread` before and after the loop, divided by the
   calls; GC counts are for the whole loop. The results are kept (`GC.KeepAlive`), so the work is not
   optimised away.

The loop runs on one thread, so allocations made on other threads (`async`, `Task`, `Parallel`) are not
counted; the structured result says so in its `note`. Its `gcServer` says which GC the numbers were taken
under (see `gc_server`). Anything the expression prints is dropped.

The expression runs many more times than the reported call count: a warmed copy, two warm-ups and about
1 s of batches. Side effects (for example `ResizeArray.Add`) therefore happen far more often than that
count suggests. `timeout_seconds` (default 60) works as for `eval`. Each call should take well under a
second; with the default `iterations` the whole run is about 14 calls' worth for a slow expression, so
very slow expressions (or many iterations of a slow one) need a larger `timeout_seconds`.

## Live quotation proofs

`prove_quotation` takes an F# expression in `expr`. It can be a typed quotation such as
`<@ fun (x:int) -> x + 1 > x @>`, a value made with `eval`, or an expression composing
several quoted lambdas. Like `eval`, it can run arbitrary code while constructing the
quotation. Use it in trusted sessions. The worker reads the resulting typed value directly
and calls DotNetProve. Printed text cannot supply a verdict.

Both quotation tools share a worker-local library. Other tools never download it.
On first use the worker runs `dotnet dnx DotNetProve@0.1.34-quotations.1 --yes`
with an explicit NuGet source and forwards `fsi --path` to the tool. The SDK
manages the package cache. Each worker remembers the library after a successful
lookup. A failed restore returns `unresolved` and can be retried in the same session.

The default source is nuget.org. **This preview pin is unpublished.** Set
`FSIMCP_PROVE_SOURCE` to a trusted absolute directory containing the pinned
`DotNetProve` and platform-specific packages. Update the pin when releasing.
For an existing build, `FSIMCP_QUOTATIONS_PATH` takes precedence and bypasses
`dnx` entirely. Set it to the absolute path printed by that build's
`dotnet-prove fsi --path`. Keep the library next to its CLI and dependencies.
Restart the server to change environment settings.

Use a curried function with named `int` or `bool` inputs and a Boolean result. The prover
supports integer addition, subtraction, multiplication, comparisons, Boolean logic,
conditional expressions, immutable locals and directly applied quoted lambdas.
Loading a project makes its types available to FSI. It does not make ordinary calls
into the project verifiable as quotations. For a reusable helper, bind its quotation
with `eval` and splice it with `(%helper) x`. For claims about the actual compiled
implementation, use DotNetProve on the project's assembly.

The MCP result contains `structuredContent` with `status`, `inputs`, `reason` and `restarted`.
For `prove_quotation`, only `proved` sets `isError` to false.

| Status | What the agent can conclude |
| --- | --- |
| `proved` | The property holds for every input. |
| `counterexample` | The property is false. `inputs` contains the named values to try. |
| `unsupported` | The translator rejected the quotation. The claim stays open. |
| `invalid` | Fix the expression or arguments and try again. |
| `unresolved` | No verdict was established. Check `reason` for a missing tool, timeout or worker failure. |

`budget_ms` ranges from 1 to 120000 and defaults to 10000. A normal prover timeout
leaves the FSI session intact. Cancellation during a call or exceeding the additional
75 seconds allowed for discovery (up to 60 seconds), compilation and shutdown kills the worker.
When `restarted` is true, recreate any session bindings before trying again.

### Find gaps in a postcondition

`mutate_quotation` takes an implementation in `expr` and a `postcondition`.
Both can be typed quotations or live bindings. The implementation can return
an `int` or `bool`. The postcondition takes its inputs in order, followed by
the result, and returns a Boolean. For example, try the following calls.

```text
eval              {"code":"let eligible = <@ fun (income:int) -> income <= 10 @>"}
mutate_quotation  {"expr":"eligible","postcondition":"<@ fun income accepted -> income <= 10 || not accepted @>"}
mutate_quotation  {"expr":"eligible","postcondition":"<@ fun income accepted -> accepted = (income <= 10) @>"}
```

DotNetProve proves the original first, then applies one edit at a time to
the implementation alone. The two stages share `budget_ms`. An original that
fails returns `counterexample` before any edits. For mutation results inspect
`report.mutations` for changes, statuses and counterexamples.

- `survived` means an edit changed behavior and the contract still held.
  The first check misses a cutoff of 9. The counterexample is income 10.
- `covered` means every generated edit was caught or equivalent. The second
  check catches all five edits. This covers only the generated edits.
- `unresolved` includes incomplete analysis and implementations with no
  supported edits. The report is included when available.

Only `covered` clears `isError` for this tool.

### Check a postcondition on a reflected definition

If the function has `[<ReflectedDefinition>]`, an agent can reuse its F# body without
copying the implementation into the property. Run this once with `eval`.

```fsharp
open Microsoft.FSharp.Quotations
open Microsoft.FSharp.Quotations.Patterns

[<ReflectedDefinition>]
let next (x:int) = x + 1

let body =
    match <@ next 0 @> with
    | Call(_, m, _) -> Expr.TryGetReflectedDefinition m |> Option.get |> Expr.Cast<int -> int>
    | _ -> failwith "Expected a call"

let increases = <@ fun (x:int) result -> result > x @>
```

Then send each expression to `prove_quotation`.

```json
{"expr":"<@ fun x -> (%increases) x ((%body) x) @>"}
```

The counterexample is `Int32.MaxValue`. Excluding that input makes the postcondition provable.

```json
{"expr":"<@ fun x -> x = System.Int32.MaxValue || (%increases) x ((%body) x) @>"}
```

This checks the reflected expression. A direct call such as `<@ fun x -> next x > x @>`
remains unsupported because the prover does not expand reflected definitions automatically.

## Zero mode

`zero_check` answers "would this compile for zero?" without a zero session. It keeps a throw-away
`ZeroCSharp.Sdk` project in a cache folder and, once per pinned SDK, asks the SDK's design-time build for
the exact F# compiler invocation of the zero03 managed phase (the first phase of a native target build,
which references zerocore and `lib/`). Setup compiles a minimal entry point so the SDK can inspect its IL.
The checker then compiles each snippet in a child `fsc` process using the saved arguments and explains
the diagnostics with named rules.

The `ZeroTarget=dotnet` build is deliberately not the oracle: it compiles the same source against .NET's
libraries, so reflection, `System.IO.DirectoryInfo` and other .NET-only code pass there while the zero03
phase refuses them.

The rule layer only explains compiler diagnostics and adds what the compiler cannot say: a warning for
`try ... with` outside `async`/`task` (zero has no exception handler there), a heuristic lint for an
arena-made value stored into an outer ref/mutable/collection, and version notes for constructs the pinned
SDK accepts (for example `ResizeArray`). It is not a second detector of zero compatibility.

`zero_run` is opt-in (`allow_run: true` or `FSIMCP_ZERO_RUN=1`): it builds the same project natively for
the host RID and runs the program once with a timeout, returning exit code, stdout, stderr and build
warnings such as `ZERO007`. Arena lifetime, leaks and use-after-free are run-time facts; the SDK has no
leak report, and `Arena.DebugChecks`/`Arena.GuardPages` are what make a bad access stop the program.

`timeout_seconds` applies separately to each child process, including restore, compiler, native build
and execution. It defaults to 60 seconds for `zero_check` and 30 for `zero_run`. Cancelling a request
stops the active process tree. If the program times out, the result includes `timedOut: true` and the
output captured so far. Each stream retains its first 20,000 characters and reports how many were omitted.

## Client configuration

Install once with `dotnet tool install -g FsiMcp` (update with `dotnet tool update -g FsiMcp`), then:

**Claude Code**

```sh
claude mcp add --scope user fsi -- fsi-mcp
```

**VS Code** (`.vscode/mcp.json`)

```json
{ "servers": { "fsi": { "type": "stdio", "command": "fsi-mcp" } } }
```

**Claude Desktop, Cursor and other `mcpServers` clients**

```json
{ "mcpServers": { "fsi": { "command": "fsi-mcp" } } }
```

**Without installing:** use `dnx` with args `["FsiMcp", "--yes"]` instead of `fsi-mcp`. The first launch
downloads the package, which can take longer than some clients wait for a server to start, and on macOS the
.NET CLI prints "Skipping NuGet package signature verification." to stdout during that download (most clients
skip the non-JSON line). Later launches are fast and clean. The installed tool has neither issue.

The server runs in the client's working directory, so coding agents can pass repo-relative paths to
`load_project`; desktop apps usually start servers elsewhere, so use absolute paths there.

## Limits

- The session runs on the newest .NET runtime installed (pre-releases excluded), so it loads projects
  targeting that version or older. FSharp.Core in the session is 10.1; a project built against a newer one
  is reported as a conflict.
- Frameworks: `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` (not Windows Desktop).
- One session per server; calls run one at a time.

## Development

```sh
# Optional, to include real prover and dnx cache tests
export FSIMCP_PROVE_SOURCE=/absolute/path/to/pinned/packages
dotnet test -c Release                           # drives the real server over stdio (a few minutes)
dotnet pack src/FsiMcp -c Release -o artifacts
```

- `src/FsiMcp/`: `ProjectResolver.fs` (MSBuild → references), `Worker.fs` (the FSI host),
  `Server.fs` (MCP), `QuotationProof.fs` (DotNetProve), `Text.fs` (capture, JSON helpers).
- `tests/FsiMcp.Tests/`: end-to-end tests over stdio; `tests/fixtures/` holds projects they build.
- `scripts/repl.py`: keeps one session alive behind a Unix socket, for driving it from a shell.
- Releases: [RELEASING.md](../RELEASING.md).
