module FsiMcp.Tests.Tests

open System
open System.IO
open Xunit
open FsiMcp.Tests.McpClient

// Every test runs its own server + worker processes; running them in parallel only adds contention.
[<assembly: CollectionBehavior(DisableTestParallelization = true)>]
do ()

let has (expected: string) (r: ToolResult) =
    Assert.True(r.Text.Contains expected, $"expected to find\n  {expected}\nin\n{r.Text}")

let lacks (unexpected: string) (r: ToolResult) =
    Assert.False(r.Text.Contains unexpected, $"did not expect\n  {unexpected}\nin\n{r.Text}")

let ok (r: ToolResult) =
    Assert.False(r.IsError, $"expected success, got\n{r.Text}")
    r

let failed (r: ToolResult) =
    Assert.True(r.IsError, $"expected an error, got\n{r.Text}")
    r

// ---------------------------------------------------------------- protocol

[<Fact>]
let ``initialize and tools/list describe the server`` () =
    use s = new Server()
    let init = s.Request("initialize", {| protocolVersion = "2025-06-18"; capabilities = (obj ()); clientInfo = {| name = "t"; version = "0" |} |})
    Assert.Equal("fsi-mcp", init.GetProperty("serverInfo").GetProperty("name").GetString())
    Assert.Equal("2025-06-18", init.GetProperty("protocolVersion").GetString())
    let tools = s.Request("tools/list", (obj ()))
    let listed = tools.GetProperty("tools").EnumerateArray() |> Seq.toList
    let names = [ for t in listed -> t.GetProperty("name").GetString() ]
    Assert.Equal<string list>([ "eval"; "typecheck"; "reset"; "bindings"; "profile"; "load_project"; "check_project"; "measure"; "prove_quotation"; "mutate_quotation"; "zero_check"; "zero_run" ], names)

    let eval = listed |> List.find (fun t -> t.GetProperty("name").GetString() = "eval")
    let description = eval.GetProperty("description").GetString()
    Assert.Contains("Raw stdout", description)
    Assert.Contains("discarded", description)
    Assert.Contains("Console.Out", description)

// ---------------------------------------------------------------- prove_quotation

let private proofStatus status (result: ToolResult) =
    let proof = result.Structured.Value
    Assert.Equal<string>(status, proof.GetProperty("status").GetString())
    Assert.Equal(status <> "proved" && status <> "covered", result.IsError)
    Assert.False(proof.GetProperty("restarted").GetBoolean())
    proof

[<Fact>]
let ``prove_quotation rejects invalid input without running a non-quotation`` () =
    use s = start ()
    s.Eval "let mutable ran = false" |> ok |> ignore
    for expr in [" "; "missingQuotation"; "ran <- true; true"] do
        s.Call("prove_quotation", {| expr = expr |}) |> proofStatus "invalid" |> ignore
    for budget in [0L; 120001L; Int64.MaxValue] do
        s.Call("prove_quotation", {| expr = "<@ fun x -> x + 1 > x @>"; budget_ms = budget |})
        |> proofStatus "invalid" |> ignore
    s.Eval "ran" |> ok |> has "false"

[<Fact>]
let ``prove_quotation reports an unavailable prover and preserves the session`` () =
    let missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString() + ".dll")
    use s = (new Server(env = ["FSIMCP_QUOTATIONS_PATH", missing])).Start()
    s.Eval "let claim = <@ fun x -> x + 1 > x @>\n6 * 7" |> ok |> ignore
    let proof = s.Call("prove_quotation", {| expr = "claim" |}) |> proofStatus "unresolved"
    Assert.Contains("FSIMCP_QUOTATIONS_PATH", proof.GetProperty("reason").GetString())
    s.Eval "it" |> ok |> has "int = 42"
    let bindings = s.Call("bindings", {| |}) |> ok
    has "claim:" bindings
    lacks "__fsimcp_quotation_" bindings

// Keep regular tests offline. An explicit feed exercises the actual dnx path.
type QuotationFactAttribute(requireFeed: bool) as this =
    inherit FactAttribute()
    do
        let missing name = String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable name)
        if missing "FSIMCP_PROVE_SOURCE" && (requireFeed || missing "FSIMCP_QUOTATIONS_PATH") then
            this.Skip <- "Set FSIMCP_PROVE_SOURCE to the folder of pinned DotNetProve packages."

[<QuotationFact(false)>]
let ``prove_quotation checks live bindings and exposes only real verdicts`` () =
    use s = start ()
    let prove expr = s.Call("prove_quotation", {| expr = expr; budget_ms = 30000 |})
    s.Eval "let grows = <@ fun (x: int) -> x + 1 > x @>\n6 * 7" |> ok |> ignore
    let bad = prove "grows" |> proofStatus "counterexample"
    Assert.Contains("x = 2147483647", bad.GetProperty("inputs").[0].GetString())
    prove "<@ fun x -> x = System.Int32.MaxValue || (%grows) x @>" |> proofStatus "proved" |> ignore
    prove "<@ fun x -> x / 2 > x @>" |> proofStatus "unsupported" |> ignore
    prove """(printfn "proved"; grows)""" |> proofStatus "counterexample" |> ignore
    let kept = s.Eval "it" |> ok
    has "int = 42" kept
    lacks "proved" kept
    s.Reset() |> ok |> ignore
    prove "grows" |> proofStatus "invalid" |> ignore

[<QuotationFact(false)>]
let ``prove_quotation composes live predicates after loading a project`` () =
    use s = start ()
    s.LoadProject(copyFixture "SampleLib") |> ok |> ignore
    s.Eval "let positive = <@ fun (x:int) -> x > 0 @>" |> ok |> ignore
    let expr = "<@ fun x y -> not ((%positive) x && (%positive) y) || x + y > 0 @>"
    let bad = s.Call("prove_quotation", {| expr = expr |}) |> proofStatus "counterexample"
    Assert.Equal(2, bad.GetProperty("inputs").GetArrayLength())
    s.Eval "SampleLib.Lib.version" |> ok |> has "int = 1"

[<Fact>]
let ``mutate_quotation requires a typed postcondition`` () =
    use s = start ()
    for post in [""; "true"; "missing"] do
        s.Call("mutate_quotation", {| expr = "<@ fun (x:int) -> x + 1 @>"; postcondition = post |})
        |> proofStatus "invalid" |> ignore

[<QuotationFact(false)>]
let ``mutate_quotation changes only the implementation and requires a valid baseline`` () =
    use s = start ()
    s.Eval "let eligible = <@ fun (income:int) -> income <= 10 @>\n6 * 7" |> ok |> ignore
    let check expr post status =
        s.Call("mutate_quotation", {| expr = expr; postcondition = post; budget_ms = 30000 |})
        |> proofStatus status
    let weak = check "eligible" "<@ fun income accepted -> income <= 10 || not accepted @>" "survived"
    let edits = weak.GetProperty("report").GetProperty("mutations").EnumerateArray() |> Seq.toList
    Assert.All(edits, fun row -> Assert.StartsWith("Spec::Implementation(", row.GetProperty("method").GetString()))
    Assert.Contains(edits, fun row -> row.GetProperty("status").GetString() = "survived" &&
                                      row.GetProperty("counterexample").[0].GetString().StartsWith("income = 10 "))
    let exact = check "eligible" "<@ fun income accepted -> accepted = (income <= 10) @>" "covered"
    Assert.True(exact.GetProperty("report").GetProperty("counts").GetProperty("killed").GetInt32() > 0)
    check "eligible" "<@ fun income accepted -> accepted = (income < 10) @>" "counterexample" |> ignore
    check "eligible" "<@ fun (x:int) (y:int) -> x = y @>" "unsupported" |> ignore
    check "<@ fun (x:int) -> x @>" "<@ fun (x:int) result -> x = result @>" "unresolved" |> ignore
    s.Eval "it" |> ok |> has "int = 42"

[<QuotationFact(true)>]
let ``prove_quotation retries failed dnx resolution and reuses it across calls`` () =
    let temp = Directory.CreateTempSubdirectory("fsi dnx ")
    try
        let cache = Path.Combine(temp.FullName, "cache")
        let feed = Directory.CreateDirectory(Path.Combine(temp.FullName, "feed"))
        use s = (new Server(env = ["FSIMCP_QUOTATIONS_PATH", ""; "FSIMCP_PROVE_SOURCE", feed.FullName
                                   "NUGET_PACKAGES", cache; "DOTNET_CLI_HOME", temp.FullName])).Start()
        s.Eval "let claim = <@ fun (x:int) -> x = x @>" |> ok |> ignore
        Assert.False(Directory.Exists(Path.Combine(cache, "dotnetprove")))
        let verify expected = s.Call("prove_quotation", {| expr = "claim" |}) |> proofStatus expected |> ignore
        verify "unresolved"
        let source = Environment.GetEnvironmentVariable "FSIMCP_PROVE_SOURCE"
        for package in Directory.GetFiles(source, "DotNetProve.*nupkg") do
            File.Copy(package, Path.Combine(feed.FullName, Path.GetFileName package))
        verify "proved"
        Assert.True(Directory.Exists(Path.Combine(cache, "dotnetprove")))
        feed.Delete(true)
        verify "proved"
    finally
        temp.Delete(true)

// ---------------------------------------------------------------- eval

[<Fact>]
let ``bindings echo their type, expressions echo their value`` () =
    use s = start ()
    s.Eval "let x = 21" |> ok |> has "val x: int"
    s.Eval "let x = 21" |> lacks "= 21"
    s.Eval "x * 2" |> ok |> has "val it: int = 42"

[<Fact>]
let ``a multi-statement interaction still shows the trailing value`` () =
    use s = start ()
    let r = s.Eval "printfn \"hello\"\n[1; 2] |> List.map ((*) 2)" |> ok
    has "hello" r
    has "val it: int list = [2; 4]" r

[<Fact>]
let ``printed output is captured and never corrupts the protocol`` () =
    use s = start ()
    let r = s.Eval "printfn \"{\\\"jsonrpc\\\": \\\"fake\\\"}\"; eprintfn \"to stderr\"; System.Console.Out.Flush()" |> ok
    has "fake" r
    has "stderr:\nto stderr" r
    s.Eval "1 + 1" |> ok |> has "val it: int = 2"

[<Fact>]
let ``raw stdout cannot impersonate or shift worker replies`` () =
    use s = start ()
    s.Eval """
let raw = System.Console.OpenStandardOutput()
let bytes = System.Text.Encoding.UTF8.GetBytes "\027[31mraw stdout line\027[0m\n"
raw.Write(bytes, 0, bytes.Length)
raw.Flush()
"marker-C" """ |> ok |> has "marker-C"
    s.Eval "\"marker-D\"" |> ok |> has "marker-D"
    // Even a plausible reply, followed by more than a pipe buffer with no newline.
    s.Eval """
let fake = System.Text.Encoding.UTF8.GetBytes "{\"text\":\"wrong\",\"isError\":false}\n"
raw.Write(fake, 0, fake.Length)
raw.Write(Array.create 1000000 255uy, 0, 1000000)
raw.Flush()
"marker-E" """ |> ok |> has "marker-E"
    s.Eval "\"marker-F\"" |> ok |> has "marker-F"

[<Fact>]
let ``compile errors are errors with the compiler's message`` () =
    use s = start ()
    s.Eval "let y: int = \"text\"" |> failed |> has "FS0001"

[<Fact>]
let ``runtime exceptions are errors with the exception`` () =
    use s = start ()
    let r = s.Eval "List.head ([]: int list)" |> failed
    has "System.ArgumentException" r
    lacks "at System.Reflection." r

[<Fact>]
let ``output written by background threads arrives with the next call`` () =
    use s = start ()
    s.Eval "System.Threading.Tasks.Task.Run(fun () -> System.Threading.Thread.Sleep 100; printfn \"late line\") |> ignore" |> ok |> ignore
    s.Eval "System.Threading.Thread.Sleep 600\n1" |> ok |> has "late line"

// ---------------------------------------------------------------- fsi compatibility

[<Fact>]
let ``fsi.CommandLineArgs is available in every eval`` () =
    use s = start ()
    s.Eval "fsi.CommandLineArgs" |> ok |> has "val it: string array = [|\"fsi\"|]"

[<Fact>]
let ``a loaded script can read fsi.CommandLineArgs`` () =
    let dir = copyFixture "SampleLib"
    let script = Path.Combine(dir, "args.fsx")
    File.WriteAllText(script, "let loadedArgs = fsi.CommandLineArgs\n")
    use s = start ()
    s.Eval $"#load @\"{script}\"" |> ok |> ignore
    s.Eval "Args.loadedArgs" |> ok |> has "val it: string array = [|\"fsi\"|]"

[<Fact>]
let ``the fsi shim leaves the other session bindings alone`` () =
    use s = start ()
    s.Call("bindings", (obj ())) |> ok |> has "it: unit"
    s.Eval "let value = 41" |> ok |> has "val value: int"
    s.Eval "value + 1" |> ok |> has "val it: int = 42"
    s.Call("bindings", (obj ())) |> ok |> has "value: int"

// ---------------------------------------------------------------- typecheck

[<Fact>]
let ``typecheck infers signatures without binding anything`` () =
    use s = start ()
    s.Eval "let offset = 10" |> ok |> ignore
    let r = s.Typecheck "let f a = a + offset" |> ok
    has "val f: int -> int" r
    lacks "offset" r // earlier bindings are not reported
    s.Eval "f 1" |> failed |> has "FS0039"

[<Fact>]
let ``typecheck reports errors`` () =
    use s = start ()
    s.Typecheck "let z = undefinedThing + 1" |> failed |> has "FS0039"

// ---------------------------------------------------------------- isolation

[<Fact>]
let ``a runaway evaluation is killed and the session restarts`` () =
    use s = start ()
    s.Eval "let kept = 1" |> ok |> ignore
    s.Eval("while true do ()", 2) |> failed |> has "timed out"
    s.Eval "kept" |> failed |> has "FS0039"
    s.Eval "1 + 1" |> ok |> has "val it: int = 2"

[<Fact>]
let ``a stack overflow kills only the worker`` () =
    use s = start ()
    s.Eval "let rec f n = 1 + f (n + 1)\nf 0" |> failed |> has "worker process died"
    s.Eval "1 + 1" |> ok |> has "val it: int = 2"

[<Fact>]
let ``reset discards bindings`` () =
    use s = start ()
    s.Eval "let kept = 1" |> ok |> ignore
    s.Reset() |> ok |> has "Fresh session"
    s.Eval "kept" |> failed |> has "FS0039"

// ---------------------------------------------------------------- load_project

[<Fact>]
let ``load_project references the project and its NuGet dependencies`` () =
    let dir = copyFixture "SampleLib"
    use s = start ()
    s.LoadProject dir |> ok |> has "SampleLib.Lib"
    s.Eval "SampleLib.Lib.roundTrip [| 1; 2; 3 |]" |> ok |> has "[|1; 2; 3|]"
    s.Eval "typeof<Newtonsoft.Json.JsonConvert>.Assembly.GetName().Name" |> ok |> has "\"Newtonsoft.Json\""

[<Fact>]
let ``rebuilt code is live after load_project`` () =
    let dir = copyFixture "SampleLib"
    use s = start ()
    s.LoadProject dir |> ok |> ignore
    s.Eval "SampleLib.Lib.version" |> ok |> has "= 1"
    let lib = Path.Combine(dir, "Library.fs")
    File.WriteAllText(lib, File.ReadAllText(lib).Replace("let version = 1", "let version = 2\nlet added = \"new\""))
    s.Typecheck "SampleLib.Lib.added" |> failed |> has "stale session"
    s.Eval "SampleLib.Lib.version" |> ok |> has "= 1"
    s.Reset() |> ok |> has "stale session"
    s.LoadProject dir |> ok |> lacks "stale session"
    s.Eval "SampleLib.Lib.version, SampleLib.Lib.added" |> ok |> has "(2, \"new\")"

[<Fact>]
let ``a failed build keeps the previous session`` () =
    let dir = copyFixture "SampleLib"
    use s = start ()
    s.LoadProject dir |> ok |> ignore
    s.Eval "let kept = 5" |> ok |> ignore
    File.AppendAllText(Path.Combine(dir, "Library.fs"), "\nlet broken: int = \"text\"\n")
    let r = s.LoadProject dir |> failed
    has "FS0001" r
    lacks "\"Items\"" r // not the MSBuild item JSON dump
    s.Eval "kept, SampleLib.Lib.version" |> ok |> has "(5, 1)"

[<Fact>]
let ``load_project reports a missing path`` () =
    use s = start ()
    s.LoadProject "does/not/exist" |> failed |> has "Not found"

// ---------------------------------------------------------------- 0.2: prelude, cost line, options, bindings, profile

let preludePath = Path.Combine(fixturesDir, "prelude", "helpers.fsx")

[<Fact>]
let ``a prelude is loaded after every load, reset and restart`` () =
    let dir = copyFixture "SampleLib"
    use s = start ()
    s.Call("load_project", {| path = dir; prelude = preludePath |}) |> ok |> has "prelude helpers.fsx: loaded; opened Helpers, System.Text"
    s.Eval "greet \"a\", StringBuilder(\"sb\").ToString()" |> ok |> has "(\"hi a\", \"sb\")"
    s.Reset() |> ok |> has "prelude helpers.fsx: loaded"
    s.Eval "greet \"b\"" |> ok |> has "\"hi b\""
    s.Eval("while true do ()", 2) |> failed |> has "prelude helpers.fsx: loaded"
    s.Eval "greet \"c\"" |> ok |> has "\"hi c\""
    s.Call("reset", {| prelude = "" |}) |> ok |> lacks "prelude"
    s.Eval "greet \"d\"" |> failed |> has "FS0039"

[<Fact>]
let ``slow or allocating evals report their cost`` () =
    use s = start ()
    let r = s.Eval "Array.init 3_000_000 (fun i -> string i) |> Array.length" |> ok
    has "allocated" r
    has "GCs gen0" r
    s.Eval "1 + 1" |> ok |> lacks "allocated"

[<Fact>]
let ``a failed eval says nothing from it was kept`` () =
    use s = start ()
    s.Eval "let a = 1\nlet b: int = \"x\"" |> failed |> has "Nothing from this eval was kept"
    s.Eval "a" |> failed |> has "FS0039"

[<Fact>]
let ``gc_server and env reach the session process`` () =
    let dir = copyFixture "SampleLib"
    use s = start ()
    s.Call("load_project", {| path = dir; gc_server = true; env = {| FSIMCP_TEST = "yes" |} |}) |> ok |> has "server GC"
    s.Eval "System.Runtime.GCSettings.IsServerGC, System.Environment.GetEnvironmentVariable \"FSIMCP_TEST\"" |> ok |> has "(true, \"yes\")"

[<Fact>]
let ``bindings lists names and types`` () =
    use s = start ()
    s.Eval "let count = 3\nlet label = \"x\"" |> ok |> ignore
    let r = s.Call("bindings", (obj ())) |> ok
    has "count: int" r
    has "label: string" r

[<Fact>]
let ``profile cpu names the hot function`` () =
    use s = start ()
    s.Eval "let rec fib n = if n < 2 then n else fib (n - 1) + fib (n - 2)" |> ok |> ignore
    let r = s.Call("profile", {| code = "fib 34" |}) |> ok
    has "val it: int = 5702887" r
    has "--- profile (cpu) ---" r
    has "fib" r

[<Fact>]
let ``profile alloc reports what was allocated`` () =
    use s = start ()
    let r = s.Call("profile", {| code = "[ for i in 1 .. 2_000_000 -> string i ] |> List.length"; mode = "alloc" |}) |> ok
    has "--- profile (alloc) ---" r
    has "System.String" r

[<Fact>]
let ``the module list repeats only when it changes`` () =
    let dir = copyFixture "SampleLib"
    use s = start ()
    s.LoadProject dir |> ok |> has "SampleLib.Lib"
    s.LoadProject dir |> ok |> has "unchanged (1)"

[<Fact>]
let ``artifacts_path keeps build output out of the project folder`` () =
    let dir = copyFixture "SampleLib"
    let artifacts = Path.Combine(Path.GetTempPath(), "fsi-mcp-tests", Guid.NewGuid().ToString("N"), "artifacts")
    use s = start ()
    s.Call("load_project", {| path = dir; artifacts_path = artifacts |}) |> ok |> ignore
    Assert.False(Directory.Exists(Path.Combine(dir, "bin")), "bin/ under the project")
    Assert.False(Directory.Exists(Path.Combine(dir, "obj")), "obj/ under the project")
    Assert.True(Directory.Exists(Path.Combine(artifacts, "bin")))
    s.Eval "SampleLib.Lib.version" |> ok |> has "val it: int = 1"

[<Fact>]
let ``load_project returns its references as structured content when asked`` () =
    let dir = copyFixture "SampleLib"
    use s = start ()
    let r = s.Call("load_project", {| path = dir; return_references = true |}) |> ok
    let refs = [ for e in r.Structured.Value.GetProperty("references").EnumerateArray() -> e.GetString() ]
    Assert.Contains(refs, fun p -> p.EndsWith "Newtonsoft.Json.dll")
    Assert.Contains(refs, fun p -> p.EndsWith "SampleLib.dll")
    Assert.All(refs, fun p -> Assert.True(File.Exists p, p))
    Assert.DoesNotContain(refs, fun p -> p.Contains(Path.Combine(Path.GetTempPath(), "fsi-mcp") + string Path.DirectorySeparatorChar))
    Assert.True(File.Exists(r.Structured.Value.GetProperty("targetPath").GetString()))

// On .NET 11 Logging.Abstractions belongs to the shared framework. These two tests
// need the app-local copy shipped by the server, which is the .NET 10 scenario.
let private net10Server () =
    (new Server(env = [ "DOTNET_ROLL_FORWARD", "Minor" ])).Start()

[<Fact>]
let ``load_project returns the project's own copy of a package the server also ships`` () =
    // The session runs the server's copy (one assembly per name in a process); an editor given that path
    // breaks when the tool is updated and its folder deleted. References are for editors: the package's.
    let dir = copyFixture "HostShadowLib"
    use s = net10Server ()
    let r = s.Call("load_project", {| path = dir; return_references = true |}) |> ok
    let refs = [ for e in r.Structured.Value.GetProperty("references").EnumerateArray() -> e.GetString() ]
    let sep = string Path.DirectorySeparatorChar
    let logging = refs |> List.filter (fun p -> p.EndsWith "Microsoft.Extensions.Logging.Abstractions.dll")
    Assert.Equal(1, logging.Length)
    Assert.Contains(sep + "microsoft.extensions.logging.abstractions" + sep, logging.Head.ToLowerInvariant())
    Assert.All(refs, fun p -> Assert.True(File.Exists p, p))
    s.Eval "HostShadowLib.Lib.level" |> ok |> has "Warning"

[<Fact>]
let ``a project using a recent Microsoft.Extensions.Logging runs in the session`` () =
    // The server ships Logging.Abstractions (a dependency of its profiler); the session runs the server's
    // copy, so it must be at least as recent as what current projects use.
    let dir = copyFixture "HostShadowLib"
    use s = net10Server ()
    let r = s.LoadProject dir |> ok
    Assert.DoesNotContain("CONFLICT", r.Text)
    s.Eval "HostShadowLib.Lib.builderAssemblyMajor ()" |> ok |> has "val it: int = 10"

[<Fact>]
let ``a net10 project using the F# 11 compiler service runs in the session`` () =
    let dir = copyFixture "CompilerServiceLib"
    use s = net10Server ()
    let loaded = s.LoadProject dir |> ok
    s.Eval "CompilerServiceLib.languageVersion \"11.0\"" |> ok |> has "= \"11.0\""
    loaded |> lacks "CONFLICT"
    loaded |> lacks "separately"

[<Fact>]
let ``a project built against the F# 10 compiler service keeps its own FSharpChecker API`` () =
    let dir = copyFixture "CompilerServiceLib"
    let proj = Path.Combine(dir, "CompilerServiceLib.fsproj")
    File.WriteAllText(proj, File.ReadAllText(proj).Replace("43.14.102", "43.12.401").Replace("11.0.102", "10.1.401"))
    use s = net10Server ()
    s.LoadProject dir |> ok |> has "FSharp.Compiler.Service 43.12.401"
    let code = "CompilerServiceLib.languageVersion \"10.0\""
    s.Eval code |> ok |> has "= \"10.0\""
    s.Call("eval", {| code = code; scratch = true |}) |> ok |> has "= \"10.0\""

[<Fact>]
let ``load_project without return_references and eval carry no structured content`` () =
    let dir = copyFixture "SampleLib"
    use s = start ()
    let r = s.LoadProject dir |> ok
    Assert.True(r.Structured.IsNone, "load_project returned structuredContent")
    Assert.True((s.Eval "1 + 1" |> ok).Structured.IsNone, "eval returned structuredContent")
    Assert.True((s.Eval "let broken: int = \"x\"" |> failed).Structured.IsNone, "a failed eval returned structuredContent")

// ---------------------------------------------------------------- 0.4: structured eval and prelude outcome

let structuredEval (s: Server) (code: string) =
    s.Call("eval", {| code = code; return_structured = true |})

[<Fact>]
let ``eval structured: ok and stats`` () =
    use s = start ()
    let plainText = (s.Eval "[1..1000] |> List.sum" |> ok).Text
    let r = structuredEval s "[1..1000] |> List.sum" |> ok
    // The text may end with the cost line (shown only for slow evals), whose numbers differ per call.
    let body (t: string) = t.Split('\n') |> Array.filter (fun l -> not (l.StartsWith "[" && l.Contains "allocated")) |> String.concat "\n"
    Assert.Equal(body plainText, body r.Text)
    let sc = r.Structured.Value
    Assert.True(sc.GetProperty("ok").GetBoolean())
    Assert.False(sc.GetProperty("restarted").GetBoolean())
    let st = sc.GetProperty("stats")
    Assert.True(st.GetProperty("elapsedMs").GetDouble() >= 0.0)
    Assert.True(st.GetProperty("allocatedBytes").GetDouble() >= 0.0)
    for g in [ "gen0"; "gen1"; "gen2" ] do
        Assert.True(st.GetProperty(g).GetInt32() >= 0)

[<Fact>]
let ``eval structured: a failed eval is not ok`` () =
    use s = start ()
    let r = structuredEval s "let x : int = \"s\"" |> failed
    let sc = r.Structured.Value
    Assert.False(sc.GetProperty("ok").GetBoolean())
    Assert.False(sc.GetProperty("restarted").GetBoolean())
    Assert.True(sc.GetProperty("stats").GetProperty("allocatedBytes").GetDouble() >= 0.0)

[<Fact>]
let ``eval structured: a timeout reports restarted`` () =
    use s = start ()
    let r = s.Call("eval", {| code = "while true do ()"; timeout_seconds = 2; return_structured = true |}) |> failed
    let sc = r.Structured.Value
    Assert.False(sc.GetProperty("ok").GetBoolean())
    Assert.True(sc.GetProperty("restarted").GetBoolean())
    // The time until the session was lost, not the restart after it.
    let elapsed = sc.GetProperty("stats").GetProperty("elapsedMs").GetDouble()
    Assert.True(elapsed >= 1900.0 && elapsed < 2900.0, $"elapsedMs {elapsed}\n{r.Text}")

[<Fact>]
let ``eval without the flag has no structured content`` () =
    use s = start ()
    Assert.True((s.Eval "1 + 1" |> ok).Structured.IsNone)
    Assert.True((s.Call("eval", {| code = "1 + 1"; return_structured = false |}) |> ok).Structured.IsNone)

[<Fact>]
let ``load_project structured: a broken prelude is reported`` () =
    let dir = copyFixture "SampleLib"
    let bad = Path.Combine(dir, "broken.fsx")
    File.WriteAllText(bad, "let x : int = \"s\"\n")
    use s = start ()
    let r = s.Call("load_project", {| path = dir; prelude = bad; return_references = true |}) |> ok
    let p = r.Structured.Value.GetProperty("prelude")
    Assert.False(p.GetProperty("loaded").GetBoolean())
    Assert.Contains("FAILED", p.GetProperty("message").GetString())

[<Fact>]
let ``load_project structured: a good prelude is loaded`` () =
    let dir = copyFixture "SampleLib"
    use s = start ()
    let r = s.Call("load_project", {| path = dir; prelude = preludePath; return_references = true |}) |> ok
    let p = r.Structured.Value.GetProperty("prelude")
    Assert.True(p.GetProperty("loaded").GetBoolean())
    Assert.Contains("loaded", p.GetProperty("message").GetString())
    Assert.True(p.GetProperty("seconds").GetDouble() >= 0.0)

[<Fact>]
let ``a prelude with a dotted file name opens as a module path`` () =
    let dir = copyFixture "SampleLib"
    let f = Path.Combine(dir, "lab.setup.fsx")
    File.WriteAllText(f, "let sample = 41\n")
    use s = start ()
    s.Call("load_project", {| path = dir; prelude = f |}) |> ok |> lacks "could not open" |> ignore
    s.Eval "sample" |> ok |> has "val it: int = 41"

[<Fact>]
let ``a prelude whose name needs quoting still opens`` () =
    let dir = copyFixture "SampleLib"
    let f = Path.Combine(dir, "my-helpers.fsx")
    File.WriteAllText(f, "let sample = 42\n")
    use s = start ()
    s.Call("load_project", {| path = dir; prelude = f |}) |> ok |> lacks "could not open" |> ignore
    s.Eval "sample" |> ok |> has "val it: int = 42"

[<Fact>]
let ``load_project structured: a slow prelude reports its own load time`` () =
    let dir = copyFixture "SampleLib"
    let slow = Path.Combine(dir, "slow.fsx")
    File.WriteAllText(slow, "System.Threading.Thread.Sleep 1200\nlet slowValue = 1\n")
    use s = start ()
    let r = s.Call("load_project", {| path = dir; prelude = slow; return_references = true |}) |> ok
    let p = r.Structured.Value.GetProperty("prelude")
    Assert.True(p.GetProperty("loaded").GetBoolean())
    Assert.True(p.GetProperty("seconds").GetDouble() >= 1.0)

[<Fact>]
let ``load_project structured: no prelude is null`` () =
    let dir = copyFixture "SampleLib"
    use s = start ()
    let r = s.Call("load_project", {| path = dir; return_references = true |}) |> ok
    Assert.Equal(System.Text.Json.JsonValueKind.Null, r.Structured.Value.GetProperty("prelude").ValueKind)

// ---------------------------------------------------------------- measure

let measure (s: Server) (expr: string) = s.Call("measure", {| expr = expr |})

let bytesPerCall (r: ToolResult) = r.Structured.Value.GetProperty("bytesPerCall").GetDouble()

[<Fact>]
let ``measure: a list costs more than an array`` () =
    use s = start ()
    let list = measure s "List.init 100 id |> List.sum" |> ok
    let array = measure s "Array.init 100 id |> Array.sum" |> ok
    has " per call · " list
    has " B per call · GCs gen0 " list
    Assert.True(bytesPerCall list > bytesPerCall array, $"list {bytesPerCall list} B, array {bytesPerCall array} B")
    let sc = list.Structured.Value
    Assert.True(sc.GetProperty("medianNs").GetDouble() > 0.0)
    Assert.True(sc.GetProperty("p90Ns").GetDouble() >= sc.GetProperty("medianNs").GetDouble())
    Assert.True(sc.GetProperty("iterations").GetInt64() >= 10L)
    Assert.False(sc.GetProperty("gcServer").GetBoolean())

[<Fact>]
let ``measure: no allocation reads 0 B`` () =
    use s = start ()
    let r = measure s "1 + 1" |> ok
    Assert.True(bytesPerCall r < 1.0, $"1 + 1 allocated {bytesPerCall r} B per call\n{r.Text}")

[<Fact>]
let ``measure: iterations sets the number of calls`` () =
    use s = start ()
    let r = s.Call("measure", {| expr = "Array.zeroCreate<int> 10"; iterations = 500 |}) |> ok
    Assert.Equal(500, r.Structured.Value.GetProperty("iterations").GetInt32())
    has "over 500 calls" r

[<Fact>]
let ``measure: fewer than 10 iterations run 10`` () =
    use s = start ()
    let r = s.Call("measure", {| expr = "1 + 1"; iterations = 3 |}) |> ok
    Assert.Equal(10, r.Structured.Value.GetProperty("iterations").GetInt32())

[<Fact>]
let ``measure: negative iterations run 10`` () =
    use s = start ()
    let r = s.Call("measure", {| expr = "1 + 1"; iterations = -5 |}) |> ok
    Assert.Equal(10L, r.Structured.Value.GetProperty("iterations").GetInt64())

let median (r: ToolResult) = r.Structured.Value.GetProperty("medianNs").GetDouble()

[<Fact>]
let ``measure: the same expression twice reads about the same`` () =
    use s = start ()
    // Whether .NET puts this array on the stack depends on when the JIT gets to it: compare times only.
    let expr = "Array.init 100 id |> Array.sum"
    let a = measure s expr |> ok
    let b = measure s expr |> ok
    let ratio = max (median a) (median b) / min (median a) (median b)
    Assert.True(ratio <= 3.0, $"medians {median a} ns and {median b} ns\n{a.Text}\n{b.Text}")

[<Fact>]
let ``measure: the same allocating expression twice allocates the same`` () =
    use s = start ()
    let expr = "List.init 100 id |> List.sum" // allocates its 100 cells whatever the JIT does
    let a = measure s expr |> ok
    let b = measure s expr |> ok
    Assert.True(abs (bytesPerCall a - bytesPerCall b) < 64.0, $"bytes {bytesPerCall a} and {bytesPerCall b}\n{a.Text}\n{b.Text}")

[<Fact>]
let ``measure: a slow expression fits the default timeout and keeps the session`` () =
    use s = start ()
    s.Eval "let before = 42" |> ok |> ignore
    let r = s.Call("measure", {| expr = "System.Threading.Thread.Sleep 300"; iterations = 10 |}) |> ok
    Assert.Equal(10L, r.Structured.Value.GetProperty("iterations").GetInt64())
    Assert.True(median r >= 250e6, $"median {median r} ns\n{r.Text}")
    s.Eval "before" |> ok |> has "val it: int = 42"

[<Fact>]
let ``measure: a generic struct result needs a type annotation`` () =
    use s = start ()
    measure s "Ok 5" |> failed |> has "add a type annotation"
    let r = measure s "(Ok 5 : Result<int, string>)" |> ok
    Assert.True(bytesPerCall r < 1.0, $"{bytesPerCall r} B per call\n{r.Text}")

[<Fact>]
let ``measure: a struct anonymous record result needs a type annotation`` () =
    use s = start ()
    measure s "struct {| X = None |}" |> failed |> has "add a type annotation"

[<Fact>]
let ``measure: session bindings are usable`` () =
    use s = start ()
    s.Eval "let n = 50" |> ok |> ignore
    measure s "List.init n id" |> ok |> has "per call"

[<Fact>]
let ``measure: a throwing expression is an error and keeps the session`` () =
    use s = start ()
    s.Eval "let n = 50" |> ok |> ignore
    measure s "failwith \"boom\"" |> failed |> has "boom"
    s.Eval "n" |> ok |> has "val it: int = 50"

[<Fact>]
let ``measure: a compile error is an error with the diagnostics`` () =
    use s = start ()
    measure s "undefinedThing + 1" |> failed |> has "(1,1): error FS0039" // positions are the expression's own
    measure s "1 +\n  undefinedThing" |> failed |> has "(2,3): error FS0039"

[<Fact>]
let ``measure: a function value is refused`` () =
    use s = start ()
    measure s "fun x -> x + 1" |> failed |> has "not a function"
    measure s "id" |> failed |> has "not a function"

[<Fact>]
let ``measure: a generic result is measured`` () =
    use s = start ()
    measure s "[]" |> ok |> has "per call"

[<Fact>]
let ``measure: a timeout restarts the session`` () =
    use s = start ()
    let r = s.Call("measure", {| expr = "System.Threading.Thread.Sleep 1000"; timeout_seconds = 2 |}) |> failed
    has "timed out" r
    Assert.True(r.Structured.Value.GetProperty("restarted").GetBoolean())
    s.Eval "1 + 1" |> ok |> has "val it: int = 2"

[<Fact>]
let ``measure: an error that keeps the session has no structured content`` () =
    use s = start ()
    Assert.True((measure s "undefinedThing + 1" |> failed).Structured.IsNone)

[<Fact>]
let ``measure: the note says other threads are not counted`` () =
    use s = start ()
    let r = measure s "1 + 1" |> ok
    Assert.Equal("Allocations on other threads (async, Task, Parallel) are not counted.", r.Structured.Value.GetProperty("note").GetString())

[<Fact>]
let ``measure: nothing new is bound`` () =
    use s = start ()
    s.Eval "let kept = 7\nkept + 1" |> ok |> ignore
    measure s "printfn \"noise\"; kept" |> ok |> lacks "noise"
    s.Call("bindings", (obj ())) |> ok |> lacks "__fsimcp_measure_"
    let r = s.Eval "it" |> ok
    has "val it: int = 8" r
    lacks "noise" r
    lacks "__fsimcp_measure_" r

// ---------------------------------------------------------------- check_project

let checkOn (s: Server) (project: string) (overlays: obj[]) =
    s.Call("check_project", {| project = project; artifacts_path = Path.Combine(project, "..", "artifacts"); overlays = overlays |})

let errors (r: ToolResult) =
    [ for d in r.Structured.Value.GetProperty("diagnostics").EnumerateArray() do
        if d.GetProperty("severity").GetString() = "error" then yield d ]

let where (d: Text.Json.JsonElement) =
    d.GetProperty("path").GetString(), d.GetProperty("line").GetInt32(), d.GetProperty("code").GetString()

let badLibrary = "module SampleLib.Lib\nlet version : int = \"x\"\n"

[<Fact>]
let ``check_project: a clean project has no errors and nothing is written under it`` () =
    let dir = copyFixture "SampleLib"
    use s = start ()
    let r = checkOn s dir [||] |> ok
    Assert.Empty(errors r)
    has "0 errors" r
    Assert.False(Directory.Exists(Path.Combine(dir, "obj")))
    Assert.False(Directory.Exists(Path.Combine(dir, "bin")))

[<Fact>]
let ``check_project: an overlay replaces the file, and the session is untouched`` () =
    let dir = copyFixture "SampleLib"
    use s = start ()
    s.Eval "let kept = 42" |> ok |> ignore
    let r = checkOn s dir [| {| path = Path.Combine(dir, "Library.fs"); content = badLibrary |} |] |> ok
    has "1 errors" r
    has "Library.fs:2:" r
    let e = (errors r).Head
    Assert.Equal(("Library.fs", 2, "FS0001"), where e)
    Assert.Equal(21, e.GetProperty("column").GetInt32())
    s.Eval "kept" |> ok |> has "val it: int = 42"

[<Fact>]
let ``check_project: overlay paths may be relative to the project folder`` () =
    let dir = copyFixture "SampleLib"
    use s = start ()
    let r = checkOn s dir [| {| path = "Library.fs"; content = badLibrary |} |] |> ok
    has "1 errors" r
    Assert.Equal<(string * int * string) list>([ "Library.fs", 2, "FS0001" ], errors r |> List.map where)

[<Fact>]
let ``check_project: an overlay outside the project is checked last`` () =
    let dir = copyFixture "SampleLib"
    use s = start ()
    let r = checkOn s dir [| {| path = "New.fs"; content = "module SampleLib.New\nlet v : int = SampleLib.Lib.version\n" |} |] |> ok
    Assert.Empty(errors r)

[<Fact>]
let ``check_project: an added overlay is checked too`` () =
    let dir = copyFixture "SampleLib"
    use s = start ()
    let r = checkOn s dir [| {| path = "New.fs"; content = "module SampleLib.New\nlet v : string = SampleLib.Lib.version\n" |} |] |> ok
    Assert.Equal<(string * int * string) list>([ "New.fs", 2, "FS0001" ], errors r |> List.map where)

[<Fact>]
let ``check_project: each check sees the current overlays and the files on disk`` () =
    let dir = copyFixture "SampleLib"
    use s = start ()
    checkOn s dir [| {| path = "Library.fs"; content = badLibrary |} |] |> ok |> has "1 errors" // overlaid
    Assert.Empty(errors (checkOn s dir [||] |> ok)) // overlay gone: the file on disk again
    File.WriteAllText(Path.Combine(dir, "Library.fs"), "module SampleLib.Lib\nlet version = 1\nlet bad : string = 2\n")
    let r = checkOn s dir [||] |> ok // edited on disk
    Assert.Equal<(string * int * string) list>([ "Library.fs", 3, "FS0001" ], errors r |> List.map where)

[<Fact>]
let ``check_project works on an up-to-date project`` () =
    let dir = copyFixture "SampleLib"
    use s = start ()
    s.Call("load_project", {| path = dir; artifacts_path = Path.Combine(dir, "..", "artifacts") |}) |> ok |> ignore
    Assert.Empty(errors (checkOn s dir [||] |> ok))
    let r = checkOn s dir [| {| path = "Library.fs"; content = badLibrary |} |] |> ok
    Assert.Equal<(string * int * string) list>([ "Library.fs", 2, "FS0001" ], errors r |> List.map where)

/// Nothing was built for a project: no assembly of it under the artifacts path (a design-time run creates
/// the empty output folders), and no bin/ or obj/ in its folder.
let notBuilt (root: string) (name: string) =
    let artifacts = Path.Combine(root, "artifacts")
    let built = if Directory.Exists artifacts then Directory.GetFiles(artifacts, name + ".dll", SearchOption.AllDirectories) else [||]
    Assert.True(Array.isEmpty built, $"{name} was built: {String.Join(' ', built)}")
    Assert.False(Directory.Exists(Path.Combine(root, name, "bin")), $"bin/ under {name}")
    Assert.False(Directory.Exists(Path.Combine(root, name, "obj")), $"obj/ under {name}")

[<Fact>]
let ``check_project checks a project whose reference was never built`` () =
    let root = copyFixtures [ "SampleLib"; "AppWithRef" ]
    use s = start ()
    let r = checkOn s (Path.Combine(root, "AppWithRef")) [||] |> ok
    Assert.Empty(errors r)
    notBuilt root "SampleLib" // checked from source, not built

[<Fact>]
let ``check_project checks a broken project whose reference was never built`` () =
    let root = copyFixtures [ "SampleLib"; "AppWithRef" ]
    File.WriteAllText(Path.Combine(root, "AppWithRef", "Program.fs"), "module AppWithRef.Program\nlet doubled : string = SampleLib.Lib.version * 2\n")
    use s = start ()
    let r = checkOn s (Path.Combine(root, "AppWithRef")) [||] |> ok
    Assert.Equal<(string * int * string) list>([ "Program.fs", 2, "FS0001" ], errors r |> List.map where)

[<Fact>]
let ``check_project refreshes its arguments after the project file changes`` () =
    let dir = copyFixture "SampleLib"
    use s = start ()
    Assert.Empty(errors (checkOn s dir [||] |> ok))
    let proj = Path.Combine(dir, "SampleLib.fsproj")
    File.WriteAllText(proj, File.ReadAllText(proj).Replace("""<Compile Include="Library.fs" />""", """<Compile Include="Library.fs" /><Compile Include="Extra.fs" />"""))
    File.WriteAllText(Path.Combine(dir, "Extra.fs"), "module SampleLib.Extra\nlet bad : int = \"x\"\n")
    let r = checkOn s dir [||] |> ok
    Assert.Equal<(string * int * string) list>([ "Extra.fs", 2, "FS0001" ], errors r |> List.map where)

[<Fact>]
let ``check_project reports a failed MSBuild run as an error`` () =
    let dir = copyFixture "SampleLib"
    let proj = Path.Combine(dir, "SampleLib.fsproj")
    File.WriteAllText(proj, File.ReadAllText(proj).Replace("13.0.3", "999.0.0-nope"))
    use s = start ()
    // NU1102 when the package source answers, NU1301 offline: either way the arguments could not be read
    checkOn s dir [||] |> failed |> has "Could not get the compiler arguments"

[<Fact>]
let ``check_project uses the artifacts path remembered from load_project`` () =
    let dir = copyFixture "SampleLib"
    let artifacts = Path.Combine(dir, "..", "artifacts")
    use s = start ()
    s.Call("load_project", {| path = dir; artifacts_path = artifacts |}) |> ok |> ignore
    let r = s.Call("check_project", {| project = dir; overlays = [| {| path = "Library.fs"; content = badLibrary |} |] |}) |> ok
    Assert.Equal<(string * int * string) list>([ "Library.fs", 2, "FS0001" ], errors r |> List.map where)
    Assert.False(Directory.Exists(Path.Combine(dir, "obj")), "obj/ under the project")
    Assert.False(Directory.Exists(Path.Combine(dir, "bin")), "bin/ under the project")

[<Fact>]
let ``check_project: a broken referenced project doesn't stop the check`` () =
    let root = copyFixtures [ "SampleLib"; "AppWithRef" ]
    File.AppendAllText(Path.Combine(root, "SampleLib", "Library.fs"), "\nlet broken : int = \"x\"\n")
    use s = start ()
    let r = checkOn s (Path.Combine(root, "AppWithRef")) [||] |> ok
    Assert.Empty(errors r) // AppWithRef uses SampleLib.Lib.version, still declared; SampleLib's error is not ours

[<Fact>]
let ``check_project: a referenced project that can't be read from source falls back to its last build, with a note`` () =
    let root = copyFixtures [ "SampleLib"; "AppWithRef" ]
    let lib = Path.Combine(root, "SampleLib")
    let artifacts = Path.Combine(root, "artifacts")
    use s = start ()
    s.Call("load_project", {| path = lib; artifacts_path = artifacts |}) |> ok |> ignore // builds SampleLib
    let proj = Path.Combine(lib, "SampleLib.fsproj")
    // fails only in a design-time run, which sets SkipCompilerExecution
    File.WriteAllText(proj, File.ReadAllText(proj).Replace("</Project>", """<Target Name="Boom" BeforeTargets="CoreCompile" Condition="'$(SkipCompilerExecution)' == 'true'"><Error Text="boom" /></Target></Project>"""))
    let r = checkOn s (Path.Combine(root, "AppWithRef")) [||] |> ok
    Assert.Empty(errors r)
    Assert.Contains("note: SampleLib.fsproj couldn't be read from source; its last build was used.", r.Text)

[<Fact>]
let ``check_project: a referenced project's disk edit is seen without a build`` () =
    let root = copyFixtures [ "SampleLib"; "AppWithRef" ]
    let app = Path.Combine(root, "AppWithRef")
    use s = start ()
    Assert.Empty(errors (checkOn s app [||] |> ok))
    File.AppendAllText(Path.Combine(root, "SampleLib", "Library.fs"), "\nlet added = 1\n")
    let r = checkOn s app [| {| path = "Program.fs"; content = "module AppWithRef.Program\nlet doubled = SampleLib.Lib.added * 2\n" |} |] |> ok
    Assert.Empty(errors r)
    notBuilt root "SampleLib"

[<Fact>]
let ``check_project: an overlay in a referenced project is used`` () =
    let root = copyFixtures [ "SampleLib"; "AppWithRef" ]
    let lib = Path.Combine(root, "SampleLib", "Library.fs")
    use s = start ()
    let r =
        checkOn s (Path.Combine(root, "AppWithRef"))
            [| {| path = lib; content = File.ReadAllText lib + "\nlet viaOverlay = 2\n" |}
               {| path = "Program.fs"; content = "module AppWithRef.Program\nlet doubled = SampleLib.Lib.viaOverlay * 2\n" |} |]
        |> ok
    Assert.Empty(errors r)

[<Fact>]
let ``check_project: an overlay in a referenced project is used after an earlier check`` () =
    // Notifying the checked project of its own overlay makes FCS re-check the referenced project right
    // then; it must already see the overlays.
    let root = copyFixtures [ "SampleLib"; "AppWithRef" ]
    let lib = Path.Combine(root, "SampleLib", "Library.fs")
    let app = Path.Combine(root, "AppWithRef")
    use s = start ()
    Assert.Empty(errors (checkOn s app [||] |> ok))
    let r =
        checkOn s app
            [| {| path = lib; content = File.ReadAllText lib + "\nlet viaOverlay = 2\n" |}
               {| path = "Program.fs"; content = "module AppWithRef.Program\nlet doubled = SampleLib.Lib.viaOverlay * 2\n" |} |]
        |> ok
    Assert.Empty(errors r)

[<Fact>]
let ``check_project: references are checked from source recursively, through a diamond`` () =
    let root = copyFixtures [ "LibA"; "LibB"; "Chain" ]
    let chain = Path.Combine(root, "Chain")
    use s = start ()
    Assert.Empty(errors (checkOn s chain [||] |> ok))
    for name in [ "LibA"; "LibB" ] do notBuilt root name
    // LibA's new type reaches Chain from source, directly and through LibB. (LibB's own `a + 1` would not
    // do: with a string `a` it is an error whose recovery leaves `b` a string, and Chain's `b + a` compiles.)
    let r =
        checkOn s chain
            [| {| path = Path.Combine(root, "LibA", "A.fs"); content = "module LibA.A\nlet a = \"s\"\n" |}
               {| path = Path.Combine(root, "LibB", "B.fs"); content = "module LibB.B\nlet b = LibA.A.a\n" |}
               {| path = "Program.fs"; content = "module Chain.Program\nlet viaB : int = LibB.B.b\nlet direct : int = LibA.A.a\n" |} |]
        |> ok
    Assert.Equal<(string * int * string) list>([ "Program.fs", 2, "FS0001"; "Program.fs", 3, "FS0001" ], errors r |> List.map where)
    // and LibB's error (b is a string, LibB's error is its own) is not reported: only the checked project's diagnostics
    let r = checkOn s chain [| {| path = Path.Combine(root, "LibA", "A.fs"); content = "module LibA.A\nlet a = \"s\"\n" |} |] |> ok
    Assert.Empty(errors r)

[<Fact>]
let ``check_project: a C# reference still builds`` () =
    let root = copyFixtures [ "CsLib"; "AppWithCs" ]
    use s = start ()
    let r = checkOn s (Path.Combine(root, "AppWithCs")) [||] |> ok
    Assert.Empty(errors r)

[<Fact>]
let ``check_project: a multi-targeted F# reference is checked from source`` () =
    let root = copyFixtures [ "MultiLib"; "AppWithMulti" ]
    let app = Path.Combine(root, "AppWithMulti")
    // Its design-time run starts an MSBuild worker node that outlives the run (node reuse). The server
    // must not wait for that node, even when its streams are the run's own: `dotnet test` sets
    // MSBUILDENSURESTDOUTFORTASKPROCESSES, which makes MSBuild start nodes on its stdout/stderr. A fresh
    // handshake salt keeps an idle node left by another build from being reused instead, so the run
    // starts a node of its own on every machine (as on a fresh CI runner).
    use s =
        (new Server(env = [ "MSBUILDENSURESTDOUTFORTASKPROCESSES", "1"
                            "MSBUILDNODEHANDSHAKESALT", Guid.NewGuid().ToString("N") ])).Start()
    Assert.Empty(errors (checkOn s app [||] |> ok))
    let lib = Path.Combine(root, "MultiLib", "M.fs")
    let r =
        checkOn s app
            [| {| path = lib; content = File.ReadAllText lib + "\nlet viaOverlay = 4\n" |}
               {| path = "Program.fs"; content = "module AppWithMulti.Program\nlet x = MultiLib.M.viaOverlay\n" |} |]
        |> ok
    Assert.Empty(errors r)
    notBuilt root "MultiLib"

/// A path with the symbolic links among its folders resolved (macOS's /var is /private/var).
let rec realDir (d: string) : string =
    match Path.GetDirectoryName d with
    | null -> d
    | parent ->
        let candidate = Path.Combine(realDir parent, Path.GetFileName d)
        match DirectoryInfo(candidate).LinkTarget with
        | null -> candidate
        | target -> realDir (Path.GetFullPath(target, Path.GetDirectoryName candidate))

[<Fact>]
let ``check_project: a referenced project file's edit refreshes the arguments`` () =
    // On the real path: NuGet's no-op check misses a referenced project's change when the project is named
    // through a symbolic link (the temp folder on macOS), so the restore would not bring the package.
    let root = realDir (copyFixtures [ "LibA"; "LibB"; "Chain" ])
    let chain = Path.Combine(root, "Chain")
    use s = start ()
    Assert.Empty(errors (checkOn s chain [||] |> ok))
    // LibB takes a package, which reaches Chain's references transitively: only Chain's own arguments carry it
    let proj = Path.Combine(root, "LibB", "LibB.fsproj")
    File.WriteAllText(proj, File.ReadAllText(proj).Replace("""<ProjectReference Include="../LibA/LibA.fsproj" />""", """<ProjectReference Include="../LibA/LibA.fsproj" /><PackageReference Include="Newtonsoft.Json" Version="13.0.3" />"""))
    let r = checkOn s chain [| {| path = "Program.fs"; content = "module Chain.Program\nlet s = Newtonsoft.Json.JsonConvert.SerializeObject LibB.B.b\n" |} |] |> ok
    Assert.Empty(errors r)

[<Fact>]
let ``check_project: a check cancelled while it builds a C# reference doesn't stop the next one building it`` () =
    let root = copyFixtures [ "CsLib"; "AppWithCs" ]
    let cs = Path.Combine(root, "CsLib")
    // CsLib's build (never its design-time evaluation) says it started, then takes a minute while `slow` exists.
    File.WriteAllText(Path.Combine(cs, "slow"), "")
    File.WriteAllText(
        Path.Combine(cs, "Directory.Build.targets"),
        """<Project>
  <Target Name="FsiMcpTestSlow" BeforeTargets="CoreCompile" Condition="'$(DesignTimeBuild)' != 'true' and Exists('$(MSBuildThisFileDirectory)slow')">
    <Touch Files="$(MSBuildThisFileDirectory)building" AlwaysCreate="true" />
    <Exec Condition="'$(OS)' != 'Windows_NT'" Command="sleep 60" />
    <Exec Condition="'$(OS)' == 'Windows_NT'" Command="powershell -NoProfile -Command Start-Sleep 60" />
  </Target>
</Project>""")
    use s = start ()
    let app = Path.Combine(root, "AppWithCs")
    let id = s.Send("tools/call", {| name = "check_project"; arguments = {| project = app; artifacts_path = Path.Combine(root, "artifacts") |} |})
    let sw = Diagnostics.Stopwatch.StartNew()
    while not (File.Exists(Path.Combine(cs, "building"))) && sw.Elapsed < TimeSpan.FromSeconds 120. do
        Threading.Thread.Sleep 200
    Assert.True(File.Exists(Path.Combine(cs, "building")), "CsLib's build never started")
    s.Notify("notifications/cancelled", {| requestId = id; reason = "budget ran out" |})
    Server.ToToolResult(s.Await(id, "check_project")) |> failed |> has "cancelled"
    File.Delete(Path.Combine(cs, "slow"))
    Assert.Empty(errors (checkOn s app [||] |> ok))

[<Fact>]
let ``a cancelled check_project does not hold up later calls`` () =
    let dir = copyFixture "SampleLib"
    // Make check_project's MSBuild run take a minute.
    File.WriteAllText(
        Path.Combine(dir, "Directory.Build.targets"),
        """<Project>
  <Target Name="FsiMcpTestSlow" BeforeTargets="CoreCompile" Condition="'$(DesignTimeBuild)' == 'true'">
    <Exec Condition="'$(OS)' != 'Windows_NT'" Command="sleep 60" />
    <Exec Condition="'$(OS)' == 'Windows_NT'" Command="powershell -NoProfile -Command Start-Sleep 60" />
  </Target>
</Project>""")
    use s = start ()
    s.Eval "1" |> ok |> ignore // the session is up, so the eval below costs well under a second
    let id = s.Send("tools/call", {| name = "check_project"; arguments = {| project = dir; artifacts_path = Path.Combine(dir, "..", "artifacts") |} |})
    Threading.Thread.Sleep 2000 // inside the MSBuild run
    s.Notify("notifications/cancelled", {| requestId = id; reason = "budget ran out" |})
    let sw = Diagnostics.Stopwatch.StartNew()
    s.Eval "1 + 1" |> ok |> has "val it: int = 2"
    Assert.True(sw.Elapsed < TimeSpan.FromSeconds 10., $"eval waited {sw.Elapsed.TotalSeconds:F1}s behind a cancelled check")
    Server.ToToolResult(s.Await(id, "check_project")) |> failed |> has "cancelled"

// ---------------------------------------------------------------- zero mode

let zeroCheck (s: Server) (code: string) = s.Call("zero_check", {| code = code |})

let zeroDiags (r: ToolResult) =
    [ for d in r.Structured.Value.GetProperty("diagnostics").EnumerateArray() -> d ]

let ruleOf (d: System.Text.Json.JsonElement) = d.GetProperty("rule").GetString()
let codeOf (d: System.Text.Json.JsonElement) = d.GetProperty("code").GetString()
let severityOf (d: System.Text.Json.JsonElement) = d.GetProperty("severity").GetString()

let hasRule (rule: string) (r: ToolResult) =
    let found = zeroDiags r |> List.exists (fun d -> ruleOf d = rule)
    Assert.True(found, $"expected rule {rule} in\n{r.Text}")

[<Fact>]
let ``zero_check: a valid zero snippet has no diagnostics`` () =
    use s = start ()
    let r = zeroCheck s "let xs = [ 1; 2; 3 ] |> List.map (fun x -> x * 2)\nprintfn \"%d\" (List.sum xs)" |> ok
    has "0 errors" r
    Assert.Empty(zeroDiags r)

[<Fact>]
let ``zero_check: %A is refused by the zero compiler and named`` () =
    use s = start ()
    let r = zeroCheck s "printfn \"%A\" [ 1; 2 ]" |> ok
    let diags = zeroDiags r
    Assert.Equal(1, diags.Length)
    Assert.Equal("FS0741", codeOf diags.Head)
    Assert.Equal("zero.reflection.printf-a", ruleOf diags.Head)
    has "reflection" r

[<Fact>]
let ``zero_check: each refused construct yields its named rule`` () =
    use s = start ()
    zeroCheck s "let q = <@ 1 + 1 @>" |> ok |> hasRule "zero.reflection.quotation"
    zeroCheck s "let j = System.Text.Json.JsonSerializer.Serialize 1" |> ok |> hasRule "zero.json.serializer-one-arg"
    zeroCheck s "let r = System.Text.RegularExpressions.Regex.IsMatch(\"a\", \"a\")" |> ok |> hasRule "zero.regex.static"
    zeroCheck s "let d = System.IO.DirectoryInfo(\".\").Exists" |> ok |> hasRule "zero.io.absent"
    zeroCheck s "let p = System.Environment.ProcessId" |> ok |> hasRule "zero.environment.processid"
    zeroCheck s "let p = System.Diagnostics.Process.GetCurrentProcess().Id" |> ok |> hasRule "zero.process.current"

[<Fact>]
let ``zero_check: a .NET-only construct is refused where the ordinary session accepts it`` () =
    // The oracle is the zero03 managed compile of a native target, not ZeroTarget=dotnet: the .NET
    // session accepts reflection, the zero03 compile does not.
    use s = start ()
    s.Eval "typeof<int>.Name" |> ok |> has "Int32"
    let r = zeroCheck s "let n = typeof<int>.Name" |> ok
    hasRule "zero.reflection.type-member" r
    Assert.Equal("zero03-managed-fsc", r.Structured.Value.GetProperty("oracle").GetString())

[<Fact>]
let ``zero_check: try-with outside async or task warns`` () =
    use s = start ()
    let r = zeroCheck s "try\n    failwith \"x\"\nwith e -> printfn \"%s\" e.Message" |> ok
    hasRule "zero.catch.sync" r
    let inside = zeroCheck s "let t = task {\n    try\n        failwith \"x\"\n    with _ -> ()\n    return 1\n}" |> ok
    Assert.DoesNotContain(zeroDiags inside, fun d -> ruleOf d = "zero.catch.sync")

[<Fact>]
let ``zero_check pairs nested handlers with their try`` () =
    use s = start ()
    let catches code =
        zeroCheck s code |> ok |> zeroDiags
        |> List.filter (fun d -> ruleOf d = "zero.catch.sync")
        |> List.map (fun d -> d.GetProperty("line").GetInt32())
    let outer = catches "try\n    try () finally ()\nwith _ -> ()"
    Assert.Equal<int list>([1], outer)
    let inner = catches "try\n    try () with _ -> ()\nfinally ()"
    Assert.Equal<int list>([2], inner)
    Assert.Empty(catches "try\n    match 1 with _ -> ()\nfinally ()")

[<Fact>]
let ``zero_check: ResizeArray gets the pinned SDK's version note`` () =
    use s = start ()
    let r = zeroCheck s "let xs = ResizeArray<int>()\nxs.Add 1" |> ok
    let note = zeroDiags r |> List.find (fun d -> ruleOf d = "zero.resize-array")
    Assert.Equal("note", severityOf note)
    has "0.20.0" r

[<Fact>]
let ``zero_check: an arena escape is the zero compiler's own FS0041`` () =
    use s = start ()
    let code =
        "let frame = Arena.Create(4096un, \"frame\")\nlet xs =\n    arena frame {\n        return [ 1; 2; 3 ]\n    }\nprintfn \"%d\" xs.Length"
    let r = zeroCheck s code |> ok
    let d = zeroDiags r |> List.find (fun d -> codeOf d = "FS0041")
    Assert.Equal("zero.arena.escape", ruleOf d)
    // The message comes from the SDK's FSharp.Control ArenaBuilder, not from a hand-written rule.
    has "ArenaBuilder.Return" r

[<Fact>]
let ``zero_check: a valid arena frame typechecks cleanly`` () =
    use s = start ()
    let code =
        "let frame = Arena.Create(4096un, \"frame\")\nlet total =\n    arena frame {\n        let evens = [ 1 .. 100 ] |> List.map (fun x -> x * 2)\n        return List.sum evens\n    }\nprintfn \"%d\" total"
    let r = zeroCheck s code |> ok
    Assert.DoesNotContain(zeroDiags r, fun d -> severityOf d = "error")

[<Fact>]
let ``zero_check: an arena value stored in an outer ref is linted`` () =
    // A heuristic lint, not the memory model: the compiler cannot see this hole.
    use s = start ()
    let code =
        "let keep = ref []\nlet frame = Arena.Create(4096un, \"frame\")\narena frame {\n    keep.Value <- [ 1; 2; 3 ]\n}"
    zeroCheck s code |> ok |> hasRule "zero.arena.outer-store"

[<Fact>]
let ``zero_check does not run the snippet`` () =
    use s = start ()
    let r = zeroCheck s "printfn \"SIDE EFFECT\"\nlet x = 1" |> ok
    lacks "SIDE EFFECT" r

[<Fact>]
let ``zero_check leaves the ordinary eval and typecheck path unchanged`` () =
    use s = start ()
    s.Eval "let kept = 41" |> ok |> has "val kept: int" |> ignore
    s.Typecheck "let next = kept + 1" |> ok |> has "val next: int" |> ignore
    zeroCheck s "printfn \"%A\" [ 1 ]" |> ok |> ignore
    s.Eval "kept + 1" |> ok |> has "val it: int = 42"

[<Fact>]
let ``zero_run is off unless asked`` () =
    use s = start ()
    s.Call("zero_run", {| code = "printfn \"ran\"" |}) |> failed |> has "allow_run"

[<Fact>]
let ``zero_run builds natively and returns an arena program's output`` () =
    use s = (new Server(env = [ "FSIMCP_ZERO_RUN", "1" ])).Start()
    let code =
        "[<Safety \"the total is an int; nothing from the arena is kept\">]\n[<EntryPoint>]\nlet main _ =\n    let frame = Arena.Create(4096un, \"frame\")\n    let total = arena frame {\n        let evens = [ 1 .. 100 ] |> List.map (fun x -> x * 2)\n        return List.sum evens\n    }\n    printfn \"total %d\" total\n    0"
    let r = s.Call("zero_run", {| code = code; timeout_seconds = 90 |}) |> ok
    has "total 10100" r
    has "exit code 0" r
    Assert.Equal(0, r.Structured.Value.GetProperty("run").GetProperty("exitCode").GetInt32())

[<Fact>]
let ``zero_run returns a failing program's exit code and stderr`` () =
    use s = (new Server(env = [ "FSIMCP_ZERO_RUN", "1" ])).Start()
    let code = "[<EntryPoint>]\nlet main _ =\n    eprintfn \"boom\"\n    printfn \"out\"\n    3"
    let r = s.Call("zero_run", {| code = code; timeout_seconds = 90 |}) |> ok
    let run = r.Structured.Value.GetProperty("run")
    Assert.Equal(3, run.GetProperty("exitCode").GetInt32())
    has "exit code 3" r
    has "boom" r
    has "out" r

[<Fact>]
let ``zero_run drains both full pipes and limits retained output`` () =
    use s = start ()
    let code = "for i in 1 .. 5000 do\n    printf \"0123456789abcdef\"\n    eprintf \"0123456789abcdef\""
    let r = s.Call("zero_run", {| code = code; allow_run = true; timeout_seconds = 90 |}) |> ok
    let run = r.Structured.Value.GetProperty("run")
    Assert.Equal(0, run.GetProperty("exitCode").GetInt32())
    for stream in [ "stdout"; "stderr" ] do
        let text = run.GetProperty(stream).GetString()
        Assert.StartsWith("0123456789abcdef", text)
        Assert.Contains("chars clipped", text)
        Assert.InRange(text.Length, 20000, 20100)

[<Fact>]
let ``load_project refuses a ZeroCSharp.Sdk project`` () =
    let dir = Path.Combine(Path.GetTempPath(), "fsi-mcp-tests", Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory dir |> ignore
    File.WriteAllText(Path.Combine(dir, "Zero.fsproj"), "<Project Sdk=\"ZeroCSharp.Sdk/0.20.0\"></Project>\n")
    use s = start ()
    s.LoadProject dir |> failed |> has "zero_check"
    for declaration in [ "<Sdk Name=\"ZeroCSharp.Sdk\" Version=\"0.20.0\" />"
                         "<Import Project=\"Sdk.props\" Sdk=\"ZeroCSharp.Sdk/0.20.0\" />" ] do
        File.WriteAllText(Path.Combine(dir, "Zero.fsproj"), $"<Project>{declaration}</Project>")
        s.LoadProject dir |> failed |> has "zero_check"

[<Fact>]
let ``load_project accepts an ordinary project mentioning ZeroCSharp.Sdk`` () =
    let dir = copyFixture "SampleLib"
    let path = Path.Combine(dir, "SampleLib.fsproj")
    let note = "<!-- ZeroCSharp.Sdk --><PropertyGroup><Description>ZeroCSharp.Sdk</Description></PropertyGroup>"
    File.WriteAllText(path, File.ReadAllText(path).Replace("</Project>", note + "</Project>"))
    use s = start ()
    s.LoadProject dir |> ok |> has "SampleLib.Lib"

// Put test-only MSBuild targets above the temporary project. A unique cache ensures
// the server must capture the compiler arguments, even after another zero test.
let zeroWithTargets (targets: string) =
    let dir = Directory.CreateTempSubdirectory("fsi-mcp-zero-").FullName
    File.WriteAllText(Path.Combine(dir, "Directory.Build.targets"), $"<Project>{targets}</Project>")
    dir, (new Server(env = [ "FSIMCP_ZERO_CACHE", dir ])).Start()

[<Fact>]
let ``zero_run stops when the compiler exits without a diagnostic`` () =
    let dir, server =
        zeroWithTargets """<Target Name="UseBrokenCompiler" AfterTargets="CoreCompile">
          <PropertyGroup>
            <DotnetFscCompilerPath>$(MSBuildThisFileDirectory)broken.dll</DotnetFscCompilerPath>
          </PropertyGroup>
        </Target>"""
    use s = server
    File.WriteAllText(Path.Combine(dir, "broken.dll"), "not a compiler")
    let r = s.Call("zero_run", {| code = "printfn \"no\""; allow_run = true |}) |> failed
    has "zero compiler failed (exit" r
    Assert.Equal(Text.Json.JsonValueKind.Null, r.Structured.Value.GetProperty("run").ValueKind)

[<Fact>]
let ``zero_run observes cancellation and the requested build timeout`` () =
    let dir, server =
        zeroWithTargets """<Target Name="FsiMcpSlowNative" BeforeTargets="CoreCompile" Condition="'$(DesignTimeBuild)' != 'true'">
            <WriteLinesToFile File="$(MSBuildThisFileDirectory)building" Lines="started" />
            <Exec Condition="'$(OS)' != 'Windows_NT'" Command="sleep 60" />
            <Exec Condition="'$(OS)' == 'Windows_NT'" Command="powershell -NoProfile -Command Start-Sleep 60" />
        </Target>"""
    use s = server
    let code = "printfn \"test\""
    zeroCheck s code |> ok |> ignore
    let args = {| code = code; allow_run = true; timeout_seconds = 45 |}
    let id = s.Send("tools/call", {| name = "zero_run"; arguments = args |})
    let started () = File.Exists(Path.Combine(dir, "building"))
    Assert.True(Threading.SpinWait.SpinUntil(started, TimeSpan.FromSeconds 30.), "native build never started")
    s.Notify("notifications/cancelled", {| requestId = id; reason = "stop build" |})
    Server.ToToolResult(s.Await(id, "zero_run", TimeSpan.FromSeconds 10.)) |> failed |> has "cancelled"
    s.Eval "6 * 7" |> ok |> has "val it: int = 42"
    s.Call("zero_run", {| args with timeout_seconds = 5 |}) |> failed |> has "native zero build timed out after 5s"

[<Fact>]
let ``scratch eval uses loaded packages without sharing bindings or restarting on timeout`` () =
    let dir = copyFixture "SampleLib"
    use s = start ()
    s.LoadProject dir |> ok |> ignore
    s.Eval "let mine = 42" |> ok |> ignore
    let run code seconds = s.Call("eval", {| code = code; scratch = true; timeout_seconds = seconds; return_structured = true |})
    run "mine" 15 |> failed |> has "FS0039"
    run "let mine = 1\nSampleLib.Lib.roundTrip [|mine|]" 15 |> ok |> has "[|1|]"
    let noisy = run "printfn \"%s\" (String.replicate 1000000 \"x\")" 15 |> ok
    has "clipped" noisy
    Assert.True(noisy.Text.Length < 13000)
    let r = run "while true do ()" 2 |> failed
    has "timed out" r
    Assert.False(r.Structured.Value.GetProperty("restarted").GetBoolean())
    let id = s.Send("tools/call", {| name = "eval"; arguments = {| code = "while true do ()"; scratch = true |} |})
    System.Threading.Thread.Sleep 250
    s.Notify("notifications/cancelled", {| requestId = id |})
    s.Await(id, "tools/call") |> Server.ToToolResult |> failed |> has "cancelled"
    s.Eval "mine" |> ok |> has "= 42"

[<Fact>]
let ``file typecheck sees private helpers and never executes or changes the file`` () =
    let dir = copyFixture "SampleLib"
    let lib = Path.Combine(dir, "Library.fs")
    File.AppendAllText(lib, "\nlet private helper = version + 1\n")
    let before = File.ReadAllText lib
    let marker = Path.Combine(dir, "marker")
    use s = start ()
    let check file code = s.Call("typecheck", {| project = dir; file = file; code = code |})
    check "Library.fs" $"do System.IO.File.WriteAllText(@\"{marker}\", string helper)" |> ok |> has "0 errors"
    check lib "let bad: string = helper" |> failed |> has "FS0001"
    File.WriteAllText(Path.Combine(dir, "Other.fs"), "module Other")
    check "Other.fs" "let x = 1" |> failed |> has "Not a compiled source"
    Assert.False(File.Exists marker)
    Assert.Equal(before, File.ReadAllText lib)
    s.Eval "helper" |> failed |> has "FS0039"

[<Fact>]
let ``session warns for newer referenced sources without replacing live state`` () =
    let root = copyFixtures [ "SampleLib"; "AppWithRef" ]
    use s = start ()
    let r = s.Call("load_project", {| path = Path.Combine(root, "AppWithRef"); return_references = true |}) |> ok
    lacks "stale session" r
    let sc = r.Structured.Value
    Assert.True(sc.GetProperty("buildTimeMs").GetInt64() > 0L)
    s.Eval "let keepMe = 99" |> ok |> ignore
    File.AppendAllText(Path.Combine(root, "SampleLib", "Library.fs"), "\nlet newer = 0\n")
    let answer = s.Eval "keepMe" |> ok
    has "stale session" answer
    has "Library.fs" answer
    has "= 99" answer
