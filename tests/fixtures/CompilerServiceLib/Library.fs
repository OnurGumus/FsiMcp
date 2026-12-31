module CompilerServiceLib

open FSharp.Compiler.CodeAnalysis

let languageVersion version =
    let options, diagnostics =
        FSharpChecker.Create().GetParsingOptionsFromCommandLineArgs [ "--langversion:" + version; "Sample.fs" ]
    if not diagnostics.IsEmpty then failwithf "%A" diagnostics
    options.LangVersionText
