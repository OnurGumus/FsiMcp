/// Zero-mode compile checking: replay the F# compiler invocation the ZeroCSharp.Sdk uses for the
/// zero03 managed phase of a native target build (the phase that references zerocore and lib/, where
/// .NET-only APIs are errors), and explain its diagnostics with named zero rules.
/// ZeroTarget=dotnet is NOT this oracle: it compiles against .NET's own libraries, so it accepts code
/// the zero03 phase refuses.
module FsiMcp.ZeroCheck

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading
open System.Xml.Linq
open FsiMcp.ProjectResolver
open FsiMcp.Text

/// The ZeroCSharp.Sdk version this build is pinned to. The SDK's own version.props is authoritative
/// when the package is restored; this is only the default the cache and notes use.
let defaultSdkVersion = "0.20.0"

let sdkVersion () =
    match Environment.GetEnvironmentVariable "FSIMCP_ZERO_SDK_VERSION" with
    | null | "" -> defaultSdkVersion
    | v -> v.Trim()

/// Recognise the three MSBuild SDK declaration forms, ignoring comments and property values.
let isZeroProject (path: string) =
    let declaresZero (element: XElement) name =
        match element.Attribute(XName.Get name) with
        | null -> false
        | attr ->
            attr.Value.Split(';')
            |> Array.exists (fun sdk ->
                sdk.Split('/').[0].Trim().Equals("ZeroCSharp.Sdk", StringComparison.OrdinalIgnoreCase))
    try
        let project = (XDocument.Load path).Root
        let ns = project.Name.Namespace
        declaresZero project "Sdk"
        || (project.Elements(ns + "Sdk") |> Seq.exists (fun sdk -> declaresZero sdk "Name"))
        || (project.Descendants(ns + "Import") |> Seq.exists (fun imp -> declaresZero imp "Sdk"))
    with
    // Let the normal project resolver report missing or invalid project files.
    | :? IOException | :? UnauthorizedAccessException | :? System.Xml.XmlException -> false

type ZeroDiagnostic =
    { [<System.Text.Json.Serialization.JsonPropertyName "path">] Path: string
      [<System.Text.Json.Serialization.JsonPropertyName "line">] Line: int
      [<System.Text.Json.Serialization.JsonPropertyName "column">] Column: int
      /// "error" | "warning" | "note"
      [<System.Text.Json.Serialization.JsonPropertyName "severity">] Severity: string
      [<System.Text.Json.Serialization.JsonPropertyName "code">] Code: string
      [<System.Text.Json.Serialization.JsonPropertyName "message">] Message: string
      /// The named zero rule, or "compiler.<code>" when no rule explains it.
      [<System.Text.Json.Serialization.JsonPropertyName "rule">] Rule: string
      [<System.Text.Json.Serialization.JsonPropertyName "explanation">] Explanation: string }

type ZeroRun =
    { [<System.Text.Json.Serialization.JsonPropertyName "exitCode">] ExitCode: int
      [<System.Text.Json.Serialization.JsonPropertyName "stdout">] Stdout: string
      [<System.Text.Json.Serialization.JsonPropertyName "stderr">] Stderr: string
      [<System.Text.Json.Serialization.JsonPropertyName "timedOut">] TimedOut: bool
      [<System.Text.Json.Serialization.JsonPropertyName "nativePath">] NativePath: string }

type ZeroResult =
    { [<System.Text.Json.Serialization.JsonPropertyName "sdkVersion">] SdkVersion: string
      /// How the check was made: "zero03-managed-fsc" (the native target's managed phase) or the
      /// fallback "zero03-build".
      [<System.Text.Json.Serialization.JsonPropertyName "oracle">] Oracle: string
      [<System.Text.Json.Serialization.JsonPropertyName "elapsedMs">] ElapsedMs: float
      [<System.Text.Json.Serialization.JsonPropertyName "diagnostics">] Diagnostics: ZeroDiagnostic list
      [<System.Text.Json.Serialization.JsonPropertyName "errors">] Errors: int
      [<System.Text.Json.Serialization.JsonPropertyName "warnings">] Warnings: int
      [<System.Text.Json.Serialization.JsonPropertyName "notes">] Notes: int
      /// A ZeroRun (boxed) when zero_run ran the program, else null.
      [<System.Text.Json.Serialization.JsonPropertyName "run">] Run: obj
      /// The failure message, or null.
      [<System.Text.Json.Serialization.JsonPropertyName "error">] Error: obj }

// ---------------------------------------------------------------- the rule layer

type private Rule = { Name: string; Explanation: string }

let private rule name text = Some { Name = name; Explanation = text }

/// Map a compiler diagnostic to a named zero rule. This explains what the compiler said about zero's
/// library/subset; it never decides on its own whether the code is zero-compatible.
let private ruleFor (code: string) (message: string) : Rule option =
    let m = message
    let has (s: string) = m.Contains(s, StringComparison.Ordinal)
    if code = "FS0741" && has "reflectionfree" then
        rule
            "zero.reflection.printf-a"
            "The %A format specifier formats a value by reflection, which zero mode has no support for. Print the fields explicitly (%d, %s, %b, ...), or give the type a ToString of its own."
    elif has "Microsoft.FSharp.Quotations" || has "Expr`1" then
        rule
            "zero.reflection.quotation"
            "Quotations and reflection are not in zero mode: Expr is absent from the SDK's FSharp.Core. Use a function or an explicit data type instead."
    elif has "type 'Type' does not define" then
        rule
            "zero.reflection.type-member"
            "Zero's library has no reflection over System.Type. Match on the value, or use a type test (:? T), instead."
    elif has "ArenaBuilder.Return" then
        rule
            "zero.arena.escape"
            "An arena scope lets out only values that cannot point into it: an unmanaged primitive or struct, or a string, which the builder copies out. Return a number or string, or copy what you need out before the scope ends."
    elif has "Serialize" && (has "JsonSerializer" || has "does not take 1 argument") then
        rule
            "zero.json.serializer-one-arg"
            "JsonSerializer's one-argument overload needs source generation or reflection, which F# zero code has neither of. Use Thoth.Json (it ships with the SDK) or JsonDocument/JsonNode."
    elif has "RegularExpressions" || has "Regex" then
        rule
            "zero.regex.static"
            "The static System.Text.RegularExpressions API is not in zero's library. Use the SDK's Regex.Create(arena, ...) API, or a hand-written matcher."
    elif
        has "DirectoryInfo"
        || has "FileSystemInfo"
        || has "FileInfo"
        || has "GetRelativePath"
        || has "IsPathRooted"
    then
        rule
            "zero.io.absent"
            "This System.IO member is not in zero's library (File.Exists, Directory.Exists and Path.Combine are). Keep host-only IO out of zero code."
    elif has "ProcessId" then
        rule
            "zero.environment.processid"
            "Environment.ProcessId is absent. Environment.ProcessPath and Environment.ProcessorCount exist; pass a pid in when the program needs one."
    elif has "GetCurrentProcess" then
        rule
            "zero.process.current"
            "Process.GetCurrentProcess is absent. Pass the pid in, or track child processes explicitly."
    elif has "Environment" then
        rule
            "zero.environment.member"
            "This Environment member is not in zero's library (ProcessPath and ProcessorCount are). Keep host environment access in the host."
    elif has "'dict' is not defined" then
        rule
            "zero.collection.dict"
            "dict is not in zero's FSharp.Core. Use System.Collections.Generic.Dictionary, or the SDK's Dict."
    elif code = "ZERO007" then
        rule
            "zero.arena.unsafe-call"
            "This calls a member the SDK marks unsafe (an arena's lifetime operations, for example). Read its safety rules, then mark the function [<Safety \"why this use is correct\">] or [<RequiresUnsafe>]."
    else
        None

/// Notes for constructs the compiler accepts. They are version-gated on the pinned SDK, so the claim
/// is the pin's, not a hand copy of an old compatibility table.
let private notesFor (version: Version) (code: string) : ZeroDiagnostic list =
    let note rule text =
        { Path = ""
          Line = 0
          Column = 0
          Severity = "note"
          Code = "ZERO-NOTE"
          Message = text
          Rule = rule
          Explanation = "" }
    [ if version >= Version(0, 19, 0) && Regex.IsMatch(code, @"\bResizeArray\b") then
        yield
            note
                "zero.resize-array"
                $"ResizeArray is .NET's List<T> and works in ZeroCSharp.Sdk {version}; no patch or reduction is needed." ]

// ---------------------------------------------------------------- heuristics the compiler cannot check

/// Tokens for the small scanners below: identifiers/keywords, braces, and the operators they look for.
/// Strings, chars and comments are skipped, so their text never looks like code.
type private Token = { Text: string; Pos: int }

let private tokenize (code: string) : Token list =
    let tokens = ResizeArray<Token>()
    let mutable i = 0
    let n = code.Length
    let isIdent c = Char.IsLetterOrDigit c || c = '_' || c = '\''
    while i < n do
        let c = code[i]
        if Char.IsWhiteSpace c then i <- i + 1
        elif c = '/' && i + 1 < n && code[i + 1] = '/' then
            while i < n && code[i] <> '\n' do
                i <- i + 1
        elif c = '(' && i + 1 < n && code[i + 1] = '*' then
            i <- i + 2
            while i + 1 < n && not (code[i] = '*' && code[i + 1] = ')') do
                i <- i + 1
            i <- min n (i + 2)
        elif c = '"' then
            i <- i + 1
            while i < n && code[i] <> '"' do
                if code[i] = '\\' then i <- i + 1
                i <- i + 1
            i <- i + 1
        elif c = '\'' && i + 2 < n && (code[i + 2] = '\'' || (code[i + 1] = '\\' && i + 3 < n && code[i + 3] = '\'')) then
            i <- i + 1
            while i < n && code[i] <> '\'' do
                if code[i] = '\\' then i <- i + 1
                i <- i + 1
            i <- i + 1
        elif isIdent c then
            let start = i
            while i < n && isIdent code[i] do
                i <- i + 1
            tokens.Add { Text = code.Substring(start, i - start); Pos = start }
        elif c = '<' && i + 1 < n && code[i + 1] = '-' then
            tokens.Add { Text = "<-"; Pos = i }
            i <- i + 2
        elif c = ':' && i + 1 < n && code[i + 1] = '=' then
            tokens.Add { Text = ":="; Pos = i }
            i <- i + 2
        elif c = '{' || c = '}' || c = '.' then
            tokens.Add { Text = string c; Pos = i }
            i <- i + 1
        else
            i <- i + 1
    List.ofSeq tokens

let private lineOf (code: string) (pos: int) =
    1 + (code.Substring(0, min pos code.Length).Split('\n').Length - 1)

let private colOf (code: string) (pos: int) =
    match code.Substring(0, min pos code.Length).LastIndexOf '\n' with
    | -1 -> pos + 1
    | i -> pos - i

/// Pair each handler with its own try. A match also consumes a with, and a brace
/// starts a separate scope (including the "with" of a record update).
let private tryWithOutsideAsync (code: string) : ZeroDiagnostic list =
    let scopes = Collections.Generic.Stack<Token list * bool>()
    let mutable pending: Token list = []
    let mutable inAsync = false
    let mutable previous = ""
    let warnings = ResizeArray<ZeroDiagnostic>()
    for t in tokenize code do
        match t.Text with
        | "{" ->
            scopes.Push(pending, inAsync)
            pending <- []
            inAsync <- inAsync || previous = "async" || previous = "task"
        | "}" when scopes.Count > 0 ->
            let outer, wasAsync = scopes.Pop()
            pending <- outer
            inAsync <- wasAsync
        | "try" | "match" -> pending <- t :: pending
        | "with" | "finally" ->
            match pending with
            | opener :: rest ->
                pending <- rest
                if opener.Text = "try" && t.Text = "with" && not inAsync then
                    warnings.Add
                        { Path = ""
                          Line = lineOf code opener.Pos
                          Column = colOf code opener.Pos
                          Severity = "warning"
                          Code = "ZERO-LINT"
                          Message = "try ... with outside async or task: zero has no exception handler there, so a raised exception ends the program."
                          Rule = "zero.catch.sync"
                          Explanation = "Use try ... finally, run the code in async { } or task { }, or get the error back with Catch.result." }
            | [] -> ()
        | _ -> ()
        previous <- t.Text
    List.ofSeq warnings

/// `arena` scope bodies: a value made in the scope stored into something declared outside it (a ref
/// cell, a mutable, a collection) is a use-after-free the compiler cannot see. Heuristic: names, not a
/// memory model.
let private arenaOuterStores (code: string) : ZeroDiagnostic list =
    let tokens = tokenize code
    let arr = List.toArray tokens
    let warnings = ResizeArray<ZeroDiagnostic>()
    let declared = Regex(@"\b(?:let!?|use!?|and)\s+(?:mutable\s+)?([A-Za-z_][A-Za-z0-9_']*)")
    let mutation =
        Regex(@"([A-Za-z_][A-Za-z0-9_']*)\s*(?:\.\s*(?:Value|Contents)\s*)?(<-|:=)|\b([A-Za-z_][A-Za-z0-9_']*)\s*\.\s*(Add|AddLast|Enqueue|Push|Insert|TryAdd|SetItem)\b")
    let mutable i = 0
    while i < arr.Length do
        if arr[i].Text = "arena" then
            // the next `{` opens the scope
            let mutable openIdx = i + 1
            while openIdx < arr.Length && arr[openIdx].Text <> "{" do
                openIdx <- openIdx + 1
            if openIdx < arr.Length then
                let mutable depth = 1
                let mutable closeIdx = openIdx + 1
                while closeIdx < arr.Length && depth > 0 do
                    if arr[closeIdx].Text = "{" then depth <- depth + 1
                    elif arr[closeIdx].Text = "}" then depth <- depth - 1
                    closeIdx <- closeIdx + 1
                let bodyStart = if openIdx + 1 < arr.Length then arr[openIdx + 1].Pos else code.Length
                let bodyEnd = if closeIdx - 1 >= 0 && closeIdx - 1 < arr.Length then arr[closeIdx - 1].Pos else code.Length
                let body = if bodyEnd > bodyStart then code.Substring(bodyStart, bodyEnd - bodyStart) else ""
                let local =
                    declared.Matches body
                    |> Seq.map (fun m -> m.Groups[1].Value)
                    |> Set.ofSeq
                let reported = Collections.Generic.HashSet<string>()
                for m in mutation.Matches body do
                    let name =
                        if m.Groups[1].Success then m.Groups[1].Value
                        else m.Groups[3].Value
                    if name <> "" && not (local.Contains name) && reported.Add name then
                        warnings.Add
                            { Path = ""
                              Line = lineOf code (bodyStart + m.Index)
                              Column = colOf code (bodyStart + m.Index)
                              Severity = "warning"
                              Code = "ZERO-LINT"
                              Message = $"heuristic: a value made inside the arena scope is stored into '{name}', which is declared outside it. After the scope ends, '{name}' points at freed memory."
                              Rule = "zero.arena.outer-store"
                              Explanation = "The compiler cannot check this. Keep what the arena makes inside the scope, or copy it out before the scope ends; Arena.DebugChecks/GuardPages in a native run can catch a wrong one at run time." }
                i <- closeIdx
        i <- i + 1
    List.ofSeq warnings

// ---------------------------------------------------------------- the oracle

/// One parsed raw diagnostic from fsc or MSBuild.
type private RawDiagnostic =
    { File: string
      Line: int
      Column: int
      Severity: string
      Code: string
      Message: string }

let private diagnosticHeader =
    Regex(
        @"^(?:(?<file>.+?)\((?<line>\d+),(?<col>\d+)\):\s*)?(?<sev>error|warning)\s+(?<code>[A-Za-z]+\d+):\s*(?<msg>.*)$",
        RegexOptions.Compiled
    )

/// Parse fsc/MSBuild diagnostics; a message continues on the following non-header lines until a blank
/// line. FS0988 (an empty main module) is dropped: it is about the throw-away harness, not the snippet.
let private parseDiagnostics (output: string) : RawDiagnostic list =
    let lines = output.Replace("\r\n", "\n").Split('\n')
    let result = ResizeArray<RawDiagnostic>()
    let mutable current: RawDiagnostic option = None
    let flush () =
        match current with
        | Some d when d.Code <> "FS0988" -> result.Add d
        | _ -> ()
        current <- None
    for line in lines do
        let m = diagnosticHeader.Match line
        if m.Success then
            flush ()
            current <-
                Some
                    { File = (if m.Groups["file"].Success then m.Groups["file"].Value.Trim() else "")
                      Line = (if m.Groups["line"].Success then int m.Groups["line"].Value else 0)
                      Column = (if m.Groups["col"].Success then int m.Groups["col"].Value else 0)
                      Severity = m.Groups["sev"].Value
                      Code = m.Groups["code"].Value
                      Message = m.Groups["msg"].Value.Trim() }
        else
            match current with
            | Some d when line.Trim() <> "" -> current <- Some { d with Message = d.Message + "\n" + line.TrimEnd() }
            | Some _ -> flush ()
            | None -> ()
    flush ()
    List.ofSeq result

let private explain (d: RawDiagnostic) : ZeroDiagnostic =
    let r = ruleFor d.Code d.Message
    { Path = d.File
      Line = d.Line
      Column = d.Column
      Severity = d.Severity
      Code = d.Code
      Message = d.Message
      Rule = (match r with Some x -> x.Name | None -> "compiler." + d.Code.ToLowerInvariant())
      Explanation = (match r with Some x -> x.Explanation | None -> "") }

let private majorMinorPatch (v: string) =
    match Version.TryParse(if v.IndexOf '-' > 0 then v.Substring(0, v.IndexOf '-') else v) with
    | true, x -> x
    | _ -> Version(0, 0)

/// Drain continuously so neither pipe blocks the child. Keep only a bounded prefix
/// and report how much was dropped, even if the program never writes a newline.
let private drain (reader: StreamReader) (limit: int) (ct: CancellationToken) =
    task {
        do! System.Threading.Tasks.Task.Yield()
        let buffer = Array.zeroCreate<char> 4096
        let output = StringBuilder()
        let mutable total = 0L
        let mutable reading = true
        try
            while reading do
                let! n = reader.ReadAsync(buffer.AsMemory(), ct)
                reading <- n > 0
                total <- total + int64 n
                output.Append(buffer, 0, min n (limit - output.Length)) |> ignore
        with :? OperationCanceledException when ct.IsCancellationRequested -> ()
        let skipped = total - int64 output.Length
        if skipped > 0L then output.Append($"\n... [{skipped} chars clipped] ...") |> ignore
        return output.ToString()
    }

let private runTimed (ct: CancellationToken) (seconds: int) limit file args cwd =
    ct.ThrowIfCancellationRequested()
    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds(float seconds))
    use stop = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token)
    use pipes = new CancellationTokenSource()
    use p = Process.Start(toolStartInfo file args cwd)
    p.StandardInput.Close()
    use registration = stop.Token.Register(fun () ->
        try p.Kill(true) with _ -> ()
        // Drain any remaining output, even on timeout. A descendant may still hold a pipe.
        pipes.CancelAfter(1000))
    let stdout = drain p.StandardOutput limit pipes.Token
    let stderr = drain p.StandardError limit pipes.Token
    p.WaitForExit()
    let out, err = stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult()
    ct.ThrowIfCancellationRequested()
    if timeout.IsCancellationRequested then
        -1, out, err + $"\nTimed out after {seconds}s.", true
    else
        p.ExitCode, out, err, false

/// A cached throw-away zero project. The F# compiler arguments are captured once (per pinned SDK) from
/// the SDK's own design-time build, then replayed for each snippet.
type Checker() =
    let version = sdkVersion ()
    let versionParsed = majorMinorPatch version
    let rid = ridChain.Head
    let cacheRoot =
        match Environment.GetEnvironmentVariable "FSIMCP_ZERO_CACHE" with
        | null | "" -> Path.Combine(Path.GetTempPath(), "fsimcp-zero")
        | p -> p
    let workDir = Path.Combine(cacheRoot, version, $"work-{Environment.ProcessId}-{Guid.NewGuid():N}")
    let projectFile = Path.Combine(workDir, "ZeroCheck.fsproj")
    let sourceFile = Path.Combine(workDir, "Program.fs")
    let mutable prepared: (string[] * string) option = None
    // The captured invocation is the SDK pin's, not this process's: cache it on disk so a later server
    // starts warm. The stamp is the compiler binary (the SDK's own F# compiler) and the pin.
    let cacheFile = Path.Combine(cacheRoot, version, $"fsc-args-{rid}.json")

    let template () =
        Directory.CreateDirectory workDir |> ignore
        File.WriteAllText(
            projectFile,
            $"""<Project Sdk="ZeroCSharp.Sdk/{version}">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Program.fs" />
  </ItemGroup>
</Project>
"""
        )
        File.WriteAllText(sourceFile, "module Program\n[<EntryPoint>]\nlet main _ = 0\n")

    /// The fsc the SDK builds with: the design-time run's property, else the newest SDK's.
    let locateFsc (captured: string option) =
        let ofSdk (root: string) =
            let dir = Path.Combine(root, "sdk")
            if Directory.Exists dir then
                Directory.GetDirectories dir
                |> Array.sortByDescending (fun d ->
                    match Version.TryParse(Path.GetFileName d) with
                    | true, v -> v
                    | _ -> Version(0, 0))
                |> Array.tryPick (fun d ->
                    let f = Path.Combine(d, "FSharp", "fsc.dll")
                    if File.Exists f then Some f else None)
            else None
        match captured with
        | Some f when File.Exists f -> f
        | _ ->
            let root =
                match Environment.GetEnvironmentVariable "DOTNET_ROOT" with
                | null | "" -> "/usr/share/dotnet"
                | r -> r
            ofSdk root |> Option.defaultValue (Path.Combine(root, "sdk", "FSharp", "fsc.dll"))

    let stamp (fsc: string) =
        let written = try File.GetLastWriteTimeUtc(fsc).Ticks with _ -> 0L
        $"{version}|{rid}|{fsc}|{written}"

    let tryCached () =
        try
            if not (File.Exists cacheFile) then None
            else
                use doc = JsonDocument.Parse(File.ReadAllText cacheFile)
                let root = doc.RootElement
                let fsc = root.GetProperty("fsc").GetString()
                if root.GetProperty("stamp").GetString() <> stamp fsc || not (File.Exists fsc) then None
                else
                    let args = [| for a in root.GetProperty("args").EnumerateArray() -> a.GetString() |]
                    let refsExist =
                        args
                        |> Array.filter (fun a -> a.StartsWith "-r:")
                        |> Array.forall (fun a -> File.Exists(a.Substring 3))
                    if refsExist then Some(args, fsc) else None
        with _ -> None

    let saveCache (args: string[]) (fsc: string) =
        try
            Directory.CreateDirectory(Path.GetDirectoryName cacheFile) |> ignore
            File.WriteAllText(cacheFile, JsonSerializer.Serialize {| stamp = stamp fsc; fsc = fsc; args = args |})
        with _ -> ()

    let runDotnet ct seconds args =
        // MSBuild's design-time JSON is much larger than a native program's output budget.
        runTimed ct seconds 1048576 "dotnet" args workDir

    let capture ct seconds =
        // ZeroFSharpCheck reads the generated IL after CoreCompile even for design-time builds.
        // Compile just the empty template so we can require a successful MSBuild exit.
        let args =
            [ "msbuild"; projectFile
              "-t:PrepareForBuild;ResolveAssemblyReferencesDesignTime;ResolveProjectReferencesDesignTime;ResolvePackageDependenciesDesignTime;FindReferenceAssembliesForReferences;CoreCompile"
              "-p:Configuration=Debug"; $"-p:ZeroTarget={rid}"
              "-p:ProvideCommandLineArgs=true"; "-p:SkipCompilerExecution=false"; "-p:DesignTimeBuild=true"
              "-p:NonExistentFile=__fsimcp_never__"; "-nologo"
              "-getItem:FscCommandLineArgs"; "-getProperty:DotnetFscCompilerPath" ]
        let exitCode, out, err, timedOut = runDotnet ct seconds args
        let jsonStart = out.IndexOf('{')
        if timedOut || exitCode <> 0 || jsonStart < 0 then
            let detail = clip 4000 (msbuildErrors out err)
            Error $"The zero SDK's design-time build failed to provide compiler arguments (exit {exitCode}).\n{detail}"
        else
            try
                use doc = JsonDocument.Parse(out.Substring jsonStart)
                let root = doc.RootElement
                let items =
                    match root.TryGetProperty "Items" with
                    | true, i -> i
                    | _ -> failwith "no Items"
                let fscArgs =
                    match items.TryGetProperty "FscCommandLineArgs" with
                    | true, a -> [ for i in a.EnumerateArray() -> str i "Identity" ]
                    | _ -> []
                let fscProp =
                    match root.TryGetProperty "Properties" with
                    | true, p -> str p "DotnetFscCompilerPath"
                    | _ -> ""
                let fscProp = fscProp.Trim().Trim('"')
                let fsc = locateFsc (if fscProp = "" then None else Some fscProp)
                if fscArgs |> List.exists (fun a -> a = "--reflectionfree") && fscArgs |> List.exists (fun a -> a.StartsWith "-r:") then
                    // The source is the one file we rewrite; keep every other argument as the SDK made it.
                    let args = fscArgs |> List.map (fun a -> if not (a.StartsWith "-") && a.EndsWith ".fs" then "Program.fs" else a) |> Array.ofList
                    saveCache args fsc
                    Ok(args, fsc)
                else
                    Error "The zero03 compiler arguments were incomplete (no --reflectionfree or no references)."
            with e ->
                Error $"Could not read the zero SDK's compiler arguments: {e.Message}"

    let ensure ct seconds =
        match prepared with
        | Some cached -> Ok cached
        | None ->
            // Always restore the fresh project for native runs. Cache only successful setup
            // so a cancelled, timed-out or failed restore can be retried in the same session.
            template ()
            let exitCode, out, err, timedOut = runDotnet ct seconds [ "restore"; projectFile ]
            if timedOut || exitCode <> 0 then
                let detail = clip 4000 (out + "\n" + err)
                Error $"Could not restore ZeroCSharp.Sdk {version} for the zero check project (dotnet restore exit {exitCode}).\n{detail}"
            else
                let result =
                    match tryCached () with
                    | Some cached -> Ok cached
                    | None -> capture ct seconds
                prepared <- Result.toOption result
                result

    let outputDir (args: string[]) =
        args
        |> Array.tryFind (fun a -> a.StartsWith "-o:")
        |> Option.map (fun a -> Path.GetDirectoryName(Path.GetFullPath(a.Substring 3, workDir)))
        |> Option.filter (fun d -> d <> workDir)

    let finish (oracle: string) (sw: Stopwatch) (raw: RawDiagnostic list) (error: string option) : ZeroResult =
        let source = if File.Exists sourceFile then File.ReadAllText sourceFile else ""
        let explained = raw |> List.map explain
        let extra = tryWithOutsideAsync source @ arenaOuterStores source
        let notes = notesFor versionParsed source
        let all = explained @ extra @ notes
        let count sev = all |> List.filter (fun d -> d.Severity = sev) |> List.length
        { SdkVersion = version
          Oracle = oracle
          ElapsedMs = sw.Elapsed.TotalMilliseconds
          Diagnostics = all
          Errors = count "error"
          Warnings = count "warning"
          Notes = count "note"
          Run = null
          Error = (match error with Some e -> box e | None -> null) }

    /// Check a snippet with the captured zero03 compiler invocation.
    member _.Check(code: string, timeoutSeconds: int, ct: CancellationToken) : ZeroResult =
        let sw = Stopwatch.StartNew()
        ct.ThrowIfCancellationRequested()
        let setup =
            if timeoutSeconds < 1 || timeoutSeconds > 4294967 then
                Error "timeout_seconds must be between 1 and 4294967."
            else ensure ct timeoutSeconds
        match setup with
        | Error e -> finish "zero03-managed-fsc" sw [] (Some e)
        | Ok(args, fsc) ->
            File.WriteAllText(sourceFile, code)
            outputDir args |> Option.iter (Directory.CreateDirectory >> ignore)
            let exitCode, out, err, timedOut = runDotnet ct timeoutSeconds (fsc :: List.ofArray args)
            let output = out + "\n" + err
            let raw = parseDiagnostics output
            let error =
                if timedOut then Some $"The zero compiler did not finish within {timeoutSeconds}s."
                elif exitCode <> 0 && not (raw |> List.exists (fun d -> d.Severity = "error")) then
                    Some $"The zero compiler failed (exit {exitCode}).\n{clip 4000 (output.Trim())}"
                else None
            finish "zero03-managed-fsc" sw raw error

    /// Opt-in execution: build the zero project natively and run it. The check runs first, so compiler
    /// errors come back without a build.
    member this.Run(code: string, timeoutSeconds: int, ct: CancellationToken) : ZeroResult =
        let checkedResult = this.Check(code, timeoutSeconds, ct)
        if checkedResult.Errors > 0 || not (isNull checkedResult.Error) then checkedResult
        else
            let sw = Stopwatch.StartNew()
            let buildArgs = [ "build"; projectFile; $"-p:ZeroTarget={rid}"; "--no-restore"; "-v:minimal" ]
            let buildCode, buildOut, buildErr, buildTimed = runDotnet ct timeoutSeconds buildArgs
            let buildOutput = buildOut + "\n" + buildErr
            let buildRaw = parseDiagnostics buildOutput |> List.distinct
            let result error run =
                { checkedResult with
                    ElapsedMs = checkedResult.ElapsedMs + sw.Elapsed.TotalMilliseconds
                    Diagnostics = checkedResult.Diagnostics @ (buildRaw |> List.map explain)
                    Errors = checkedResult.Errors + (buildRaw |> List.filter (fun d -> d.Severity = "error") |> List.length)
                    Warnings = checkedResult.Warnings + (buildRaw |> List.filter (fun d -> d.Severity = "warning") |> List.length)
                    Error = error
                    Run = run }
            if buildTimed then
                result $"The native zero build timed out after {timeoutSeconds}s.\n{clip 4000 buildOutput}" null
            elif buildCode <> 0 then
                result $"The native zero build failed (dotnet build exit {buildCode}).\n{clip 4000 buildOutput}" null
            else
                let name = if OperatingSystem.IsWindows() then "ZeroCheck.exe" else "ZeroCheck"
                let candidates =
                    [ Path.Combine(workDir, "bin", "Debug", "zero03", rid, name)
                      Path.Combine(workDir, "bin", "Debug", "zero03", name) ]
                match candidates |> List.tryFind File.Exists with
                | None ->
                    let looked = String.Join(", ", candidates)
                    result $"The native zero build succeeded but no program was found (looked for {looked})." null
                | Some native ->
                    let exitCode, stdout, stderr, timedOut = runTimed ct timeoutSeconds 20000 native [] workDir
                    result null
                        { ExitCode = exitCode
                          Stdout = stdout
                          Stderr = stderr
                          TimedOut = timedOut
                          NativePath = native }

    interface IDisposable with
        member _.Dispose() =
            try
                if Directory.Exists workDir then Directory.Delete(workDir, true)
            with _ -> ()
