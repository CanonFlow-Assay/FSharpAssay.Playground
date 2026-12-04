module Playground.Tooling.Mutations

open System
open System.IO
open System.Text.RegularExpressions
open System.Xml.Linq
open Playground.Tooling.ProcessRunner
open Playground.Tooling.Workspace

type Outcome =
    | Killed
    | Survived
    | Invalid

let private cases =
    [ "request-limit", "Wallet.Domain/Domain.fs", "elif amount>limit", "elif amount>=limit", Killed
      "positive-amount", "Wallet.Domain/Domain.fs", "amount<=0m", "amount<0m", Killed
      "replay-intent", "Wallet.Adapter/Adapter.fs", "previousWallet=wallet && previousAmount=amount", "previousWallet=wallet", Killed
      "wire-reference", "Wallet.Adapter/Adapter.fs", "reference=reference;status=\"accepted\"", "id=reference;status=\"accepted\"", Killed
      "http-conflict-status", "Wallet.Adapter/Adapter.fs", "match outcome with Conflict _ -> 409 | _ -> 200", "match outcome with Conflict _ -> 200 | _ -> 200", Killed
      "error-wording-gap", "Wallet.Adapter/Adapter.fs", "invalid-debit", "invalid-amount", Survived
      "invalid-source", "Wallet.Domain/Domain.fs", "elif amount>limit", "elif amount >", Invalid ]

let private parityCases =
    [ "parity-limit-inclusive", "WALLET-LIMIT-001", "elif amount>limit", "elif amount>=limit", Killed
      "parity-zero-amount", "WALLET-VALID-001", "amount<=0m", "amount<0m", Killed
      "parity-conflict-wallet", "WALLET-HISTORY-002", "previous.Wallet = wallet && previous.Amount = requested", "previous.Amount = requested", Killed
      "parity-max-cap-survivor", "WALLET-MAX-CAP-004", "999999999999.99m", "999999999999.98m", Survived
      "parity-compiler-invalid", "WALLET-INVALID-CTRL", "elif amount>limit", "elif amount >", Invalid ]

let private wallet = "samples/40-wallet"
let private testDirectory = "tests/Wallet.Tests"
let private testProject = testDirectory + "/Wallet.Tests.fsproj"
let private testCommand = [ "dotnet"; "run"; "--no-build"; "--project"; testProject; "-c"; "Release" ]

let private copyInputs root work inputs =
    for path in inputs do
        let target = Path.Combine(work, relativeFrom root path)
        Directory.CreateDirectory(Path.GetDirectoryName(target)) |> ignore
        File.Copy(path, target, true)

let private failedTrxNames (trxPath: string) =
    let ns = XNamespace.Get "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"
    let doc = XDocument.Load(trxPath)
    [| for el in doc.Descendants(ns + "UnitTestResult") do
           let outcome = match el.Attribute(XName.Get "outcome") with null -> "" | a -> a.Value
           let name = match el.Attribute(XName.Get "testName") with null -> "" | a -> a.Value
           if outcome = "Failed" then yield name |]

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

let runParityControls (context: Context) (outputDirectory: string) =
    Directory.CreateDirectory(outputDirectory) |> ignore
    let root = context.Directory
    let domainFile = Path.Combine(root, "samples/40-wallet/Wallet.Domain/Domain.fs")
    let originalBytes = File.ReadAllBytes(domainFile)
    let originalText = File.ReadAllText(domainFile)
    let parityProgHash = sha256 (Path.Combine(root, "tests/Parity.Tests/Program.fs"))
    let parityReqsHash = sha256 (Path.Combine(root, "tests/Parity.Tests/WalletRequirementsTests.fs"))

    let work = Path.Combine(Path.GetTempPath(), "fs-parity-mut-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory(work) |> ignore
    try
        for name in [ "global.json"; "Directory.Build.props"; "NuGet.Config" ] do
            File.Copy(Path.Combine(root, name), Path.Combine(work, name), true)
        let copyFolders = [ "cross-playground/native-cases.json"; "samples"; "tests/Parity.Tests" ]
        Directory.CreateDirectory(Path.Combine(work, "cross-playground")) |> ignore
        File.Copy(Path.Combine(root, "cross-playground/native-cases.json"), Path.Combine(work, "cross-playground/native-cases.json"), true)
        for folder in [ "samples"; "tests/Parity.Tests" ] do
            for file in filesUnder "*" (Path.Combine(root, folder)) do
                let dst = Path.Combine(work, relativeFrom root file)
                Directory.CreateDirectory(Path.GetDirectoryName(dst)) |> ignore
                File.Copy(file, dst, true)

        let workCtx = { context with Directory = work }
        runOk workCtx (Path.Combine(outputDirectory, "parity-restore.log"))
            [ "dotnet"; "restore"; "tests/Parity.Tests/Parity.Tests.fsproj"; "--locked-mode"; "-m:1" ]
        runOk workCtx (Path.Combine(outputDirectory, "parity-baseline-build.log"))
            [ "dotnet"; "build"; "tests/Parity.Tests/Parity.Tests.fsproj"; "--no-restore"; "-c"; "Release"; "-m:1" ]

        let baseTrxDir = Path.Combine(outputDirectory, "parity-baseline")
        runOk workCtx (Path.Combine(outputDirectory, "parity-baseline.log"))
            ([ "dotnet"; "run"; "--no-build"; "--project"; "tests/Parity.Tests/Parity.Tests.fsproj"; "-c"; "Release" ]
             @ reportArgs "baseline.trx" baseTrxDir)
        let baselineTotal = (passedTrx (Path.Combine(baseTrxDir, "baseline.trx")))["passed"]
        if baselineTotal <> 106 then
            failwithf "Expected 106 unchanged Expecto parity cases on baseline, observed %d." baselineTotal

        let targetDomain = Path.Combine(work, "samples/40-wallet/Wallet.Domain/Domain.fs")
        let rows = ResizeArray<_>()

        for id, reqId, anchor, replacement, expected in parityCases do
            if Regex.Matches(originalText, Regex.Escape(anchor)).Count <> 1 then
                failwithf "Parity wallet mutation anchor is not unique: %s" id
            let mutDir = Path.Combine(outputDirectory, id)
            Directory.CreateDirectory(mutDir) |> ignore
            let mutatedText = originalText.Replace(anchor, replacement, StringComparison.Ordinal)
            let lineNum = (originalText.Substring(0, originalText.IndexOf(anchor, StringComparison.Ordinal)) |> Seq.filter ((=) '\n') |> Seq.length) + 1
            try
                File.WriteAllText(targetDomain, mutatedText)
                let diffRes = run context (Path.Combine(mutDir, "mutant.diff")) [ 0; 1 ] 30 [ "git"; "diff"; "--no-index"; "--"; domainFile; targetDomain ]
                ignore diffRes

                let built =
                    run workCtx (Path.Combine(mutDir, "build.log")) [ 0; 1 ] 300
                        [ "dotnet"; "build"; "tests/Parity.Tests/Parity.Tests.fsproj"; "--no-restore"; "-c"; "Release"; "-m:1" ]

                let observed, countersOpt, failedNames, diagnostics =
                    if built.ExitCode <> 0 then
                        let fsCodes =
                            [| for m in Regex.Matches(built.Output + built.Error, @"error (FS\d+):") -> m.Groups[1].Value |]
                            |> Array.distinct
                        if Array.isEmpty fsCodes then
                            failwithf "%s: parity mutant build failed without an FS* compiler diagnostic." id
                        Invalid, None, [||], fsCodes
                    else
                        let trxDir = Path.Combine(mutDir, "trx")
                        let attempted =
                            run workCtx (Path.Combine(mutDir, "test.log")) [ 0; 2 ] 300
                                ([ "dotnet"; "run"; "--no-build"; "--project"; "tests/Parity.Tests/Parity.Tests.fsproj"; "-c"; "Release" ]
                                 @ reportArgs "tests.trx" trxDir)
                        let trxPath = Path.Combine(trxDir, "tests.trx")
                        let cnt = trxCounters trxPath
                        let passed, failed = cnt["passed"], cnt["failed"]
                        if cnt["total"] <> baselineTotal || passed + failed <> baselineTotal || cnt["notExecuted"] <> 0 || (attempted.ExitCode = 0) <> (failed = 0) then
                            invalidOp ("Unchanged Expecto parity suite did not complete cleanly for " + id)
                        let fNames = failedTrxNames trxPath
                        if id = "parity-limit-inclusive" then
                            let hit2000 = fNames |> Array.exists (fun n -> n.Contains("request-at-limit", StringComparison.Ordinal))
                            let hitState2000 = fNames |> Array.exists (fun n -> n.Contains("wallet-limit-exact-20-00-state", StringComparison.Ordinal))
                            let broke1999 = fNames |> Array.exists (fun n -> n.Contains("19-99", StringComparison.Ordinal) || n.Contains("below-limit", StringComparison.Ordinal))
                            let broke2001 = fNames |> Array.exists (fun n -> n.Contains("20-01", StringComparison.Ordinal) || n.Contains("above-limit", StringComparison.Ordinal))
                            if not hit2000 || not hitState2000 || broke1999 || broke2001 then
                                invalidOp "F# >= mutant must fail 20.00 equality assertions while keeping 19.99 and 20.01 green."
                        (if failed = 0 then Survived else Killed), Some cnt, fNames, [||]

                if observed <> expected then
                    failwithf "Unexpected F# parity mutation outcome for %s: expected %A, observed %A." id expected observed

                let row =
                    {| id = id
                       requirementId = reqId
                       source = "samples/40-wallet/Wallet.Domain/Domain.fs"
                       line = lineNum
                       find = anchor
                       replace = replacement
                       status = string observed
                       providesKillEvidence = (observed = Killed)
                       counters = countersOpt
                       failedTests = failedNames
                       compilerDiagnostics = diagnostics
                       reviewQuestion =
                           (if observed = Survived then "Should WALLET-MAX-CAP-004 assert the exact 999,999,999,999.99 upper cap in Parity.Tests?"
                            else "None (deterministic routing).") |}
                rows.Add(row, observed)
                writeJson (Path.Combine(outputDirectory, "parity-results.json")) (rows |> Seq.map fst |> Seq.toArray)
            finally
                File.WriteAllBytes(targetDomain, originalBytes)

        if sha256 domainFile <> sha256 targetDomain
           || sha256 (Path.Combine(root, "tests/Parity.Tests/Program.fs")) <> parityProgHash
           || sha256 (Path.Combine(root, "tests/Parity.Tests/WalletRequirementsTests.fs")) <> parityReqsHash then
            invalidOp "Original F# wallet domain or Parity.Tests changed during parity mutations."

        let executed = rows.ToArray()
        let decInput = Path.Combine(outputDirectory, "parity-decision-input.json")
        let candidates =
            executed |> Array.map (fun (row, _) ->
                let count name = row.counters |> Option.map (Map.find name) |> Option.defaultValue 0
                {| id = row.id; status = row.status; passed = count "passed"; failed = count "failed" |})
        writeJson decInput {| baselinePassed = baselineTotal; snapshotMatches = true; candidates = candidates |}

        let cli = "samples/50-decision-assist/DecisionAssist.Cli/DecisionAssist.Cli.fsproj"
        let decReport = Path.Combine(outputDirectory, "parity-decision.json")
        runOk context decReport [ "dotnet"; "run"; "--project"; cli; "--no-build"; "--no-restore"; "-c"; "Release"; "--"; decInput ]

        let expectedActions =
            executed |> Array.map (fun (row, outcome) ->
                row.id,
                match outcome with
                | Killed -> "NoInvestigation"
                | Survived -> "SurvivorReview"
                | Invalid -> "RepairCandidate")
        let actualActions =
            readJson decReport |> property "decisions" |> elements
            |> Array.map (fun item -> stringProperty "id" item, stringProperty "action" item)
        if actualActions <> expectedActions then
            invalidOp "Offline Decision Assist routing did not match F# parity wallet mutations."

        {| baselinePassed = baselineTotal
           total = executed.Length
           killed = executed |> Array.filter (fun (_, o) -> o = Killed) |> Array.length
           survived = executed |> Array.filter (fun (_, o) -> o = Survived) |> Array.length
           invalid = executed |> Array.filter (fun (_, o) -> o = Invalid) |> Array.length
           results = executed |> Array.map fst |}
    finally
        if Directory.Exists work then Directory.Delete(work, true)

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
            if passed <> 26 then invalidOp "The mutation baseline must execute all 26 unchanged wallet cases."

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

    let parityControls = runParityControls context (Path.Combine(outputDirectory, "parity-wallet"))
    writeJson (Path.Combine(outputDirectory, "parity-summary.json")) parityControls
    printfn "Five killed, one survivor, one invalid on real wallet; %d parity wallet controls routed." parityControls.total
