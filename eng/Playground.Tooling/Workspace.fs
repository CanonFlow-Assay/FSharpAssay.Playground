module Playground.Tooling.Workspace

open System
open System.IO
open System.Text.Json
open System.Xml.Linq
open Playground.Tooling.ProcessRunner

[<Literal>]
let Solution = "FSharpAssay.Playground.slnx"

let relativeFrom root path = Path.GetRelativePath(root, path).Replace('\\', '/')

let requireSdk context expected =
    if output context [ "dotnet"; "--version" ] <> expected then
        invalidOp ("Use the exact .NET SDK " + expected)

let gitStatus context = output context [ "git"; "status"; "--porcelain" ]

let requireClean context =
    if gitStatus context <> "" then invalidOp ("A clean committed checkout is required: " + context.Directory)

let writeSourceIdentity context outputDirectory =
    let root = context.Directory
    let hashes =
        [ Solution; "global.json"; "Directory.Build.props"; "NuGet.Config"; ".fsassayrc"; "fsassay-policy.lock.json"
          "workflows/assay.json"; "docs/import-manifest.json"; "docs/migration-changes.json" ]
        |> List.map (fun path -> path, sha256 (Path.Combine(root, path)))
        |> Map.ofList

    writeJson (Path.Combine(outputDirectory, "source.json"))
        {| commit = output context [ "git"; "rev-parse"; "HEAD" ]
           tree = output context [ "git"; "rev-parse"; "HEAD^{tree}" ]
           gitStatus = gitStatus context
           toolingAssemblySha256 = sha256 (typeof<Context>.Assembly.Location)
           sha256 = hashes |}

type private ImportState =
    { Path: string
      OriginalSha256: string
      CurrentSha256: string
      Disposition: string }

let provenance root record =
    let manifest = readJson (Path.Combine(root, "docs/import-manifest.json"))
    let ledger = Path.Combine(root, "docs/migration-changes.json")
    let rows =
        property "files" manifest
        |> elements
        |> Array.map (fun item ->
            let path = stringProperty "path" item
            let original = stringProperty "sha256" item
            let fullPath = Path.Combine(root, path)
            if not (File.Exists(fullPath)) then invalidOp ("Missing import: " + path)
            let current = sha256 fullPath
            { Path = path
              OriginalSha256 = original
              CurrentSha256 = current
              Disposition = if current = original then "retained" else "adapted; see docs/scrutiny.md" })

    if record then
        // Keep the ledger's field order for reviewed, minimal diffs.
        let temporary = ledger + ".tmp-" + Guid.NewGuid().ToString("N")
        try
            do
                use stream = File.Create(temporary)
                use writer = new Utf8JsonWriter(stream, JsonWriterOptions(Indented = true))
                writer.WriteStartArray()
                for row in rows do
                    writer.WriteStartObject()
                    writer.WriteString("path", row.Path)
                    writer.WriteString("originalSha256", row.OriginalSha256)
                    writer.WriteString("currentSha256", row.CurrentSha256)
                    writer.WriteString("disposition", row.Disposition)
                    writer.WriteEndObject()
                writer.WriteEndArray()
                writer.Flush()
                stream.WriteByte(10uy)
            File.Move(temporary, ledger, overwrite = true)
        finally
            File.Delete(temporary)
    else
        let expected = readJson ledger |> elements
        let matches (row: JsonElement) item =
            row.EnumerateObject() |> Seq.length = 4
            && stringProperty "path" row = item.Path
            && stringProperty "originalSha256" row = item.OriginalSha256
            && stringProperty "currentSha256" row = item.CurrentSha256
            && stringProperty "disposition" row = item.Disposition

        if expected.Length <> rows.Length || not (Array.forall2 matches expected rows) then
            invalidOp "Import drift. Review the change before explicitly recording it."

    let adapted = rows |> Array.filter (fun item -> item.CurrentSha256 <> item.OriginalSha256) |> Array.length
    printfn "%d retained imports; %d adapted files" rows.Length adapted

let checkCatalogue root pairedRepository =
    let directory = Path.Combine(root, "cross-playground")
    let manifest = readJson (Path.Combine(directory, "manifest.json"))
    let sources = property "sources" manifest
    for language in [ "csharp"; "fsharp" ] do
        let entry = property language sources
        let archive = Path.Combine(directory, stringProperty "archive" entry)
        if sha256 archive <> stringProperty "sha256" entry then
            failwithf "The %s archive checksum differs from the catalogue." language

    let path = Path.Combine(directory, "native-cases.json")
    let catalogue = readJson path
    let validId (value: string) = not (String.IsNullOrEmpty(value))
    let validGroup (items: JsonElement array) =
        let ids = items |> Array.map (stringProperty "id")
        items.Length > 0 && Array.forall validId ids && (Array.distinct ids).Length = items.Length
    let validSample sample =
        let original = stringProperty "original" sample
        let cases = property "cases" sample |> elements
        (original.StartsWith("csharp:samples/", StringComparison.Ordinal)
         || original.StartsWith("fsharp:samples/", StringComparison.Ordinal))
        && validGroup cases
        && (cases |> Array.forall (fun item ->
            (property "input" item).ValueKind = JsonValueKind.Array
            && (property "expected" item).ValueKind = JsonValueKind.String))

    let samples = property "samples" catalogue |> elements
    if intProperty "schemaVersion" catalogue <> 1 || not (validGroup samples && Array.forall validSample samples) then
        invalidOp "Invalid native case catalogue"

    pairedRepository |> Option.iter (fun repository ->
        let paired = Path.Combine(repository, "cross-playground/native-cases.json")
        if sha256 path <> sha256 paired then invalidOp "The paired native case catalogues differ")
    printfn "Archive digests and native case catalogue verified."

let filesUnder pattern root =
    let ignored = set [ "bin"; "obj"; "node_modules" ]
    let options = EnumerationOptions(AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false)
    let rec walk folder =
        seq {
            yield! Directory.EnumerateFiles(folder, pattern, options)
            for child in Directory.EnumerateDirectories(folder, "*", options) do
                if not (ignored.Contains(Path.GetFileName(child))) then yield! walk child
        }
    walk root

let activeProjects root =
    let projects =
        [ "samples"; "tests"; "eng" ]
        |> Seq.collect (fun folder -> filesUnder "*.fsproj" (Path.Combine(root, folder)))
        |> Seq.map (relativeFrom root)
        |> Seq.sort
        |> Seq.toArray

    let solution = XDocument.Load(Path.Combine(root, Solution))
    let declared =
        solution.Root.Elements(XName.Get("Project"))
        |> Seq.map (fun project -> project.Attribute(XName.Get("Path")).Value)
        |> Seq.sort
        |> Seq.toArray
    if declared <> projects then invalidOp "Solution must inventory every active F# project"

    for project in projects do
        let document = XDocument.Load(Path.Combine(root, project))
        let frameworks =
            document.Descendants()
            |> Seq.choose (fun node ->
                match node.Name.LocalName with
                | "TargetFramework" | "TargetFrameworks" -> Some node.Value
                | _ -> None)
            |> Seq.toList
        if frameworks <> [ "net11.0" ] then failwithf "Expected an explicit net11.0 target in %s" project
    projects

let trxCounters (path: string) =
    let document = XDocument.Load(path)
    match document.Descendants() |> Seq.filter (fun node -> node.Name.LocalName = "Counters") |> Seq.toList with
    | [ counters ] -> counters.Attributes() |> Seq.map (fun item -> item.Name.LocalName, int item.Value) |> Map.ofSeq
    | _ -> invalidOp ("Expected one TRX counter set in " + path)

let passedTrx path =
    let counters = trxCounters path
    let passed = Map.find "passed" counters
    if passed < 1 || passed <> Map.find "total" counters then
        invalidOp ("Missing, failed or skipped tests in " + path)
    counters

let reportArgs filename results =
    [ "--"; "--report-trx"; "--report-trx-filename"; filename; "--results-directory"; results ]
