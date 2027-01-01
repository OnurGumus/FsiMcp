/// Resolve DotNetProve lazily. The quotation stays a live object in the FSI worker.
module FsiMcp.QuotationProof

open System
open System.IO
open System.Reflection
open System.Text.Json
open System.Threading
open Microsoft.FSharp.Quotations
open Microsoft.FSharp.Reflection

let private package = "DotNetProve@0.1.34-quotations.1"
let discoveryMs = 60000

let private libraryPath () =
    match Environment.GetEnvironmentVariable "FSIMCP_QUOTATIONS_PATH" with
    | null | "" ->
        let source =
            match Environment.GetEnvironmentVariable "FSIMCP_PROVE_SOURCE" with
            | null | "" -> "https://api.nuget.org/v3/index.json"
            | path when Path.IsPathFullyQualified path -> path
            | _ -> failwith "FSIMCP_PROVE_SOURCE must be an absolute directory containing the pinned tool packages."
        // Pin the source as well as the version. Never prompt on the MCP stream.
        let args = ["dnx"; package; "--yes"; "--source"; source; "--"; "fsi"; "--path"]
        use timeout = new CancellationTokenSource(discoveryMs)
        let code, output, errors =
            try ProjectResolver.runProcessCancellable "dotnet" args Environment.CurrentDirectory timeout.Token
            with :? OperationCanceledException -> failwith $"Timed out resolving {package} with dotnet dnx."
        // First use can print SDK welcome text and NuGet warnings.
        let path =
            output.Split('\n') |> Array.map _.Trim()
            |> Array.tryFindBack (fun p -> Path.IsPathFullyQualified p && Path.GetFileName p = "DotNetProve.Quotations.dll")
        match code, path with
        | 0, Some path -> path
        | _ ->
            let detail = Text.clip 1200 ((errors + "\n" + output).Trim())
            failwith $"Could not resolve {package} with dotnet dnx. Check the package source or set FSIMCP_QUOTATIONS_PATH. {detail}"
    | path -> path

// Workers serialize requests. Cache successful discovery only, so a transient
// restore failure can be retried without losing the user's bindings.
let mutable private loaded: Type option = None

let private api () =
    match loaded with
    | Some t -> t
    | None ->
        let path = libraryPath ()
        if not (Path.IsPathFullyQualified path && File.Exists path) then
            failwith $"Cannot find DotNetProve.Quotations.dll at '{path}'. Check FSIMCP_QUOTATIONS_PATH."
        let t = (Assembly.LoadFrom path).GetType("DotNetProve.Quotations", true)
        loaded <- Some t
        t

type Result =
    { Status: string
      Reason: string
      Inputs: string array
      Report: JsonElement option }

let result status reason = { Status = status; Reason = reason; Inputs = [||]; Report = None }

let private verdict (value: obj) =
    let case, fields = FSharpValue.GetUnionFields(value, value.GetType())
    match case.Name, fields with
    | "Proved", [||] -> result "proved" ""
    | "Counterexample", [| :? (string list) as inputs |] when not inputs.IsEmpty ->
        { result "counterexample" "" with Inputs = List.toArray inputs }
    | "Unsupported", [| :? string as reason |] -> result "unsupported" reason
    | "Unresolved", [| :? string as reason |] -> result "unresolved" reason
    | _ -> result "unresolved" "Unknown DotNetProve verdict. Check the quotation library version."

let check (budgetMs: int) (implementation: Expr) (postcondition: Expr option) =
    let methodName, expressions =
        match postcondition with
        | None -> "proveWithBudget", [|implementation|]
        | Some post -> "mutateWithBudget", [|implementation; post|]
    let methodInfo = (api ()).GetMethod(methodName, BindingFlags.Public ||| BindingFlags.Static)
    if isNull methodInfo then failwith $"DotNetProve.Quotations lacks {methodName}. Update the quotation library."
    let methodInfo = methodInfo.MakeGenericMethod(expressions |> Array.map _.Type)
    let args = Array.append [| box budgetMs |] (Array.map box expressions)
    let value = methodInfo.Invoke(null, args)
    if postcondition.IsNone then verdict value
    else
        let case, fields = FSharpValue.GetUnionFields(value, methodInfo.ReturnType)
        match case.Name, fields with
        | "NotAnalyzed", [| baseline |] ->
            let original = verdict baseline
            if original.Status = "proved" then result "unresolved" "Missing mutation report." else original
        | "Incomplete", [| :? string as reason; :? JsonElement as report |] ->
            { result "unresolved" reason with Report = Some report }
        | "Analyzed", [| :? JsonElement as report |] ->
            let status = if report.GetProperty("expectationsMet").GetBoolean() then "covered" else "survived"
            { result status "" with Report = Some report }
        | _ -> result "unresolved" "Unknown DotNetProve mutation result."

let describe (proof: Result) =
    let details =
        [ if proof.Reason <> "" then yield proof.Reason
          if proof.Inputs.Length > 0 then yield String.concat ", " proof.Inputs
          match proof.Report with
          | None -> ()
          | Some report ->
              yield report.GetProperty("counts").GetRawText()
              for row in report.GetProperty("mutations").EnumerateArray() do
                  if Text.str row "status" = "survived" then
                      yield Text.str row "change" + " " + Text.str row "message" ]
    String.concat "\n" (proof.Status :: details) |> Text.clip 12000
