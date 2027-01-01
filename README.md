# FsiMcp

**Give your AI agent an F# REPL that knows your project.**

FsiMcp is an [MCP](https://modelcontextprotocol.io) server that lets Claude, Copilot, Cursor and friends work
in F# the way you do: load the project, run a function, look at the result, build on it. No throwaway
scripts, no rerunning everything for each new question.

```
load_project src/Engine              # your code + every dependency, ready in seconds
eval  let r = Engine.solve input     # run once, keep it in memory
eval  r.Items |> List.countBy kind   # follow-up questions in milliseconds
typecheck  let f x = ...             # check against your types without running
```

**3× faster investigations.** In a real 9-step debugging session on a production F# library, FsiMcp took
8.8 s where rerunning scripts took 27.2 s. Follow-up questions came back in 8–40 ms instead of 2–5 s.

## Quick start

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```sh
dotnet tool install -g FsiMcp
claude mcp add --scope user fsi -- fsi-mcp
```

Any other MCP client: add `fsi-mcp` as a stdio server
([config snippets](https://github.com/OnurGumus/FsiMcp/blob/main/docs/how-it-works.md#client-configuration)).
Prefer not to install? `dnx FsiMcp --yes` runs it straight from NuGet.

## Built for real projects

- **Loads anything.** NuGet packages, project references, native libraries, ASP.NET Core, resolved straight
  from MSBuild. No hand-maintained `references.fsx`.
- **Rebuild and keep going.** Edit your code, call `load_project` again, and the new code is live.
- **Can't hang.** Infinite loops time out and stack overflows are survived: the session restarts, the server
  doesn't.
- **Light on context.** Types for bindings, values on request, long output clipped, and `printfn` never
  breaks the protocol.
- **Profile in place.** `profile` runs an eval while recording it: top methods by CPU, or bytes allocated by
  type and call site. Every slow eval also reports its time, allocations and GC counts. `measure` gives
  time and bytes per call of an expression, for comparing two ways to write it.
- **Your helpers, always there.** A `prelude` script is re-loaded into every fresh session.
- **All of FSI.** `#r "nuget: ..."`, `#load`, `open`, `fsi.CommandLineArgs` (an eval has no script
  arguments, so it is `[| "fsi" |]`), everything `dotnet fsi` does.

## Tools

| | |
| --- | --- |
| `load_project` | build a project and start a session with it loaded |
| `eval` | run F# with persistent state, or pass `scratch: true` for a single isolated run |
| `typecheck` | check against the session or append code in memory to a project file |
| `check_project` | type-check the project, with edited files in memory, without building it (referenced F# projects are checked from their sources, so one that doesn't compile yet doesn't stop the check) |
| `reset` | fresh session, same project |
| `profile` | run F# like `eval` and report where the CPU time or the allocations went |
| `bindings` | list what the session has defined |
| `measure` | time and allocations per call of an expression |
| `prove_quotation` | check a live F# quotation for all inputs with DotNetProve |
| `mutate_quotation` | find small implementation changes a quoted postcondition misses |
| `zero_check` | check F# against zero's compile-time subset, with named rules (never runs it) |
| `zero_run` | opt-in: build the snippet natively with the zero SDK and run it once |

## Checking a test before adding it

Pass `project`, `file` and `code` to `typecheck` to check the snippet at the end of a compiled
`.fs` file. The checker uses the saved source, including private helpers in scope there, and returns
project diagnostics. No snippet runs and no source is written. Keep the indentation the file needs.

To use public test types and packages in FSI, load the test project that references the application.
Loading builds the project without running the tests. Session calls warn when a tracked source is newer
than the loaded build. Only `load_project` refreshes it.

`eval` with `scratch: true` starts a temporary worker with the same references and environment,
without replaying the prelude or sharing live bindings. The timeout includes startup (30 seconds by
default, 120 maximum). Cancellation, failure and timeout leave the original session intact. Output is
clipped. Code can still access files, networks and other external resources.

## Check a property in the same session

The first quotation check uses `dotnet dnx` to resolve a pinned
[DotNetProve](https://github.com/OnurGumus/DotNetProve) package. No global tool
installation is needed. While the preview package is unpublished, point
`FSIMCP_PROVE_SOURCE` at the local folder containing its packages.
An agent can send this to `prove_quotation` directly.

```json
{"expr":"<@ fun (x:int) -> x + 1 > x @>"}
```

The counterexample is `x = 2147483647`. To try a guard without rewriting the property,
bind it once with `eval` and then splice it into a second check.

```text
eval             {"code":"let grows = <@ fun (x:int) -> x + 1 > x @>"}
prove_quotation  {"expr":"grows"}
prove_quotation  {"expr":"<@ fun x -> x = System.Int32.MaxValue || (%grows) x @>"}
```

The last call returns `proved`. The session keeps its bindings and the value of `it`.
To see whether a contract catches a boundary error, send this to `mutate_quotation`.

```json
{"expr":"<@ fun (x:int) -> x <= 10 @>","postcondition":"<@ fun x accepted -> x <= 10 || not accepted @>"}
```

The original passes. Changing the cutoff to 9 survives because the contract
says nothing about accepting 10. The result includes that input.

Only use trusted expressions. FSI runs the code that constructs the quotation, including
splices. DotNetProve inspects the quoted body without executing it.
See [setup, supported expressions and verdicts](docs/how-it-works.md#live-quotation-proofs).

## Zero mode

`zero_check` checks F# code against zero's compile-time subset: the **zero03 managed compile** of a
`ZeroCSharp.Sdk` native target, the phase that references zerocore and `lib/`. It is *not* the
`ZeroTarget=dotnet` build: that one compiles against .NET's own libraries and accepts code that the
zero03 phase refuses (reflection, `System.IO.DirectoryInfo`, ...). `zero_check` never runs the code and
never touches the F# Interactive session. It returns the compiler diagnostics, each with a named zero
rule and an explanation (`%A` needs reflection, quotations are absent, the one-argument
`JsonSerializer`, static `Regex`, missing `System.IO`/`Environment` members), plus the warnings the
compiler cannot express: a synchronous `try ... with` (no handler in zero), and a value made in an
`arena` scope stored into something outside it (a heuristic lint, not the memory model).

`zero_run` is the opt-in other half: it builds the snippet natively with the pinned
`ZeroCSharp.Sdk` (default 0.20.0; `FSIMCP_ZERO_SDK_VERSION` overrides it) and runs it once, returning
the exit code, stdout, stderr and the build's warnings (such as `ZERO007`). It is off unless the call
passes `allow_run: true` or the server was started with `FSIMCP_ZERO_RUN=1`. Every run is a fresh
process in a throw-away project; there is no persistent zero session.

What `zero_check` proves is compile-time only. Arena lifetime, leaks and use-after-free are run-time
facts that only a native run can show, and even then only with `Arena.DebugChecks` (or
`Arena.GuardPages`) turned on. The SDK exposes no leak report; a bad arena use stops the program with a
message, which `zero_run` returns in stderr. `load_project` refuses a `ZeroCSharp.Sdk` project for the
same reason: it builds for zero's runtime, not for the F# Interactive session.

[How it works](https://github.com/OnurGumus/FsiMcp/blob/main/docs/how-it-works.md) ·
[Releasing](https://github.com/OnurGumus/FsiMcp/blob/main/RELEASING.md) · MIT licensed
