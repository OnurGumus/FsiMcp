/// The MCP server: newline-delimited JSON-RPC on stdin/stdout. It resolves projects with MSBuild and owns
/// the worker process that hosts F# Interactive.
module FsiMcp.Server

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.IO.Pipes
open System.Reflection
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open FsiMcp.Text
open FsiMcp.ProjectResolver

let version =
    let a = Assembly.GetExecutingAssembly()
    match a.GetCustomAttribute<AssemblyInformationalVersionAttribute>() with
    | null -> string (a.GetName().Version)
    | v -> v.InformationalVersion.Split('+').[0]

/// How to start this same program again: the tool shim / apphost, or `dotnet FsiMcp.dll`.
let private selfCommand () =
    let entry = Assembly.GetEntryAssembly().Location
    let pp = Environment.ProcessPath
    if Path.GetFileNameWithoutExtension(pp).Equals("dotnet", StringComparison.OrdinalIgnoreCase) then pp, [ entry; "--worker" ]
    else pp, [ "--worker" ]

type private WorkerProc(cwd: string, log: TextWriter, env: (string * string) list) =
    // Native libraries and Console.OpenStandardOutput bypass Console.SetOut. Only the
    // worker's protocol writer gets the write end of this pipe.
    let pipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable)
    let p =
        let exe, args = selfCommand ()
        let psi = ProcessStartInfo(exe)
        for a in args do psi.ArgumentList.Add a
        psi.ArgumentList.Add(pipe.GetClientHandleAsString())
        psi.UseShellExecute <- false
        psi.RedirectStandardInput <- true
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        psi.StandardInputEncoding <- UTF8Encoding(false)
        psi.WorkingDirectory <- cwd
        for k, v in env do
            psi.Environment[k] <- v
        try
            let child = Process.Start psi
            pipe.DisposeLocalCopyOfClientHandle()
            child
        with _ ->
            pipe.Dispose()
            reraise()
    let replies = new StreamReader(pipe, UTF8Encoding(false))
    // Only fatal runtime messages (e.g. "Stack overflow." + the repeating frame) reach the worker's real stderr.
    let crash = ResizeArray<string>()
    do
        // Drain even unterminated or binary output without buffering it in memory.
        p.StandardOutput.BaseStream.CopyToAsync(Stream.Null) |> ignore
        let stderr = p.StandardError
        let t =
            Thread(
                ThreadStart(fun () ->
                    let mutable l = stderr.ReadLine()
                    while not (isNull l) do
                        log.WriteLine("[worker] " + l)
                        lock crash (fun () -> if crash.Count < 8 then crash.Add l)
                        l <- stderr.ReadLine())
            )
        t.IsBackground <- true
        t.Start()

    /// None = no answer within the timeout (or cancelled).
    member this.Request(msg: obj, timeout: TimeSpan, ct: CancellationToken) : (string * bool) option =
        this.RequestRaw(msg, timeout, ct) |> Option.map (fun (t, e, _) -> t, e)

    /// Like Request, plus the reply's whole JSON object (None when the worker died without replying).
    member _.RequestRaw(msg: obj, timeout: TimeSpan, ct: CancellationToken) : (string * bool * JsonElement option) option =
        writeLine p.StandardInput msg
        let read = replies.ReadLineAsync()
        if Task.WaitAny([| read :> Task; Task.Delay(timeout, ct) |]) <> 0 then None
        else
            match read.Result with
            | null ->
                p.WaitForExit(2000) |> ignore
                Thread.Sleep 100 // let the stderr pump catch the crash message
                let exitCode = if p.HasExited then string p.ExitCode else "?"
                let detail = lock crash (fun () -> String.Join("\n", crash))
                Some(
                    $"The worker process died (exit code {exitCode}). State is lost; the next call starts a fresh session.\n{detail}"
                        .TrimEnd(),
                    true,
                    None
                )
            | line ->
                use d = JsonDocument.Parse line
                Some(str d.RootElement "text", d.RootElement.GetProperty("isError").GetBoolean(), Some(d.RootElement.Clone()))

    member _.Alive = not p.HasExited
    member _.Pid = p.Id

    member _.Kill() =
        try
            p.Kill(true)
            p.WaitForExit(5000) |> ignore // release file handles before the snapshot is deleted
        with _ -> ()
        replies.Dispose()
        p.Dispose()

/// What a tool call returns: the text, the error flag, and optionally machine-readable `structuredContent`.
type private ToolOutput = { Text: string; IsError: bool; Structured: obj option }

let private plain (text: string, isError: bool) = { Text = text; IsError = isError; Structured = None }

/// The text form of a zero check/run result; the record itself is the structured content.
let private zeroOutput (r: ZeroCheck.ZeroResult) =
    let sb = StringBuilder()
    let what = if r.Oracle = "zero03-managed-fsc" then "zero03 managed compile" else r.Oracle
    sb.AppendLine($"zero {r.SdkVersion} · {what} · {r.ElapsedMs:F0} ms: {r.Errors} errors, {r.Warnings} warnings, {r.Notes} notes")
    |> ignore
    for d in r.Diagnostics do
        let where = if d.Path = "" then "" else $"{d.Path}:{d.Line}:{d.Column} "
        sb.AppendLine($"{where}{d.Severity} {d.Code} [{d.Rule}] {d.Message}") |> ignore
        if d.Explanation <> "" then sb.AppendLine($"  why: {d.Explanation}") |> ignore
    match r.Run with
    | :? ZeroCheck.ZeroRun as run ->
        let timed = if run.TimedOut then " (timed out)" else ""
        sb.AppendLine($"run: exit code {run.ExitCode}{timed}") |> ignore
        if run.Stdout.Trim() <> "" then
            sb.AppendLine("stdout:") |> ignore
            sb.Append run.Stdout |> ignore
            if not (run.Stdout.EndsWith "\n") then sb.AppendLine() |> ignore
        if run.Stderr.Trim() <> "" then
            sb.AppendLine("stderr:") |> ignore
            sb.AppendLine(run.Stderr.TrimEnd()) |> ignore
    | _ -> ()
    match r.Error with
    | :? string as e -> sb.AppendLine($"error: {e}") |> ignore
    | _ -> ()
    { Text = sb.ToString().TrimEnd()
      IsError = not (isNull r.Error)
      Structured = Some(box r) }

type private Front(log: TextWriter) =
    let cwd = Environment.CurrentDirectory
    let mutable loaded: Resolved option = None
    let mutable loadedWriteTime = DateTime.MinValue
    let mutable snapshotDir: string option = None
    let mutable worker: WorkerProc option = None
    // Remembered across load_project / reset / timeout restarts until changed.
    let mutable prelude: string option = None
    let mutable gcServer = false
    let mutable artifactsPath: string option = None
    let mutable extraEnv: (string * string) list = []
    // The prelude's outcome in the session spawn() last started; None = no prelude.
    let mutable preludeOutcome: (bool * string * float) option = None
    let mutable lastSurface: (string * string list) option = None
    // check_project runs here in the server process, never in the worker.
    let checker = lazy (ProjectChecker.Checker())
    // zero checks run in the server process too; the checker owns a throw-away zero project.
    let zero = lazy (new ZeroCheck.Checker())

    let workerEnv () =
        (if gcServer then [ "DOTNET_gcServer", "1" ] else []) @ extraEnv

    let kill () =
        worker |> Option.iter (fun w -> w.Kill())
        worker <- None

    let initialization preludePath =
        let refs, native =
            match loaded with
            | Some r -> r.Managed, r.Native |> List.map (fun (a, b) -> [| a; b |])
            | None -> [], []
        let compiler = loaded |> Option.bind (fun r -> r.ProjectCompiler) |> Option.defaultValue ""
        {| op = "init"; refs = refs; native = native; projectCompiler = compiler; prelude = preludePath |}

    let spawn () : Result<string, string> =
        kill ()
        let w = WorkerProc(cwd, log, workerEnv ())
        let init = initialization (Option.defaultValue "" prelude)
        preludeOutcome <- None
        match w.RequestRaw(init, TimeSpan.FromSeconds 120., CancellationToken.None) with
        | Some(text, false, root) ->
            worker <- Some w
            preludeOutcome <-
                root
                |> Option.bind (fun r ->
                    match r.TryGetProperty "prelude" with
                    | true, p when p.ValueKind = JsonValueKind.Object ->
                        Some(p.GetProperty("loaded").GetBoolean(), str p "message", p.GetProperty("seconds").GetDouble())
                    | _ -> None)
            Ok text
        | Some(text, true, _) ->
            w.Kill()
            Error text
        | None ->
            w.Kill()
            Error "worker did not start within 120 s"

    let ensure () =
        match worker with
        | Some w when w.Alive -> Ok w
        | _ -> spawn () |> Result.map (fun _ -> worker.Value)

    /// The reply text and error flag, the worker's reply object (when it sent one), whether this call
    /// lost the session (timeout or crash), and the time the request took (ms; a restart after it is not
    /// counted).
    let requestFull (msg: obj) (timeout: TimeSpan) (ct: CancellationToken) =
        let startSw = Stopwatch.StartNew()
        match ensure () with
        | Error e -> ($"Could not start the F# session: {e}", true), None, false, startSw.Elapsed.TotalMilliseconds
        | Ok w ->
            let sw = Stopwatch.StartNew()
            let reply = w.RequestRaw(msg, timeout, ct)
            let elapsedMs = sw.Elapsed.TotalMilliseconds
            match reply with
            | Some(text, isError, root) ->
                if root.IsNone || not w.Alive then kill ()
                (text, isError), root, root.IsNone, elapsedMs
            | None ->
                let why = if ct.IsCancellationRequested then "was cancelled" else $"timed out after {timeout.TotalSeconds:F0}s"
                let restart =
                    match spawn () with
                    | Ok t ->
                        let refs = if loaded.IsSome then "; project references re-applied" else ""
                        $"A fresh session is ready ({t}{refs}). All earlier bindings are lost."
                    | Error e -> $"Restarting failed: {e}"
                ($"Evaluation {why}; the worker process was killed. {restart}", true), None, true, elapsedMs

    let request (msg: obj) (timeout: TimeSpan) (ct: CancellationToken) =
        let r, _, _, _ = requestFull msg timeout ct
        r

    // Compare to the actual loaded output, even on reset or a no-build load.
    member _.WarnIfStale(output: ToolOutput) =
        match loaded with
        | Some r ->
            match r.Sources |> List.tryFind (fun f -> not (File.Exists f) || File.GetLastWriteTimeUtc f > loadedWriteTime) with
            | Some f ->
                { output with Text = $"Warning: stale session. {f} changed since the loaded build. Use load_project to refresh.\n{output.Text}" }
            | None -> output
        | None -> output

    member _.Warm() = ensure () |> ignore

    member _.Shutdown() =
        kill ()
        snapshotDir |> Option.iter Snapshot.delete
        if zero.IsValueCreated then (zero.Value :> IDisposable).Dispose()

    // A scratch run shares only the immutable assembly snapshot and environment. In
    // particular, do not replay a potentially side-effecting prelude just to run a probe.
    member private _.Scratch(code: string, timeoutSeconds: int, ct: CancellationToken) =
        ct.ThrowIfCancellationRequested()
        let sw = Stopwatch.StartNew()
        let timeout = TimeSpan.FromSeconds(float (Math.Clamp(timeoutSeconds, 1, 120)))
        let w = WorkerProc(cwd, log, workerEnv ())
        try
            let send msg =
                let left = timeout - sw.Elapsed
                if left <= TimeSpan.Zero || ct.IsCancellationRequested then None else w.RequestRaw(msg, left, ct)
            let result =
                match send (initialization "") with
                | Some(_, false, _) -> send {| op = "eval"; code = code |}
                | other -> other
            let text, error, root =
                match result with
                | None when ct.IsCancellationRequested -> "Scratch evaluation was cancelled.", true, None
                | None -> $"Scratch evaluation timed out after {timeout.TotalSeconds:F0}s.", true, None
                | Some(_, _, None) -> "The scratch worker exited before replying.", true, None
                | Some(t, e, r) -> clip 12000 t, e, r
            (text, error), root, false, sw.Elapsed.TotalMilliseconds
        finally
            w.Kill()

    member this.Eval(code: string, timeoutSeconds: int, returnStructured: bool, scratch: bool, ct) =
        let (text, isError), root, restarted, requestMs =
            if scratch then this.Scratch(code, timeoutSeconds, ct)
            else requestFull {| op = "eval"; code = code |} (TimeSpan.FromSeconds(float timeoutSeconds)) ct
        if not returnStructured then plain (text, isError)
        else
            let stats = root |> Option.bind (fun r -> match r.TryGetProperty "stats" with | true, st -> Some st | _ -> None)
            let num (name: string) = stats |> Option.map (fun st -> st.GetProperty(name).GetDouble()) |> Option.defaultValue 0.0
            // A lost session has no stats from the worker: report the wall time until it was lost (not the
            // restart after it), and zero for the rest.
            let elapsed = if stats.IsSome then num "elapsedMs" else requestMs
            { Text = text
              IsError = isError
              Structured =
                Some(
                    box
                        {| ok = not isError
                           restarted = restarted
                           stats =
                            {| elapsedMs = elapsed
                               allocatedBytes = num "allocatedBytes"
                               gen0 = int (num "gen0")
                               gen1 = int (num "gen1")
                               gen2 = int (num "gen2") |} |}
                ) }

    member _.Typecheck(code: string, ct) =
        request {| op = "typecheck"; code = code |} (TimeSpan.FromSeconds 120.) ct |> plain

    member _.Reset(newPrelude: string option) =
        newPrelude |> Option.iter (fun p -> prelude <- (if p = "" then None else Some(Path.GetFullPath p)))
        match spawn () with
        | Ok t ->
            let refs =
                match loaded with
                | Some r -> $", referencing {Path.GetFileName r.ProjectFile} ({r.Managed.Length} assemblies, not rebuilt)"
                | None -> ""
            plain ($"Fresh session ({t}{refs}).", false)
        | Error e -> plain (e, true)

    member _.LoadProject(path: string, build: bool, configuration: string, newPrelude: string option, newGcServer: bool option, newArtifactsPath: string option, newEnv: (string * string) list option, returnReferences: bool) =
        newPrelude |> Option.iter (fun p -> prelude <- (if p = "" then None else Some(Path.GetFullPath p)))
        newGcServer |> Option.iter (fun g -> gcServer <- g)
        newArtifactsPath |> Option.iter (fun p -> artifactsPath <- (if p = "" then None else Some(Path.GetFullPath p)))
        newEnv |> Option.iter (fun e -> extraEnv <- e)
        let sw = Stopwatch.StartNew()
        let resolveForLoad (p: string) =
            if ZeroCheck.isZeroProject p then
                Error $"'{p}' is a ZeroCSharp.Sdk project: it builds for zero's runtime, not for the F# Interactive session, so load_project cannot load it. Use zero_check to check zero F# snippets, or zero_run to build and run one natively."
            else
                resolveProject p build configuration artifactsPath
        match findProjectFile path |> Result.bind resolveForLoad with
        | Error e -> plain (e, true) // keep the current session alive
        | Ok r ->
            let resolveSecs = sw.Elapsed.TotalSeconds
            let stableRefs = r.EditorRefs // not snapshot copies: these paths outlive the next load
            let dir, copies = Snapshot.create r.Built
            let swap p = Map.tryFind p copies |> Option.defaultValue p
            loadedWriteTime <- File.GetLastWriteTimeUtc(swap r.TargetPath)
            loaded <- Some { r with Managed = List.map swap r.Managed; ProjectCompiler = Option.map swap r.ProjectCompiler }
            let previous = snapshotDir
            snapshotDir <- Some dir
            let started = spawn () // kills the previous worker first
            previous |> Option.iter Snapshot.delete
            match started with
            | Error e -> plain ($"Resolved {r.Managed.Length} assemblies but the session failed to start:\n{e}", true)
            | Ok t ->
                let surface = publicSurface r.TargetPath
                let sb = StringBuilder()
                let line (s: string) = sb.Append(s).Append('\n') |> ignore
                let what = if build then $"{configuration} build + resolve" else "resolve (no build)"
                // `t` is the worker's ready line, then (with a prelude) the prelude's own line
                let ready, preludeLine =
                    match t.IndexOf '\n' with
                    | -1 -> t, ""
                    | i -> t.Substring(0, i), t.Substring(i + 1)
                line $"Loaded {Path.GetFileName r.ProjectFile}: {what} {resolveSecs:F1}s, session {ready}. References {r.Managed.Length} assemblies, {r.Native.Length} native libs."
                if preludeLine <> "" then line preludeLine
                line $"Output: {r.TargetPath}"
                for n in r.Notes do line n
                match lastSurface with
                | Some(p, s) when p = r.ProjectFile && s = surface ->
                    line $"Public top-level types/modules: unchanged ({surface.Length})."
                | _ ->
                    line $"Public top-level types/modules in {Path.GetFileName r.TargetPath} ({surface.Length}):"
                    sb.Append(clip 3000 (String.Join("\n", surface))) |> ignore
                lastSurface <- Some(r.ProjectFile, surface)
                { Text = sb.ToString().TrimEnd()
                  IsError = false
                  Structured =
                    if returnReferences then
                        let prelude =
                            match preludeOutcome with
                            | Some(loaded, message, seconds) -> box {| loaded = loaded; message = message; seconds = seconds |}
                            | None -> null
                        Some(box {| references = Array.ofList stableRefs
                                    sources = Array.ofList r.Sources
                                    buildTimeMs = DateTimeOffset(loadedWriteTime).ToUnixTimeMilliseconds()
                                    targetPath = r.TargetPath
                                    prelude = prelude |})
                    else None }

    /// Type-check a project (with overlays) in the server process; the session is untouched.
    member _.CheckProject(path: string, configuration: string, argArtifactsPath: string option, overlays: (string * string) list, ct: CancellationToken, ?fileCheck: bool) =
        let cancelled = plain ("check_project was cancelled.", true)
        if ct.IsCancellationRequested then cancelled else // gave up on while it waited for the gate
        let artifacts =
            match argArtifactsPath with
            | Some "" -> None
            | Some p -> Some(Path.GetFullPath p)
            | None -> artifactsPath
        match (try findProjectFile path |> Result.bind (fun p -> checker.Value.Check(p, configuration, artifacts, overlays, ct, ?requireExisting = fileCheck)) |> Some
               with :? OperationCanceledException when ct.IsCancellationRequested -> None) with
        | None -> cancelled
        | Some(Error e) -> plain (e, true)
        | Some(Ok diags) ->
            let count s = diags |> List.filter (fun (d: ProjectChecker.Diagnostic) -> d.Severity = s) |> List.length
            let oneLine (m: string) = String.Join(" ", m.Split([| ' '; '\n'; '\r'; '\t' |], StringSplitOptions.RemoveEmptyEntries))
            let lines =
                [ for d in diags -> $"{d.Path}:{d.Line}:{d.Column} {d.Severity} {d.Code} {oneLine d.Message}" ]
            let errors, warnings = count "error", count "warning"
            let notes = [ for n in checker.Value.Notes -> $"note: {n}" ]
            { Text = clip 20000 (String.Join("\n", $"{errors} errors, {warnings} warnings" :: notes @ lines))
              IsError = defaultArg fileCheck false && errors > 0
              Structured = Some(box {| diagnostics = Array.ofList diags |}) }

    member this.TypecheckFile(project: string, file: string, code: string, artifacts, ct) =
        match findProjectFile project with
        | Error e -> plain (e, true)
        | Ok p ->
            let full = Path.GetFullPath(file, Path.GetDirectoryName p)
            if not (full.EndsWith(".fs", StringComparison.OrdinalIgnoreCase) && File.Exists full) then
                plain ($"Expected an existing .fs file: {full}", true)
            else
                let overlay = full, File.ReadAllText(full) + "\n" + code + "\n"
                this.CheckProject(p, "Debug", artifacts, [ overlay ], ct, fileCheck = true)

    member _.Bindings(ct) = request {| op = "bindings" |} (TimeSpan.FromSeconds 60.) ct |> plain

    member _.CheckQuotation(op: string, expr: string, post: string, budgetMs: int, ct: CancellationToken) =
        let failure status message restarted =
            { Text = message; IsError = true
              Structured = Some(box {| status = status; reason = message; inputs = Array.empty<string>; restarted = restarted |}) }
        if String.IsNullOrWhiteSpace expr then failure "invalid" "Provide a typed quotation in expr." false
        elif op = "mutate_quotation" && String.IsNullOrWhiteSpace post then failure "invalid" "Provide a typed postcondition." false
        elif budgetMs < 1 || budgetMs > 120000 then failure "invalid" "budget_ms must be between 1 and 120000." false
        elif ct.IsCancellationRequested then failure "unresolved" $"{op} was cancelled." false
        else
            // Allow compilation, tool discovery and the library's five-second
            // shutdown grace before enforcing the worker's hard deadline.
            let (text, isError), root, restarted, _ =
                requestFull {| op = op; expr = expr; postcondition = post; budget_ms = budgetMs |}
                    (TimeSpan.FromMilliseconds(float (budgetMs + QuotationProof.discoveryMs) + 15000.)) ct
            match root |> Option.bind (fun r -> match r.TryGetProperty "proof" with true, v -> Some v | _ -> None) with
            | Some proof -> { Text = text; IsError = isError; Structured = Some(box proof) }
            | None -> failure "unresolved" text restarted

    /// Time and allocations per call of an expression, measured in the worker.
    member _.Measure(expr: string, iterations: int, timeoutSeconds: int, ct) =
        let (text, isError), root, restarted, _ =
            requestFull {| op = "measure"; expr = expr; iterations = iterations |} (TimeSpan.FromSeconds(float timeoutSeconds)) ct
        match root |> Option.bind (fun r -> match r.TryGetProperty "measure" with | true, m -> Some m | _ -> None) with
        | None when restarted -> { Text = text; IsError = isError; Structured = Some(box {| restarted = true |}) }
        | None -> plain (text, isError)
        | Some m ->
            let num (name: string) = m.GetProperty(name).GetDouble()
            let count (name: string) = m.GetProperty(name).GetInt32()
            { Text = text
              IsError = isError
              Structured =
                Some(
                    box
                        {| medianNs = num "medianNs"
                           p90Ns = num "p90Ns"
                           bytesPerCall = num "bytesPerCall"
                           gen0 = count "gen0"
                           gen1 = count "gen1"
                           gen2 = count "gen2"
                           iterations = m.GetProperty("iterations").GetInt64()
                           gcServer = m.GetProperty("gcServer").GetBoolean()
                           note = "Allocations on other threads (async, Task, Parallel) are not counted." |}
                ) }

    /// Evaluate `code` while the server records the worker; append a CPU or allocation profile.
    member _.Profile(code: string, mode: Profiler.Mode, top: int, timeoutSeconds: int, ct) =
        match ensure () with
        | Error e -> plain ($"Could not start the F# session: {e}", true)
        | Ok w ->
            let attempt =
                try
                    Ok(Profiler.record w.Pid mode (fun () -> request {| op = "eval"; code = code |} (TimeSpan.FromSeconds(float timeoutSeconds)) ct))
                with e ->
                    Error $"Could not attach the profiler to the worker (pid {w.Pid}): {e.Message}"
            match attempt with
            | Error e -> plain (e, true)
            | Ok((text, isError), trace) ->
                let report =
                    try Profiler.analyze mode trace top
                    with e -> $"(could not analyse the trace: {e.Message})"
                let label = match mode with Profiler.Cpu -> "cpu" | Profiler.Alloc -> "alloc"
                plain ($"{text}\n\n--- profile ({label}) ---\n{report}", isError)

    /// Check a snippet against zero's compile-time subset; the session is untouched.
    member _.ZeroCheck(code: string, timeoutSeconds: int, ct) =
        zeroOutput (zero.Value.Check(code, timeoutSeconds, ct))

    /// Opt-in: build the snippet natively with the zero SDK and run it once.
    member _.ZeroRun(code: string, timeoutSeconds: int, ct) =
        zeroOutput (zero.Value.Run(code, timeoutSeconds, ct))

let private toolsJson =
    JsonDocument.Parse(
        """
[
  { "name": "eval",
    "description": "Evaluate F# code in a persistent F# Interactive session (like dotnet fsi). Bindings, types, opens and #r persist across calls until reset/load_project. Returns printed output, `val x: T` for each binding (types only; evaluate an expression to see a value), `val it: T = value` for a trailing expression, and compiler diagnostics; slow or allocation-heavy evals end with a [time · bytes allocated · GC counts] line. Captures printfn and Console.Out. Raw stdout from native libraries or Console.OpenStandardOutput() is discarded. If a failure is silent, check the library's logs or route them to Console.Out. Values print with limits and long output is clipped: project the fields you need (List.map) instead of printing large records. Expensive results stay in memory, so bind them once and inspect them in later calls. An eval that fails keeps NOTHING from it (bindings, opens, #load), so put a #load in its own eval. Do not end code with ;;",
    "inputSchema": { "type": "object", "properties": {
        "code": { "type": "string", "description": "F# code: declarations, expressions, #r/#load/open directives" },
        "timeout_seconds": { "type": "integer", "description": "Kill the session after this many seconds (default 120); state is lost" },
        "scratch": { "type": "boolean", "description": "Run once in a disposable worker with the loaded project references and environment, without prelude or live bindings. Timeout includes startup (default 30s, max 120s). Does not isolate external effects." },
        "return_structured": { "type": "boolean", "description": "Also return the outcome and cost as structured content: ok, restarted, stats (elapsedMs, allocatedBytes, gen0, gen1, gen2). restarted: the session was lost (timeout or crash); stats are then the wall time and zeros" } },
      "required": ["code"] } },
  { "name": "typecheck",
    "description": "Type-check F# code against the current session (loaded project + earlier bindings) WITHOUT running it or binding anything. Returns inferred signatures, or compiler diagnostics.",
    "inputSchema": { "type": "object", "properties": {
        "code": { "type": "string" },
        "file": { "type": "string", "description": "Check code appended in memory to this compiled .fs file (absolute or relative to project), using the project on disk instead of session bindings. Returns project diagnostics. Requires project." },
        "project": { "type": "string", "description": "Project for file mode, e.g. the test .fsproj" },
        "artifacts_path": { "type": "string", "description": "As for check_project in file mode" } }, "required": ["code"] } },
  { "name": "reset",
    "description": "Discard all session state (bindings, opens, loaded assemblies) by starting a fresh session process; keeps the references and prelude from the last load_project without rebuilding.",
    "inputSchema": { "type": "object", "properties": {
        "prelude": { "type": "string", "description": "Change the prelude script (see load_project); \"\" removes it" } } } },
  { "name": "bindings",
    "description": "List what the session has bound so far (name: type).",
    "inputSchema": { "type": "object", "properties": {} } },
  { "name": "profile",
    "description": "Evaluate F# code like eval (same session, bindings persist) while recording a profile of it: mode cpu (default) = top methods by self time plus your code by total time, counting only threads running managed code; mode alloc = bytes allocated by type and by the nearest frame in your code. Use it to find where time or garbage goes before optimising.",
    "inputSchema": { "type": "object", "properties": {
        "code": { "type": "string", "description": "F# code to evaluate and profile" },
        "mode": { "type": "string", "enum": ["cpu", "alloc"], "description": "cpu (default) or alloc" },
        "top": { "type": "integer", "description": "Rows per table (default 15)" },
        "timeout_seconds": { "type": "integer", "description": "As for eval (default 120)" } },
      "required": ["code"] } },
  { "name": "load_project",
    "description": "Build a .fsproj/.csproj and start a fresh session referencing its output assembly and full runtime closure (NuGet packages, project references, native libs, ASP.NET Core shared framework), so its modules can be opened and called from eval. Call again after editing the project's source: the new session sees the rebuilt code. Lists the assembly's public top-level modules (again only when they change).",
    "inputSchema": { "type": "object", "properties": {
        "path": { "type": "string", "description": "Project file, or a directory containing exactly one project" },
        "build": { "type": "boolean", "description": "Build first (default true). false = use the existing bin output" },
        "configuration": { "type": "string", "description": "Build configuration (default Debug)" },
        "prelude": { "type": "string", "description": "An .fsx script to #load into every new session (after this load, reset and timeout restarts), with its module and top-level opens opened; \"\" removes it. Remembered until changed" },
        "gc_server": { "type": "boolean", "description": "Run the session with Server GC (like ASP.NET apps) instead of workstation GC; matters for timing. Remembered until changed" },
        "artifacts_path": { "type": "string", "description": "Directory for build output (bin, obj); nothing is written under the project. A relative path resolves against the server's working folder. Remembered until changed; \"\" clears it" },
        "return_references": { "type": "boolean", "description": "Also return the reference paths (for an editor: the project's own build and package files) and target path as structured content" },
        "env": { "type": "object", "additionalProperties": { "type": "string" }, "description": "Environment variables for the session process. Remembered until changed" } },
      "required": ["path"] } },
  { "name": "check_project",
    "description": "Type-check a project without running it and without building it (except once when a referenced project needs it), optionally with some files' contents replaced (overlays) or added; returns compiler diagnostics. Never touches the F# Interactive session. Referenced F# projects are checked from their sources (no build needed, errors in them don't stop the check); other references use their last build, built once if missing.",
    "inputSchema": { "type": "object", "properties": {
        "project": { "type": "string", "description": "Project file, or a directory containing exactly one project" },
        "configuration": { "type": "string", "description": "Build configuration (default Debug)" },
        "artifacts_path": { "type": "string", "description": "Directory for MSBuild output (obj); a relative path resolves against the server's working folder. Default: the one remembered from load_project; \"\" = none" },
        "overlays": { "type": "array", "description": "Files whose contents to replace for this check, in the project or a referenced F# project; a path that is no project's source file is added as the checked project's last source file",
          "items": { "type": "object", "properties": {
              "path": { "type": "string", "description": "File path, absolute or relative to the project folder" },
              "content": { "type": "string", "description": "The file's full contents" } },
            "required": ["path", "content"] } } },
      "required": ["project"] } },
  { "name": "measure",
    "description": "Time and allocations per call of an F# expression, for comparing small code: it is compiled and warmed up, then run many times. Bindings from the session are available; nothing new is bound. Each call should take well under a second; very slow expressions need a larger timeout_seconds.",
    "inputSchema": { "type": "object", "properties": {
        "expr": { "type": "string", "description": "An F# expression that computes a value (not a function), e.g. List.init 100 id |> List.sum" },
        "iterations": { "type": "integer", "description": "Number of calls, 10 to 1000000 (default: as many as fit in about 1 s)" },
        "timeout_seconds": { "type": "integer", "description": "Kill the session after this many seconds (default 60); state is lost. Each call should take well under a second; very slow expressions need a larger timeout_seconds" } },
      "required": ["expr"] } },
  { "name": "prove_quotation",
    "description": "Check an F# quotation for every int/bool input using DotNetProve in the live FSI session. Pass expr as <@ fun (x:int) -> x + 1 > x @> or a typed quotation binding from eval. Splice prior quoted predicates with (%predicate) x. Like eval, constructing the quotation can run code. The prover does not run its body. Only status proved establishes the claim. Counterexamples include inputs. On first use dotnet dnx may download the pinned DotNetProve tool.",
    "inputSchema": { "type": "object", "properties": {
        "expr": { "type": "string", "description": "Trusted F# expression producing a typed quotation" },
        "budget_ms": { "type": "integer", "minimum": 1, "maximum": 120000, "default": 10000, "description": "Prover budget. Cancellation or exceeding the 75s additional discovery and shutdown allowance restarts the session." } },
      "required": ["expr"] } },
  { "name": "mutate_quotation",
    "description": "Test a postcondition against small edits to an F# implementation in the live session. Both are trusted typed quotations or bindings. First proves the original, then changes only the implementation. Inspect surviving edits and counterexamples. Covered only describes the generated edits. Like eval, constructing quotations can run code. First use may download DotNetProve via dotnet dnx.",
    "inputSchema": { "type": "object", "properties": {
        "expr": { "type": "string", "description": "Implementation, e.g. <@ fun (x:int) -> x <= 10 @>" },
        "postcondition": { "type": "string", "description": "Takes the same int/bool inputs in order followed by the result, e.g. <@ fun x accepted -> x <= 10 || not accepted @>" },
        "budget_ms": { "type": "integer", "minimum": 1, "maximum": 120000, "default": 10000, "description": "Total prover budget for the original and mutations. Cancellation or hard timeout restarts the session." } },
      "required": ["expr", "postcondition"] } },
  { "name": "zero_check",
    "description": "Check F# code against zero's compile-time subset WITHOUT running it: the ZeroCSharp.Sdk zero03 managed compile of a native target (not the ZeroTarget=dotnet path, which compiles against .NET's libraries and accepts .NET-only code). Returns the compiler diagnostics, each with a named zero rule and an explanation, plus warnings the compiler cannot express (synchronous try ... with; a value made in an arena scope stored outside it). Never touches the F# Interactive session. It proves compile-time properties only: arena lifetime, leaks and use-after-free are run-time facts that only a native run can show.",
    "inputSchema": { "type": "object", "properties": {
        "code": { "type": "string", "description": "F# code to check" },
        "timeout_seconds": { "type": "integer", "description": "Give up on the compiler after this many seconds (default 60)" } },
      "required": ["code"] } },
  { "name": "zero_run",
    "description": "Build F# code natively with ZeroCSharp.Sdk and run it once in a throw-away project; returns the exit code, stdout, stderr, the build's warnings (such as ZERO007) and any arena runtime message. Off by default: pass allow_run=true or start the server with FSIMCP_ZERO_RUN=1. The zero03 check runs first, so compiler errors come back without a build. Never the default, a fresh process every time, and no persistent zero session.",
    "inputSchema": { "type": "object", "properties": {
        "code": { "type": "string", "description": "F# code to build and run" },
        "allow_run": { "type": "boolean", "description": "Opt in to building and running (or set FSIMCP_ZERO_RUN=1)" },
        "timeout_seconds": { "type": "integer", "description": "Give up on the compiler/build after this many seconds and on the program after this many seconds (default 30)" } },
      "required": ["code"] } }
]
"""
    )
        .RootElement.Clone()

let private instructions =
    "Persistent F# Interactive (FSI) session. Use load_project to make a project's code available (and again after editing it), then eval to run F# against it; state persists across eval calls. Use typecheck to check code without executing it. Use prove_quotation for all-input int/bool properties and counterexamples over live F# quotations. Use mutate_quotation to check which implementation edits a postcondition catches. Prefer this over writing throwaway console projects or scripts for probing F# code."

/// A string argument that was given (possibly ""), or None when absent.
let private argStrOpt (a: JsonElement) (name: string) =
    if a.ValueKind <> JsonValueKind.Object then None
    else
        match a.TryGetProperty name with
        | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
        | _ -> None

/// Server entry point: serve MCP on stdin/stdout until stdin closes.
let run () =
    let protocolOut = new StreamWriter(Console.OpenStandardOutput(), UTF8Encoding(false))
    let protocolIn = new StreamReader(Console.OpenStandardInput(), UTF8Encoding(false))
    let log = new StreamWriter(Console.OpenStandardError(), UTF8Encoding(false))
    log.AutoFlush <- true
    Console.SetOut(TextWriter.Null)
    Console.SetIn(new StringReader(""))
    Snapshot.sweepStale ()
    let send (msg: obj) = writeLine protocolOut msg
    let front = Front(log)
    let gate = new SemaphoreSlim(1, 1)
    let inflight = ConcurrentDictionary<string, CancellationTokenSource>()

    let serialized (f: unit -> unit) =
        Task.Run(
            Action(fun () ->
                gate.Wait()
                try
                    f ()
                finally
                    gate.Release() |> ignore)
        )
        |> ignore

    let callTool (name: string) (a: JsonElement) (ct: CancellationToken) =
        match name with
        | "eval" ->
            let scratch = argBool a "scratch" false
            front.Eval(str a "code", argInt a "timeout_seconds" (if scratch then 30 else 120), argBool a "return_structured" false, scratch, ct)
        | "typecheck" ->
            match argStrOpt a "file", argStrOpt a "project" with
            | None, None -> front.Typecheck(str a "code", ct)
            | Some file, Some project -> front.TypecheckFile(project, file, str a "code", argStrOpt a "artifacts_path", ct)
            | _ -> plain ("File typecheck needs both file and project.", true)
        | "reset" -> front.Reset(argStrOpt a "prelude")
        | "load_project" ->
            let path = match str a "path" with "" -> "." | p -> p
            let config = match str a "configuration" with "" -> "Debug" | c -> c
            let gcServer =
                match a.TryGetProperty "gc_server" with
                | true, v when v.ValueKind = JsonValueKind.True -> Some true
                | true, v when v.ValueKind = JsonValueKind.False -> Some false
                | _ -> None
            let env =
                match a.TryGetProperty "env" with
                | true, v when v.ValueKind = JsonValueKind.Object ->
                    Some [ for p in v.EnumerateObject() -> p.Name, p.Value.ToString() ]
                | _ -> None
            front.LoadProject(path, argBool a "build" true, config, argStrOpt a "prelude", gcServer, argStrOpt a "artifacts_path", env, argBool a "return_references" false)
        | "bindings" -> front.Bindings ct
        | "check_project" ->
            let project = match str a "project" with "" -> "." | p -> p
            let config = match str a "configuration" with "" -> "Debug" | c -> c
            let overlays =
                match a.TryGetProperty "overlays" with
                | true, v when v.ValueKind = JsonValueKind.Array -> [ for o in v.EnumerateArray() -> str o "path", str o "content" ]
                | _ -> []
            front.CheckProject(project, config, argStrOpt a "artifacts_path", overlays, ct)
        | "profile" ->
            let mode = match str a "mode" with "alloc" -> Profiler.Alloc | _ -> Profiler.Cpu
            front.Profile(str a "code", mode, argInt a "top" 15, argInt a "timeout_seconds" 120, ct)
        | "measure" -> front.Measure(str a "expr", argInt a "iterations" 0, argInt a "timeout_seconds" 60, ct)
        | "prove_quotation" | "mutate_quotation" ->
            let budget =
                match a.TryGetProperty "budget_ms" with
                | false, _ -> 10000
                | true, v when v.ValueKind = JsonValueKind.Number -> snd (v.TryGetInt32())
                | _ -> 0
            front.CheckQuotation(name, str a "expr", str a "postcondition", budget, ct)
        | "zero_check" -> front.ZeroCheck(str a "code", argInt a "timeout_seconds" 60, ct)
        | "zero_run" ->
            let allow = argBool a "allow_run" false || Environment.GetEnvironmentVariable "FSIMCP_ZERO_RUN" = "1"
            if allow then front.ZeroRun(str a "code", argInt a "timeout_seconds" 30, ct)
            else plain ("zero_run is off: pass allow_run=true, or start the server with FSIMCP_ZERO_RUN=1. zero_check checks code without running it.", true)
        | other -> plain ($"Unknown tool: {other}", true)

    let handle (line: string) =
        use doc = JsonDocument.Parse line
        let root = doc.RootElement
        let meth = str root "method"
        let id =
            match root.TryGetProperty "id" with
            | true, v -> Some(v.Clone())
            | _ -> None
        let prms =
            match root.TryGetProperty "params" with
            | true, v -> v.Clone()
            | _ -> emptyObject
        match meth, id with
        | "initialize", Some id ->
            let ver = match str prms "protocolVersion" with "" -> "2025-06-18" | v -> v
            send
                {| jsonrpc = "2.0"
                   id = id
                   result =
                    {| protocolVersion = ver
                       capabilities = {| tools = {| listChanged = false |} |}
                       serverInfo = {| name = "fsi-mcp"; version = version |}
                       instructions = instructions |} |}
            serialized front.Warm // start the worker now so the first eval is warm
        | "ping", Some id -> send {| jsonrpc = "2.0"; id = id; result = Dictionary<string, obj>() |}
        | "tools/list", Some id -> send {| jsonrpc = "2.0"; id = id; result = {| tools = toolsJson |} |}
        | "tools/call", Some id ->
            let key = id.GetRawText()
            let cts = new CancellationTokenSource()
            inflight[key] <- cts
            let name = str prms "name"
            let args =
                match prms.TryGetProperty "arguments" with
                | true, v -> v.Clone()
                | _ -> emptyObject
            serialized (fun () ->
                let sw = Stopwatch.StartNew()
                let out =
                    try
                        let result = callTool name args cts.Token
                        match name with
                        | "typecheck" when (argStrOpt args "file").IsSome -> result
                        | "load_project" | "eval" | "bindings" | "profile" | "measure" | "prove_quotation" | "mutate_quotation" | "reset" | "typecheck" -> front.WarnIfStale result
                        | _ -> result
                    with
                    | :? OperationCanceledException when cts.IsCancellationRequested ->
                        plain ($"{name} was cancelled.", true)
                    | e -> plain ($"internal error: {e}", true)
                inflight.TryRemove key |> ignore
                log.WriteLine($"[fsi-mcp] {name} {sw.ElapsedMilliseconds} ms isError={out.IsError}")
                send
                    {| jsonrpc = "2.0"
                       id = id
                       result =
                        match out.Structured with
                        | Some sc -> box {| content = [| {| ``type`` = "text"; text = out.Text |} |]; isError = out.IsError; structuredContent = sc |}
                        | None -> box {| content = [| {| ``type`` = "text"; text = out.Text |} |]; isError = out.IsError |} |})
        | "notifications/cancelled", None ->
            match prms.TryGetProperty "requestId" with
            | true, rid ->
                match inflight.TryGetValue(rid.GetRawText()) with
                | true, c -> c.Cancel()
                | _ -> ()
            | _ -> ()
        | _, None -> ()
        | m, Some id ->
            send {| jsonrpc = "2.0"; id = id; error = {| code = -32601; message = $"Method not found: {m}" |} |}

    let mutable line = protocolIn.ReadLine()
    while not (isNull line) do
        if not (String.IsNullOrWhiteSpace line) then
            try
                handle line
            with e ->
                log.WriteLine($"[fsi-mcp] bad message: {e.Message}")
        line <- protocolIn.ReadLine()
    gate.Wait() // let an in-flight call finish before tearing down
    front.Shutdown()
    0
