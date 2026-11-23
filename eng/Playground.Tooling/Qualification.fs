module Playground.Tooling.Qualification

open System
open System.IO
open System.Text.Json
open System.Text.RegularExpressions
open Playground.Tooling.ProcessRunner
open Playground.Tooling.Workspace

let private accountForSources context outputDirectory tool projectReceipt =
    let scanned = readJson projectReceipt
    let projectFiles =
        property "sources" scanned
        |> elements
        |> Array.filter (fun item -> stringProperty "disposition" item = "analyzed")
        |> Array.map (stringProperty "path")
        |> Set.ofArray

    let tracked =
        (output context [ "git"; "ls-files"; "-z" ]).Split('\u0000', StringSplitOptions.RemoveEmptyEntries)
        |> Array.filter (fun path -> [ ".fs"; ".fsi"; ".fsx" ] |> List.contains (Path.GetExtension(path)))
        |> Array.sort
    let loose = tracked |> Array.filter (fun path -> not (projectFiles.Contains(path)))

    let standalone, dispositions =
        if Array.isEmpty loose then
            None, Map.empty
        else
            if loose |> Array.exists (fun path -> path.Contains(',')) then
                invalidOp "The pinned FsAssay --files parser cannot address a comma in a path."
            let receipt = Path.Combine(outputDirectory, "standalone.json")
            let execution = run context (Path.Combine(outputDirectory, "standalone.log")) [ 2; 3 ] 600
                                [ tool; "check"; "--files"; String.concat "," loose; "--out-json"; receipt; Solution ]
            let raw = readJson receipt
            let rows =
                property "sources" raw
                |> elements
                |> Array.map (fun item -> stringProperty "path" item, stringProperty "disposition" item)
            if (Array.map fst rows |> Set.ofArray) <> Set.ofArray loose then
                invalidOp "Standalone receipt does not account for every requested path."
            Some {| outcome = stringProperty "outcome" raw; sha256 = sha256 receipt; exitCode = execution.ExitCode |},
            Map.ofArray rows

    let rows =
        tracked |> Array.map (fun path ->
            let lane, disposition, rawDisposition =
                match dispositions.TryFind(path) with
                | None -> "project", "analyzed", "analyzed"
                | Some "compiler-incomplete" when Path.GetExtension(path) <> ".fs" ->
                    "standalone", "unsupported-extension", "compiler-incomplete"
                | Some disposition -> "standalone", disposition, disposition
            {| path = path
               sha256 = sha256 (Path.Combine(context.Directory, path))
               lane = lane
               disposition = disposition
               receiptDisposition = rawDisposition |})
    writeJson (Path.Combine(outputDirectory, "source-coverage.json"))
        {| candidate = property "candidate" scanned
           projectReceiptSha256 = sha256 projectReceipt
           standalone = standalone
           files = rows |}
    let analyzed = rows |> Array.filter (fun row -> row.disposition = "analyzed") |> Array.length
    printfn "Source inventory: %d tracked F# paths, %d analyzed" rows.Length analyzed

let private auditDependencies context outputDirectory expectedProjects =
    let auditPath = Path.Combine(outputDirectory, "dependency-audit.json")
    runOk context auditPath [ "dotnet"; "list"; Solution; "package"; "--vulnerable"; "--include-transitive"; "--format"; "json" ]
    let audit = readJson auditPath
    let projects = property "projects" audit |> elements
    let auditedProjects =
        projects |> Array.map (stringProperty "path" >> relativeFrom context.Directory) |> Array.sort
    if (tryProperty "problems" audit |> Option.exists (elements >> Array.isEmpty >> not))
       || auditedProjects <> expectedProjects then
        invalidOp "Incomplete NuGet advisory evidence."

    let affected framework =
        [ "topLevelPackages"; "transitivePackages" ]
        |> List.exists (fun name -> tryProperty name framework |> Option.exists (elements >> Array.isEmpty >> not))
    // The vulnerability-only listing omits frameworks for projects with no findings.
    if projects |> Array.exists (fun project ->
        tryProperty "frameworks" project |> Option.exists (elements >> Array.exists affected)) then
        invalidOp "NuGet advisory findings require review. Inspect dependency-audit.json."

let private legacyTests context outputDirectory (projects: string array) =
    projects
    |> Array.filter (fun path -> path.StartsWith("samples/10-enterprise/") && path.Contains("/tests/"))
    |> Array.mapi (fun index project ->
        if Path.GetFileName(project) = "BankingCore.Tests.fsproj" then
            let log = Path.Combine(outputDirectory, "legacy-banking.log")
            let result = run context log [ 0 ] 600
                            [ "dotnet"; "run"; "--no-build"; "--project"; project; "-c"; "Release"; "--"; "--summary" ]
            let plain = Regex.Replace(result.Output, "\u001b\\[[0-?]*[ -/]*[@-~]", "")
            let passed = Regex.Match(plain, @"Passed:\s*(\d+)")
            if not passed.Success || int passed.Groups[1].Value <> 8 then
                invalidOp "The banking suite did not execute all eight retained cases."
            project, box {| passed = 8; adapter = "Expecto console"; limit = "includes demonstration exploit and generator checks" |}
        else
            let results = Path.Combine(outputDirectory, $"legacy-{index}")
            runOk context (results + ".log")
                [ "dotnet"; "test"; project; "--no-build"; "--no-restore"; "-c"; "Release"
                  "--logger"; "trx;LogFileName=tests.trx"; "--results-directory"; results ]
            project, box (passedTrx (Path.Combine(results, "tests.trx"))))

let private acceptanceTests context outputDirectory policy =
    property "requiredTests" policy
    |> elements
    |> Array.map (fun test ->
        let project = stringProperty "project" test
        let name = Path.GetFileNameWithoutExtension(project)
        let results = Path.Combine(outputDirectory, name)
        let command =
            [ "dotnet"; "run"; "--project"; project; "--no-build"; "-c"; "Release" ]
            @ reportArgs "tests.trx" results
        runOk context (Path.Combine(outputDirectory, name + ".log")) command
        let counters = passedTrx (Path.Combine(results, "tests.trx"))
        if counters["passed"] < intProperty "minimumPassed" test then
            failwithf "Required suite %s executed fewer tests than its locked minimum." name
        project, box counters)

let private assay context outputDirectory (producer: JsonElement, tool) =
    let environment = context |> withVariable "DOTNET_ROLL_FORWARD" None
    writeJson (Path.Combine(outputDirectory, "assay-environment.json")) {| DOTNET_ROLL_FORWARD = (null: string) |}
    writeJson (Path.Combine(outputDirectory, "producer.json")) producer
    for mode, exit, outcome, authoritative in
        [ "verify", 0, "Pass", true; "check", 2, "Inconclusive", false ] do
        let destination = Path.Combine(outputDirectory, mode)
        Directory.CreateDirectory(destination) |> ignore
        let receipt = Path.Combine(destination, "receipt.json")
        let args =
            [ tool; mode; "--out-json"; receipt
              "--out-sarif"; Path.Combine(destination, "findings.sarif")
              "--assessment-json"; Path.Combine(destination, "assessment.json")
              "--ratecard-md"; Path.Combine(destination, "report.md")
              "--material-html"; Path.Combine(destination, "report.html") ]
        let tests = if mode = "verify" then [ "--test-artifacts"; Path.Combine(destination, "tests") ] else []
        run environment (Path.Combine(outputDirectory, mode + ".log")) [ exit ] 900 (args @ tests @ [ Solution ]) |> ignore
        let raw = readJson receipt
        let runtime = property "toolchain" raw |> stringProperty "runtimeVersion"
        if not (runtime.StartsWith("11.", StringComparison.Ordinal)) then
            invalidOp "FsAssay must use the .NET 11 runtime for this workspace."
        if stringProperty "outcome" raw <> outcome || (property "authoritative" raw).GetBoolean() <> authoritative then
            failwithf "FsAssay %s emitted an unexpected verdict. Inspect %s." mode receipt

    accountForSources environment outputDirectory tool (Path.Combine(outputDirectory, "verify/receipt.json"))

let runAll context outputDirectory development =
    let root = context.Directory
    let outputDirectory = newOutput outputDirectory
    let producer =
        if development then None
        else
            requireClean context
            Some (Package.installed root)
    writeSourceIdentity context outputDirectory
    provenance root false
    let sdk = readJson (Path.Combine(root, "global.json")) |> property "sdk" |> stringProperty "version"
    requireSdk context sdk
    let projects = activeProjects root
    let policy = readJson (Path.Combine(root, "fsassay-policy.lock.json"))
    runOk context (Path.Combine(outputDirectory, "restore.log")) [ "dotnet"; "restore"; Solution; "--locked-mode"; "-m:1" ]
    runOk context (Path.Combine(outputDirectory, "build.log"))
        [ "dotnet"; "build"; Solution; "--no-restore"; "-c"; "Release"; "-m:1" ]
    auditDependencies context outputDirectory projects
    let legacy = legacyTests context outputDirectory projects
    let acceptance =
        Postgres.withFixture context outputDirectory (fun fixture ->
            Postgres.replaySchemas fixture outputDirectory
            let acceptance = acceptanceTests fixture.Tests outputDirectory policy
            producer |> Option.iter (fun installed ->
                requireClean context
                assay fixture.Tests outputDirectory installed)
            acceptance)
    provenance root false
    if not development then requireClean context

    writeJson (Path.Combine(outputDirectory, "summary.json"))
        {| candidate = output context [ "git"; "rev-parse"; "HEAD" ]
           sdk = sdk
           projects = projects.Length
           tests = Array.append legacy acceptance |> Map.ofArray
           authorityRequested = not development
           limits =
             [ "Legacy dummy properties are not behavioral coverage"
               "Zero admitted analyzer blocking/advisory rules"
               "Imported TypeScript client tests are retained provenance, outside current qualification"
               "Frontend and historical legacy playground excluded from active qualification"
               "Drift, migrations and hostile SQL are retained outside initial schema replay" ] |}
    printfn "Qualification completed for %d projects. Evidence: %s" projects.Length outputDirectory
