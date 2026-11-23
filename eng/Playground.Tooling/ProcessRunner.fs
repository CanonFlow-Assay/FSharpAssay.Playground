module Playground.Tooling.ProcessRunner

open System
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Text.Json
open System.Threading
open System.Threading.Tasks

let sha256 path =
    use stream = File.OpenRead(path)
    SHA256.HashData(stream) |> Convert.ToHexStringLower

let writeJson path value =
    let options = JsonSerializerOptions(WriteIndented = true)
    File.WriteAllText(path, JsonSerializer.Serialize(value, options) + "\n")

let readJson path =
    use document = JsonDocument.Parse(File.ReadAllText(path))
    document.RootElement.Clone()

let property (name: string) (json: JsonElement) = json.GetProperty(name)
let tryProperty (name: string) (json: JsonElement) =
    match json.TryGetProperty(name) with
    | true, value -> Some value
    | false, _ -> None

let asString (json: JsonElement) = json.GetString()
let asInt (json: JsonElement) = json.GetInt32()
let elements (json: JsonElement) = json.EnumerateArray() |> Seq.toArray
let stringProperty name json = property name json |> asString
let intProperty name json = property name json |> asInt

type Context =
    { Directory: string
      Environment: Map<string, string option>
      Secrets: string list }

type Result =
    { ExitCode: int
      TimedOut: bool
      Output: string
      Error: string }

let context directory =
    { Directory = directory
      Environment =
        [ "DOTNET_CLI_TELEMETRY_OPTOUT", Some "1"
          "TESTINGPLATFORM_TELEMETRY_OPTOUT", Some "1"
          "MSBUILDDISABLENODEREUSE", Some "1" ]
        |> Map.ofList
      Secrets = [] }

let withVariable name value context =
    { context with Environment = Map.add name value context.Environment }

let redact context (value: string) =
    context.Secrets
    |> List.fold (fun (text: string) secret -> text.Replace(secret, "[redacted]", StringComparison.Ordinal)) value

let capture context (seconds: int) input (command: string list) =
    match command with
    | [] -> invalidArg (nameof command) "An executable is required"
    | executable :: arguments ->
        let startInfo =
            ProcessStartInfo(
                executable,
                WorkingDirectory = context.Directory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = Option.isSome input
            )

        arguments |> List.iter startInfo.ArgumentList.Add
        for KeyValue(name, value) in context.Environment do
            match value with
            | Some text -> startInfo.Environment[name] <- text
            | None -> startInfo.Environment.Remove(name) |> ignore

        use child = Process.Start(startInfo)
        use limit = new CancellationTokenSource(TimeSpan.FromSeconds(float seconds))
        let stdout = child.StandardOutput.ReadToEndAsync()
        let stderr = child.StandardError.ReadToEndAsync()

        let sendInput =
            task {
                match input with
                | Some (text: string) ->
                    use writer = child.StandardInput
                    // A failing consumer may stop reading before EOF. Keep its exit and logs.
                    try
                        do! writer.WriteAsync(text.AsMemory(), limit.Token)
                    with :? IOException -> ()
                | None -> ()
            }

        let exited = child.WaitForExitAsync(limit.Token)
        let observed = Task.WhenAll([| sendInput :> Task; exited; stdout :> Task; stderr :> Task |])
        let timedOut =
            try
                observed.WaitAsync(limit.Token).GetAwaiter().GetResult()
                false
            with :? OperationCanceledException ->
                if not child.HasExited then
                    try child.Kill(entireProcessTree = true)
                    with :? InvalidOperationException when child.HasExited -> ()
                if not (child.WaitForExit(5000)) then
                    invalidOp ("Could not stop timed-out command: " + executable)
                true

        let read (stream: Task<string>) =
            try stream.WaitAsync(TimeSpan.FromSeconds(5.)).GetAwaiter().GetResult()
            with :? TimeoutException -> "[The command left an output pipe open after exit.]"

        { ExitCode = child.ExitCode
          TimedOut = timedOut
          Output = redact context (read stdout)
          Error = redact context (read stderr) }

let requireSuccess command result =
    if result.TimedOut || result.ExitCode <> 0 then
        failwithf "%s failed (exit %d, timeout %b)\n%s%s"
            (String.concat " " command) result.ExitCode result.TimedOut result.Output result.Error
    result.Output.Trim()

let output context command =
    capture context 30 None command |> requireSuccess command

let run context log expected seconds command =
    Directory.CreateDirectory(Path.GetDirectoryName(log: string)) |> ignore
    let result = capture context seconds None command
    File.WriteAllText(log, result.Output)
    let stderr =
        if String.IsNullOrEmpty(result.Error) then
            None
        else
            let path = log + ".stderr"
            File.WriteAllText(path, result.Error)
            Some {| log = path; sha256 = sha256 path |}

    writeJson (Path.ChangeExtension(log, ".receipt.json"))
        {| command = command
           workingDirectory = context.Directory
           exitCode = result.ExitCode
           timedOut = result.TimedOut
           log = log
           sha256 = sha256 log
           stderr = stderr |}

    if result.TimedOut || not (List.contains result.ExitCode expected) then
        failwithf "%s failed (exit %d, timeout %b). Inspect %s." (List.head command) result.ExitCode result.TimedOut log
    result

let runOk context log command =
    run context log [ 0 ] 600 command |> ignore

let newOutput path =
    let path = Path.GetFullPath(path) |> Path.TrimEndingDirectorySeparator
    if Path.Exists(path) then invalidOp ("Output must be a new directory: " + path)
    let parent = Directory.CreateDirectory(Path.GetDirectoryName(path))
    let staging = parent.CreateSubdirectory(".qualification-" + Guid.NewGuid().ToString("N"))
    try
        Directory.Move(staging.FullName, path)
    with _ ->
        staging.Delete()
        reraise ()
    path
