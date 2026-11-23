module Playground.Tooling.Mutations

open System
open System.IO
open System.Text.RegularExpressions
open Playground.Tooling.ProcessRunner
open Playground.Tooling.Workspace

type private Outcome =
    | Killed
    | Survived
    | Invalid

let private cases =
    [ "request-limit", "Wallet.Domain/Domain.fs", "elif amount>limit", "elif amount>=limit", Killed
      "positive-amount", "Wallet.Domain/Domain.fs", "amount<=0m", "amount<0m", Killed
      "replay-intent", "Wallet.Adapter/Adapter.fs", "previousWallet=wallet && previousAmount=amount", "previousWallet=wallet", Killed
      "wire-reference", "Wallet.Adapter/Adapter.fs", "reference=reference;status=\"accepted\"", "id=reference;status=\"accepted\"", Killed
      "error-wording-gap", "Wallet.Adapter/Adapter.fs", "invalid-debit", "invalid-amount", Survived
      "invalid-source", "Wallet.Domain/Domain.fs", "elif amount>limit", "elif amount >", Invalid ]

let private wallet = "samples/40-wallet"
let private testDirectory = "tests/Wallet.Tests"
let private testProject = testDirectory + "/Wallet.Tests.fsproj"
let private testCommand = [ "dotnet"; "run"; "--no-build"; "--project"; testProject; "-c"; "Release" ]

let private copyInputs root work inputs =
    for path in inputs do
        let target = Path.Combine(work, relativeFrom root path)
        Directory.CreateDirectory(Path.GetDirectoryName(target)) |> ignore
        File.Copy(path, target)

let private execute fixture outputDirectory baselinePassed inputs (id, source, anchor, replacement, expected) =
    printfn "Mutation %s" id
    let work = Path.Combine(outputDirectory, id)
    let candidate = { fixture with Directory = work }
    copyInputs fixture.Directory work inputs
    let path = Path.Combine(work, wallet, source)
    let original = File.ReadAllText(path)
    if Regex.Matches(original, Regex.Escape(anchor)).Count <> 1 then
        failwithf "Mutation anchor is not unique: %s" id
    File.WriteAllText(path, original.Replace(anchor, replacement, StringComparison.Ordinal))
    let built =
        run candidate (Path.Combine(work, "build.log")) [ 0; 1 ] 600
            [ "dotnet"; "build"; testProject; "-c"; "Release"; "-m:1"; "-p:RestoreLockedMode=true" ]

    let before, expanded, counters =
        if built.ExitCode <> 0 then
            if not (Regex.IsMatch(built.Output + built.Error, @"error FS\d+:")) then
                failwithf "%s: build failed without an F# compiler diagnostic." id
            Invalid, Invalid, None
        else
            let before = Path.Combine(work, "before")
            let weak = testCommand @ reportArgs "tests.trx" before
                       @ [ "--filter"; "FullyQualifiedName~reference normalization is explicit" ]
            runOk candidate (Path.Combine(work, "before.log")) weak
            if (passedTrx (Path.Combine(before, "tests.trx")))["passed"] <> 1 then
                invalidOp "The weak suite did not execute its single unchanged acceptance case."

            let expanded = Path.Combine(work, "expanded")
            let attempted = run candidate (Path.Combine(work, "expanded.log")) [ 0; 2 ] 600
                                (testCommand @ reportArgs "tests.trx" expanded)
            let counters = trxCounters (Path.Combine(expanded, "tests.trx"))
            let passed, failed = counters["passed"], counters["failed"]
            if counters["total"] <> baselinePassed
               || passed + failed <> baselinePassed
               || counters["notExecuted"] <> 0
               || (attempted.ExitCode = 0) <> (failed = 0) then
                invalidOp "The expanded mutation suite did not execute all unchanged tests."
            let outcome = if failed = 0 then Survived else Killed
            Survived, outcome, Some counters

    {| id = id; source = source; find = anchor; replace = replacement; expected = string expected
       before = string before; expanded = string expanded; counters = counters |}, expanded

let runAll context outputDirectory =
    let root = context.Directory
    let outputDirectory = Path.GetFullPath(outputDirectory)
    let inputs =
        [ wallet; testDirectory ] |> List.collect (fun folder ->
            let folder = Path.Combine(root, folder)
            let relative = Path.GetRelativePath(folder, outputDirectory)
            if relative <> ".." && not (relative.StartsWith(".." + string Path.DirectorySeparatorChar)) && not (Path.IsPathRooted(relative)) then
                invalidOp "Mutation output must be outside the source directories it copies."
            filesUnder "*" folder |> Seq.toList)
    let inputs = inputs @ ([ "global.json"; "Directory.Build.props"; "NuGet.Config" ] |> List.map (fun path -> Path.Combine(root, path)))
    let outputDirectory = newOutput outputDirectory
    let bindings = inputs |> List.map (fun path -> (relativeFrom root path), sha256 path) |> Map.ofList
    writeJson (Path.Combine(outputDirectory, "source-bindings.json")) bindings

    let baseline, executed =
        Postgres.withFixture context outputDirectory (fun fixture ->
            runOk fixture.Tests (Path.Combine(outputDirectory, "baseline.log"))
                (testCommand @ reportArgs "baseline.trx" outputDirectory)
            let passed = (passedTrx (Path.Combine(outputDirectory, "baseline.trx")))["passed"]
            if passed <> 22 then invalidOp "The mutation baseline must execute all 22 unchanged wallet cases."

            let rows = ResizeArray<_>()
            for (id, _, _, _, expected) as mutation in cases do
                let row, outcome = execute fixture.Tests outputDirectory passed inputs mutation
                rows.Add(row, outcome)
                writeJson (Path.Combine(outputDirectory, "results.json")) (rows |> Seq.map fst |> Seq.toArray)
                if outcome <> expected then failwithf "Unexpected mutation result: %s. Inspect results.json." id
            passed, rows.ToArray())

    if bindings |> Map.exists (fun path hash -> sha256 (Path.Combine(root, path)) <> hash) then
        invalidOp "Source changed while mutations ran."

    let execution = Path.Combine(outputDirectory, "decision-input.json")
    let candidates =
        executed |> Array.map (fun (row, _) ->
            let count name = row.counters |> Option.map (Map.find name) |> Option.defaultValue 0
            {| id = row.id; status = row.expanded; passed = count "passed"; failed = count "failed" |})
    writeJson execution {| baselinePassed = baseline; snapshotMatches = true; candidates = candidates |}

    let cli = "samples/50-decision-assist/DecisionAssist.Cli/DecisionAssist.Cli.fsproj"
    let report = Path.Combine(outputDirectory, "decision.json")
    runOk context report [ "dotnet"; "run"; "--project"; cli; "--no-build"; "--no-restore"; "-c"; "Release"; "--"; execution ]
    let expected =
        executed |> Array.map (fun (row, outcome) ->
            row.id,
            match outcome with
            | Killed -> "NoInvestigation"
            | Survived -> "SurvivorReview"
            | Invalid -> "RepairCandidate")
    let actual =
        readJson report |> property "decisions" |> elements
        |> Array.map (fun item -> stringProperty "id" item, stringProperty "action" item)
    if actual <> expected then invalidOp "Decision Assist routing did not match executed evidence."
    printfn "Four killed, one survivor, one invalid. Offline Decision Assist routed all six results."
