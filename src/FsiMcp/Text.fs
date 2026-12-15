/// Output capture and small JSON helpers shared by the server and the worker.
module FsiMcp.Text

open System.IO
open System.Text
open System.Text.Json

/// Bounds captured output even when a snippet prints continuously. Installed as Console.Out/Error so user code
/// (printfn, background threads) can never write into a protocol stream.
type Capture() =
    inherit TextWriter()
    let sb = StringBuilder()
    let limit = 65536
    let mutable dropped = 0L
    let keep count =
        let n = min count (limit - sb.Length)
        dropped <- dropped + int64 (count - n)
        n
    override _.Encoding = Encoding.UTF8
    override _.Write(c: char) = lock sb (fun () -> if keep 1 > 0 then sb.Append(c) |> ignore)
    override _.Write(s: string) = if not (isNull s) then lock sb (fun () -> sb.Append(s, 0, keep s.Length) |> ignore)
    override _.Write(buffer: char[], index: int, count: int) = lock sb (fun () -> sb.Append(buffer, index, keep count) |> ignore)

    /// Everything written since the last drain, with Windows line endings normalised to \n.
    member _.Drain() =
        lock sb (fun () ->
            if dropped > 0L then sb.Append($"\n... [{dropped} chars clipped]") |> ignore
            dropped <- 0L
            let s = sb.ToString()
            sb.Clear() |> ignore
            s.Replace("\r\n", "\n"))

/// Keep the head and the tail of long text (errors tend to be at the end).
let clip (max: int) (s: string) =
    if s.Length <= max then s
    else
        let head = max * 2 / 3
        let tail = max - head
        s.Substring(0, head) + $"\n... [{s.Length - max} chars clipped] ...\n" + s.Substring(s.Length - tail)

let formatBytes (b: float) =
    if b >= 1e9 then $"{b / 1e9:F1} GB"
    elif b >= 1e6 then $"{b / 1e6:F1} MB"
    else $"{b / 1e3:F0} KB"

let str (e: JsonElement) (name: string) =
    if e.ValueKind <> JsonValueKind.Object then ""
    else
        match e.TryGetProperty name with
        | true, v when v.ValueKind = JsonValueKind.String -> v.GetString()
        | _ -> ""

let argInt (a: JsonElement) (name: string) (dflt: int) =
    if a.ValueKind <> JsonValueKind.Object then dflt
    else
        match a.TryGetProperty name with
        | true, v when v.ValueKind = JsonValueKind.Number -> v.GetInt32()
        | _ -> dflt

let argBool (a: JsonElement) (name: string) (dflt: bool) =
    if a.ValueKind <> JsonValueKind.Object then dflt
    else
        match a.TryGetProperty name with
        | true, v when v.ValueKind = JsonValueKind.True -> true
        | true, v when v.ValueKind = JsonValueKind.False -> false
        | _ -> dflt

let emptyObject = JsonDocument.Parse("{}").RootElement.Clone()

/// One JSON message per line (MCP stdio framing; also the worker protocol).
let writeLine (w: TextWriter) (msg: obj) =
    lock w (fun () ->
        w.Write(JsonSerializer.Serialize<obj>(msg))
        w.Write('\n')
        w.Flush())
