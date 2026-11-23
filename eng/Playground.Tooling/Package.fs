module Playground.Tooling.Package

open System
open System.IO
open System.Xml.Linq
open Playground.Tooling.ProcessRunner

let private pinPath root = Path.Combine(root, "workflows/assay.json")
let private recordPath root = Path.Combine(root, ".packages/producer.json")

let prepare playground engine =
    let root = playground.Directory
    let producer = context (Path.GetFullPath(engine))
    let pin = readJson (pinPath root)
    let version = stringProperty "version" pin
    let sdk = stringProperty "sdk" pin
    let revision = stringProperty "revision" pin
    let package = stringProperty "package" pin

    Workspace.requireSdk producer sdk
    if output producer [ "git"; "rev-parse"; "HEAD" ] <> revision then
        invalidOp "Engine checkout does not match workflows/assay.json"
    Workspace.requireClean producer

    // Unique package, feed, cache and tool paths keep concurrent/failed installs isolated.
    let runId = Guid.NewGuid().ToString("N")
    let feed = Path.Combine(root, ".packages", runId)
    let tools = Path.Combine(root, ".tools", runId)
    let logs = Path.Combine(root, "artifacts", "package", runId)
    Directory.CreateDirectory(feed) |> ignore
    let archive = Path.Combine(feed, $"{package}.{version}.nupkg")
    let config = Path.Combine(feed, "NuGet.Config")
    let toolName = if OperatingSystem.IsWindows() then "fsassay.exe" else "fsassay"
    let tool = Path.Combine(tools, toolName)
    let record = recordPath root
    let temporaryRecord = record + "." + runId

    try
        runOk producer (Path.Combine(logs, "restore.log"))
            [ "dotnet"; "restore"; "FsAssay.Stable.slnx"; "--locked-mode"; "-m:1" ]
        runOk producer (Path.Combine(logs, "pack.log"))
            [ "dotnet"; "pack"; "FsAssay.Runner/FsAssay.Runner.fsproj"; "-c"; "Release"; "--no-restore"; "-m:1"
              "--output"; feed ]
        let afterPack = output producer [ "git"; "rev-parse"; "HEAD" ]
        Workspace.requireClean producer
        if afterPack <> revision then invalidOp "Engine revision changed while packing"

        let document = XDocument.Parse("<configuration><packageSources><clear/><add key='producer'/></packageSources></configuration>")
        document.Descendants(XName.Get("add")) |> Seq.exactlyOne |> fun source ->
            source.SetAttributeValue(XName.Get("value"), feed)
        document.Save(config)

        let archiveHash = sha256 archive
        let install = playground |> withVariable "NUGET_PACKAGES" (Some (Path.Combine(feed, "cache")))
        runOk install (Path.Combine(logs, "install.log"))
            [ "dotnet"; "tool"; "install"; package; "--version"; version
              "--tool-path"; tools; "--configfile"; config; "--no-cache" ]

        let installed =
            {| sourcePin = pin
               sourceTree = output producer [ "git"; "rev-parse"; revision + "^{tree}" ]
               archive = Workspace.relativeFrom root archive
               archiveSha256 = archiveHash
               tool = Workspace.relativeFrom root tool
               toolSha256 = sha256 tool
               consumption = "isolated local archive; no registry publication" |}

        writeJson temporaryRecord installed
        File.Move(temporaryRecord, record, overwrite = true)
        printfn "Installed pinned FsAssay from %s (%s)" revision archiveHash
    with _ ->
        File.Delete(temporaryRecord)
        Directory.Delete(feed, recursive = true)
        if Directory.Exists(tools) then Directory.Delete(tools, recursive = true)
        reraise ()

let installed root =
    let record = readJson (recordPath root)
    let pin = readJson (pinPath root)
    if not (System.Text.Json.JsonElement.DeepEquals(pin, property "sourcePin" record)) then
        invalidOp "Local producer does not match the pinned source. Run prepare."
    let checkedPath name =
        let path = Path.Combine(root, stringProperty name record)
        if sha256 path <> stringProperty (name + "Sha256") record then
            failwithf "The installed producer's %s changed. Run prepare." name
        path
    checkedPath "archive" |> ignore
    record, checkedPath "tool"
