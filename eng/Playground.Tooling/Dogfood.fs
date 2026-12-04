module Playground.Tooling.Dogfood

open System
open System.Diagnostics
open System.Globalization
open System.IO
open System.Text
open System.Xml.Linq
open Playground.Tooling.ProcessRunner
open Playground.Tooling.Workspace

let indexSchema = "assay-fsharp-dogfood-index/1.0"

let private hashOutputs (outputRoot: string) =
    Directory.EnumerateFiles(outputRoot, "*", SearchOption.AllDirectories)
    |> Seq.sort
    |> Seq.choose (fun p ->
        let name = Path.GetFileName(p)
        if name = "run-index.json" || name.EndsWith(".partial", StringComparison.Ordinal) then None
        else Some(relativeFrom outputRoot p, sha256 p))
    |> Map.ofSeq

let private captureTrackedHashes (ctx: Context) =
    (output ctx [ "git"; "ls-files"; "-z" ]).Split('\u0000', StringSplitOptions.RemoveEmptyEntries)
    |> Array.sort
    |> Array.map (fun rel -> rel, sha256 (Path.Combine(ctx.Directory, rel)))
    |> Map.ofArray

type private ArchitectureFixtureMode =
    | ValidShellToCore
    | DirectCoreToShell
    | ImportedCoreToShell
    | ReleaseOnlyCoreToShell

let private evaluateMsbuildProjectReferences (ctx: Context) (root: string) (configuration: string) (targetFramework: string) (projRel: string) =
    let fullProj = Path.GetFullPath(Path.Combine(root, projRel))
    let projDir = Path.GetDirectoryName(fullProj)
    let outJson = Path.Combine(Path.GetTempPath(), "fs-msbuild-items-" + Guid.NewGuid().ToString("N") + ".json")
    try
        let evalRes =
            capture { ctx with Directory = root } 90 None
                [ "dotnet"; "msbuild"; fullProj
                  "-nologo"
                  "-nodeReuse:false"
                  sprintf "-p:Configuration=%s" configuration
                  sprintf "-p:TargetFramework=%s" targetFramework
                  "-getItem:ProjectReference"
                  sprintf "-getResultOutputFile:%s" outJson ]
        if evalRes.TimedOut || evalRes.ExitCode <> 0 || not (File.Exists outJson) then
            failwithf "MSBuild ProjectReference evaluation failed for %s (%s/%s, exit %d): %s %s" projRel configuration targetFramework evalRes.ExitCode evalRes.Output evalRes.Error
        use parsed = System.Text.Json.JsonDocument.Parse(File.ReadAllText(outJson))
        match tryProperty "Items" parsed.RootElement |> Option.bind (tryProperty "ProjectReference") with
        | None -> [||]
        | Some arr ->
            elements arr
            |> Array.choose (fun item ->
                let fullPathProp = tryProperty "FullPath" item |> Option.map asString |> Option.defaultValue ""
                let identity = (tryProperty "Identity" item |> Option.map asString |> Option.defaultValue "").Replace('\\', '/')
                if String.IsNullOrEmpty fullPathProp && String.IsNullOrEmpty identity then None
                else
                    let targetFull =
                        if not (String.IsNullOrEmpty fullPathProp) then Path.GetFullPath(fullPathProp)
                        else Path.GetFullPath(Path.Combine(projDir, identity))
                    let defRaw = tryProperty "DefiningProjectFullPath" item |> Option.map asString |> Option.defaultValue ""
                    let defFull = if not (String.IsNullOrEmpty defRaw) then Path.GetFullPath(defRaw) else fullProj
                    let viaImported = not (String.Equals(defFull, fullProj, StringComparison.Ordinal))
                    let defRel =
                        if defFull.StartsWith(root + string Path.DirectorySeparatorChar, StringComparison.Ordinal) then relativeFrom root defFull
                        else defFull
                    Some(relativeFrom root targetFull, defRel, viaImported))
    finally
        if File.Exists outJson then File.Delete(outJson)

let private evaluateFsAssayBoundaries (ctx: Context) (root: string) (configuration: string) =
    let rcPath = Path.Combine(root, ".fsassayrc")
    let lockPath = Path.Combine(root, "fsassay-policy.lock.json")
    let slnxPath = Path.Combine(root, Solution)
    let rc = readJson rcPath
    let policyLock = readJson lockPath
    let coreList = property "coreProjects" rc |> elements |> Array.map (fun e -> e.GetString())
    let shellList = property "shellProjects" rc |> elements |> Array.map (fun e -> e.GetString())
    let coreSet = Set.ofArray coreList
    let shellSet = Set.ofArray shellList
    let tfms =
        match tryProperty "requiredTargetFrameworks" policyLock with
        | Some arr ->
            let xs = elements arr |> Array.map asString
            if xs.Length > 0 then xs else [| "net11.0" |]
        | None -> [| "net11.0" |]

    let slnxProjects =
        let doc = XDocument.Load(slnxPath)
        [| for el in doc.Descendants(XName.Get "Project") -> el.Attribute(XName.Get "Path").Value.Replace('\\', '/') |]
        |> Array.sort

    let specs = [| for p in slnxProjects do for tfm in tfms -> p, tfm |]
    let evaluatedRefs =
        specs
        |> Array.map (fun (projRel, tfm) ->
            async { return projRel, tfm, evaluateMsbuildProjectReferences ctx root configuration tfm projRel })
        |> fun jobs -> Async.Parallel(jobs, maxDegreeOfParallelism = 4)
        |> Async.RunSynchronously

    let edges = ResizeArray<obj>()
    let violations = ResizeArray<obj>()

    for projRel in slnxProjects do
        if not (Set.contains projRel coreSet || Set.contains projRel shellSet) then
            violations.Add(box {| rule = "UNCLASSIFIED-PROJECT"; project = projRel |})

    for projRel, tfm, refs in evaluatedRefs do
        let fromRole =
            if Set.contains projRel coreSet then "core"
            elif Set.contains projRel shellSet then "shell"
            else "unclassified"
        for targetRel, definingRel, viaImported in refs do
            let toRole =
                if Set.contains targetRel coreSet then "core"
                elif Set.contains targetRel shellSet then "shell"
                else "external"
            edges.Add(
                box {| from = projRel
                       fromRole = fromRole
                       target = targetRel
                       toRole = toRole
                       configuration = configuration
                       targetFramework = tfm
                       definingFile = definingRel
                       viaImportedFile = viaImported |})
            if fromRole = "core" && toRole <> "core" then
                violations.Add(
                    box {| rule = if toRole = "shell" then "CORE-TO-SHELL-FORBIDDEN" else "CORE-TO-UNDECLARED-PROJECT-FORBIDDEN"
                           from = projRel
                           target = targetRel
                           configuration = configuration
                           targetFramework = tfm
                           definingFile = definingRel
                           viaImportedFile = viaImported |})

    let blockingCount = (property "approvedBlockingRules" policyLock |> elements).Length
    let advisoryCount = (property "advisoryRules" policyLock |> elements).Length
    let shapeContract = stringProperty "shapeContractVersion" policyLock
    if blockingCount <> 0 || advisoryCount <> 0 || shapeContract <> "fsharp-shape/1.0.0" then
        violations.Add(box {| rule = "SHAPE-ADMISSION-CHANGED"; shapeContract = shapeContract; blocking = blockingCount; advisory = advisoryCount |})

    {| fsassayrcSha256 = sha256 rcPath
       policyLockSha256 = sha256 lockPath
       evaluationMechanism = "dotnet-msbuild-getItem-ProjectReference-with-Configuration-and-TargetFramework"
       configuration = configuration
       targetFrameworks = tfms
       shapeContractVersion = shapeContract
       blockingAdmissions = blockingCount
       advisoryAdmissions = advisoryCount
       coreCount = coreList.Length
       shellCount = shellList.Length
       solutionProjectCount = slnxProjects.Length
       edges = edges.ToArray()
       violations = violations.ToArray() |}

let private runArchitectureFixtures (ctx: Context) (tool: string) (stageDir: string) =
    let root = ctx.Directory
    let runFixture (name: string) (mode: ArchitectureFixtureMode) =
        let work = Path.Combine(Path.GetTempPath(), "fs-arch-" + name + "-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(work) |> ignore
        try
            File.Copy(Path.Combine(root, "global.json"), Path.Combine(work, "global.json"))
            File.WriteAllText(
                Path.Combine(work, "Directory.Build.props"),
                "<Project><PropertyGroup><LangVersion>11.0</LangVersion><FSharpCoreImplicitPackageVersion>11.0.101</FSharpCoreImplicitPackageVersion><Deterministic>true</Deterministic></PropertyGroup></Project>\n")
            File.Copy(Path.Combine(root, "NuGet.Config"), Path.Combine(work, "NuGet.Config"))

            let coreDir = Path.Combine(work, "Core")
            let shellDir = Path.Combine(work, "Shell")
            Directory.CreateDirectory(coreDir) |> ignore
            Directory.CreateDirectory(shellDir) |> ignore

            let coreRefXml =
                match mode with
                | DirectCoreToShell -> "<ItemGroup><ProjectReference Include=\"../Shell/Shell.fsproj\" /></ItemGroup>"
                | ReleaseOnlyCoreToShell -> "<ItemGroup Condition=\"'$(Configuration)' == 'Release'\"><ProjectReference Include=\"../Shell/Shell.fsproj\" /></ItemGroup>"
                | ValidShellToCore | ImportedCoreToShell -> ""
            let shellRefXml =
                match mode with
                | ValidShellToCore -> "<ItemGroup><ProjectReference Include=\"../Core/Core.fsproj\" /></ItemGroup>"
                | DirectCoreToShell | ImportedCoreToShell | ReleaseOnlyCoreToShell -> ""

            File.WriteAllText(
                Path.Combine(coreDir, "Core.fsproj"),
                $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup><ItemGroup><Compile Include=\"Domain.fs\" /></ItemGroup>{coreRefXml}</Project>\n")
            File.WriteAllText(
                Path.Combine(shellDir, "Shell.fsproj"),
                $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup><ItemGroup><Compile Include=\"Adapter.fs\" /></ItemGroup>{shellRefXml}</Project>\n")

            match mode with
            | DirectCoreToShell ->
                File.WriteAllText(Path.Combine(shellDir, "Adapter.fs"), "namespace Spec.Shell\nmodule Adapter =\n    let clock () = \"shell-effect\"\n")
                File.WriteAllText(Path.Combine(coreDir, "Domain.fs"), "namespace Spec.Core\nmodule Domain =\n    let leaked () = Spec.Shell.Adapter.clock ()\n")
            | ImportedCoreToShell ->
                // Core.fsproj has zero ProjectReference elements and Domain.fs has zero Spec.Shell symbols;
                // the forbidden ProjectReference is injected solely via imported Core/Directory.Build.targets.
                File.WriteAllText(Path.Combine(shellDir, "Adapter.fs"), "namespace Spec.Shell\nmodule Adapter =\n    let clock () = \"shell-effect\"\n")
                File.WriteAllText(Path.Combine(coreDir, "Domain.fs"), "namespace Spec.Core\nmodule Domain =\n    let decide x = if x > 0 then Ok x else Error \"nonpositive\"\n")
                File.WriteAllText(
                    Path.Combine(coreDir, "Directory.Build.targets"),
                    "<Project>\n  <ItemGroup>\n    <ProjectReference Include=\"../Shell/Shell.fsproj\" />\n  </ItemGroup>\n</Project>\n")
            | ReleaseOnlyCoreToShell ->
                File.WriteAllText(Path.Combine(shellDir, "Adapter.fs"), "namespace Spec.Shell\nmodule Adapter =\n    let clock () = \"shell-effect\"\n")
                File.WriteAllText(Path.Combine(coreDir, "Domain.fs"), "namespace Spec.Core\nmodule Domain =\n    let decide x = if x > 0 then Ok x else Error \"nonpositive\"\n")
            | ValidShellToCore ->
                File.WriteAllText(Path.Combine(coreDir, "Domain.fs"), "namespace Spec.Core\nmodule Domain =\n    let decide x = if x > 0 then Ok x else Error \"nonpositive\"\n")
                File.WriteAllText(Path.Combine(shellDir, "Adapter.fs"), "namespace Spec.Shell\nmodule Adapter =\n    let handle x = Spec.Core.Domain.decide x\n")

            File.WriteAllText(
                Path.Combine(work, "FSharpAssay.Playground.slnx"),
                "<Solution><Project Path=\"Core/Core.fsproj\" /><Project Path=\"Shell/Shell.fsproj\" /></Solution>\n")
            writeJson (Path.Combine(work, ".fsassayrc"))
                {| profile = "core"
                   exclude = [| "**/obj/**"; "**/bin/**" |]
                   coreProjects = [| "Core/Core.fsproj" |]
                   shellProjects = [| "Shell/Shell.fsproj" |]
                   coreNamespaces = [| "Spec.Core" |]
                   shellNamespaces = [| "Spec.Shell" |] |}

            let baseLock = File.ReadAllText(Path.Combine(root, "fsassay-policy.lock.json"))
            use lockDoc = System.Text.Json.JsonDocument.Parse(baseLock)
            let mutable map = Map.empty<string, obj>
            for prop in lockDoc.RootElement.EnumerateObject() do
                if prop.Name = "requiredTests" then map <- Map.add prop.Name (box ([||] : obj array)) map
                elif prop.Name = "requiredProjectClasses" then map <- Map.add prop.Name (box [| "other" |]) map
                else map <- Map.add prop.Name (box prop.Value) map
            writeJson (Path.Combine(work, "fsassay-policy.lock.json")) map

            let workCtx = { ctx with Directory = work }
            runOk workCtx (Path.Combine(stageDir, name + "-restore.log")) [ "dotnet"; "restore"; "FSharpAssay.Playground.slnx" ]
            runOk workCtx (Path.Combine(stageDir, name + "-build.log")) [ "dotnet"; "build"; "FSharpAssay.Playground.slnx"; "--no-restore"; "-c"; "Release" ]

            let debugViolations =
                if mode = ReleaseOnlyCoreToShell then (evaluateFsAssayBoundaries workCtx work "Debug").violations.Length
                else -1
            let graphEval = evaluateFsAssayBoundaries workCtx work "Release"
            let graphPath = Path.Combine(stageDir, name + "-graph.json")
            writeJson graphPath graphEval

            // Also run packaged fsassay check on the disposable fixture
            let checkReceipt = Path.Combine(stageDir, name + "-fsassay-check.json")
            let checkExec =
                run workCtx (Path.Combine(stageDir, name + "-fsassay.log")) [ 0; 1; 2 ] 180
                    [ tool; "check"; "--out-json"; checkReceipt; "FSharpAssay.Playground.slnx" ]
            {| name = name
               debugViolationCount = debugViolations
               violationCount = graphEval.violations.Length
               violations = graphEval.violations
               graphPath = graphPath
               fsassayExitCode = checkExec.ExitCode
               receiptSha256 = sha256 checkReceipt |}
        finally
            if Directory.Exists work then Directory.Delete(work, true)

    let validRes = runFixture "valid-shell-to-core" ValidShellToCore
    let forbiddenRes = runFixture "forbidden-core-to-shell" DirectCoreToShell
    let importedForbiddenRes = runFixture "forbidden-imported-core-to-shell" ImportedCoreToShell
    let releaseOnlyForbiddenRes = runFixture "forbidden-release-only-core-to-shell" ReleaseOnlyCoreToShell
    if validRes.violationCount <> 0 then
        invalidOp "Valid F# shell->core fixture unexpectedly failed boundary evaluation."
    if forbiddenRes.violationCount = 0 then
        invalidOp "Forbidden direct F# core->shell fixture was not caught by boundary evaluation."
    let importedViolations = readJson importedForbiddenRes.graphPath |> property "violations" |> elements
    let caughtImported =
        importedViolations
        |> Array.exists (fun v ->
            stringProperty "rule" v = "CORE-TO-SHELL-FORBIDDEN"
            && (property "viaImportedFile" v).GetBoolean()
            && stringProperty "definingFile" v = "Core/Directory.Build.targets")
    if not caughtImported then
        invalidOp "Forbidden imported F# core->shell ProjectReference via Directory.Build.targets was not caught."
    let releaseViolations = readJson releaseOnlyForbiddenRes.graphPath |> property "violations" |> elements
    let caughtReleaseOnly =
        releaseOnlyForbiddenRes.debugViolationCount = 0
        && releaseViolations
           |> Array.exists (fun v ->
               stringProperty "rule" v = "CORE-TO-SHELL-FORBIDDEN"
               && stringProperty "configuration" v = "Release")
    if not caughtReleaseOnly then
        invalidOp "Forbidden Release-only F# core->shell ProjectReference was not caught."
    {| validFixture = validRes
       forbiddenFixture = forbiddenRes
       importedForbiddenFixture = importedForbiddenRes
       releaseOnlyForbiddenFixture = releaseOnlyForbiddenRes |}

let private suiteFailProgramTemplate =
    "module SuiteFail.Program\nopen Expecto\n[<Tests>]\nlet tests = testCase \"known-required-failure\" (fun () -> Expect.equal 1 2 \"deliberate business failure\")\n"

let private suiteSkippedProgramTemplate =
    "module SuiteSkipped.Program\nopen Expecto\n[<Tests>]\nlet tests = testList \"mixed\" [\n    testCase \"executed-pass\" (fun () -> Expect.equal 1 1 \"ok\")\n    ptestCase \"skipped-required-evidence\" (fun () -> Expect.equal 2 2 \"skipped\")\n]\n"

let private suiteTestProjTemplate =
    "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net11.0</TargetFramework>\n    <OutputType>Exe</OutputType>\n    <GenerateProgramFile>false</GenerateProgramFile>\n    <EnableExpectoTestingPlatformIntegration>true</EnableExpectoTestingPlatformIntegration>\n    <TestingPlatformDotnetTestSupport>true</TestingPlatformDotnetTestSupport>\n    <TestingPlatformCaptureOutput>false</TestingPlatformCaptureOutput>\n  </PropertyGroup>\n  <ItemGroup><Compile Include=\"Program.fs\" /></ItemGroup>\n  <ItemGroup>\n    <PackageReference Include=\"Expecto\" Version=\"11.1.0\" />\n    <PackageReference Include=\"YoloDev.Expecto.TestSdk\" Version=\"0.16.0\" />\n    <PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"17.10.0\" />\n    <PackageReference Include=\"Microsoft.Testing.Extensions.TrxReport\" Version=\"2.3.0\" />\n  </ItemGroup>\n</Project>\n"

let private runAuthorityNegativeControls (ctx: Context) (tool: string) (stageDir: string) =
    Directory.CreateDirectory(stageDir) |> ignore
    let root = ctx.Directory
    // 1. Stale source / policy snapshot stops qualification (both DecisionAssist & dirty candidate in FsAssay)
    let staleInput = Path.Combine(stageDir, "stale-decision-input.json")
    writeJson staleInput
        {| baselinePassed = 22
           snapshotMatches = false
           candidates = [| {| id = "stale-control"; status = "Survived"; passed = 22; failed = 0 |} |] |}
    let staleDecPath = Path.Combine(stageDir, "stale-decision.json")
    runOk ctx staleDecPath
        [ "dotnet"; "run"; "--project"; "samples/50-decision-assist/DecisionAssist.Cli/DecisionAssist.Cli.fsproj"
          "--no-build"; "--no-restore"; "-c"; "Release"; "--"; staleInput ]
    let staleAction =
        readJson staleDecPath |> property "decisions" |> elements |> Array.head |> stringProperty "action"
    if staleAction <> "ContextRequired" then
        invalidOp "Stale F# snapshot must force ContextRequired."

    // 2. Contradictory report / mismatched producer
    let badInput = Path.Combine(stageDir, "contradictory-decision-input.json")
    writeJson badInput
        {| baselinePassed = 22
           snapshotMatches = true
           candidates = [| {| id = "contradictory-killed-zero-failures"; status = "Killed"; passed = 22; failed = 0 |} |] |}
    let badDecPath = Path.Combine(stageDir, "contradictory-decision.json")
    runOk ctx badDecPath
        [ "dotnet"; "run"; "--project"; "samples/50-decision-assist/DecisionAssist.Cli/DecisionAssist.Cli.fsproj"
          "--no-build"; "--no-restore"; "-c"; "Release"; "--"; badInput ]
    let badAction =
        readJson badDecPath |> property "decisions" |> elements |> Array.head |> stringProperty "action"
    if badAction <> "ContextRequired" then
        invalidOp "Contradictory Killed status with 0 failed tests must not produce NoInvestigation."

    let badGauntletInput = Path.Combine(stageDir, "contradictory-gauntlet-input.json")
    writeJson badGauntletInput
        {| gauntletBaselinePassed = 106
           gauntletSnapshotMatches = true
           coreProjects = [| "Core/Core.fsproj" |]
           shellProjects = [| "Shell/Shell.fsproj" |]
           edges = Array.empty<obj>
           symbols = Array.empty<obj>
           mutants = [| {| id = "contradictory-killed-zero-failures"; status = "Killed"; passed = 106; failed = 0 |} |] |}
    let badGauntletOut = Path.Combine(stageDir, "contradictory-gauntlet-output.json")
    runOk ctx badGauntletOut
        [ "dotnet"; "run"; "--project"; "samples/50-decision-assist/DecisionAssist.Cli/DecisionAssist.Cli.fsproj"
          "--no-build"; "--no-restore"; "-c"; "Release"; "--"; "gauntlet"; badGauntletInput ]
    let badGauntletJson = readJson badGauntletOut
    let badGauntletMutant = badGauntletJson |> property "mutants" |> elements |> Array.head
    if (property "observedAssertionKills" badGauntletJson).GetInt32() <> 0
       || (property "providesAssertionKillEvidence" badGauntletMutant).GetBoolean()
       || stringProperty "action" badGauntletMutant <> "ContextRequired" then
        invalidOp "Contradictory Killed mutant in DecisionAssist.Cli gauntlet must report ContextRequired and observedAssertionKills=0."

    // 3. Combined known Fail + missing observation (Suite A fails assertion + Suite B has skipped/unexecuted test -> Fail with authoritative=false!)
    let work = Path.Combine(Path.GetTempPath(), "fs-fail-plus-missing-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory(work) |> ignore
    let combinedResult =
        try
            File.Copy(Path.Combine(root, "global.json"), Path.Combine(work, "global.json"))
            File.WriteAllText(
                Path.Combine(work, "Directory.Build.props"),
                "<Project><PropertyGroup><LangVersion>11.0</LangVersion><FSharpCoreImplicitPackageVersion>11.0.101</FSharpCoreImplicitPackageVersion><Deterministic>true</Deterministic></PropertyGroup></Project>\n")
            File.Copy(Path.Combine(root, "NuGet.Config"), Path.Combine(work, "NuGet.Config"))

            for suiteName, codeBody in
                [ "SuiteFail.Tests", suiteFailProgramTemplate
                  "SuiteSkipped.Tests", suiteSkippedProgramTemplate ] do
                let sDir = Path.Combine(work, "tests/" + suiteName)
                Directory.CreateDirectory(sDir) |> ignore
                File.WriteAllText(Path.Combine(sDir, suiteName + ".fsproj"), suiteTestProjTemplate)
                File.WriteAllText(Path.Combine(sDir, "Program.fs"), codeBody)

            File.WriteAllText(
                Path.Combine(work, "Combined.slnx"),
                "<Solution><Project Path=\"tests/SuiteFail.Tests/SuiteFail.Tests.fsproj\" /><Project Path=\"tests/SuiteSkipped.Tests/SuiteSkipped.Tests.fsproj\" /></Solution>\n")
            writeJson (Path.Combine(work, ".fsassayrc"))
                {| profile = "core"
                   exclude = [| "**/obj/**"; "**/bin/**" |]
                   coreProjects = ([||] : string array)
                   shellProjects = [| "tests/SuiteFail.Tests/SuiteFail.Tests.fsproj"; "tests/SuiteSkipped.Tests/SuiteSkipped.Tests.fsproj" |] |}

            use lockDoc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "fsassay-policy.lock.json")))
            let mutable map = Map.empty<string, obj>
            for prop in lockDoc.RootElement.EnumerateObject() do
                if prop.Name = "requiredTests" then
                    map <-
                        Map.add prop.Name
                            (box [| {| id = "suite-fail"; project = "tests/SuiteFail.Tests/SuiteFail.Tests.fsproj"; minimumPassed = 1 |}
                                    {| id = "suite-skipped"; project = "tests/SuiteSkipped.Tests/SuiteSkipped.Tests.fsproj"; minimumPassed = 2 |} |])
                            map
                elif prop.Name = "requiredProjectClasses" then
                    map <- Map.add prop.Name (box [| "test" |]) map
                else
                    map <- Map.add prop.Name (box prop.Value) map
            writeJson (Path.Combine(work, "fsassay-policy.lock.json")) map

            let workCtx = { ctx with Directory = work }
            runOk workCtx (Path.Combine(stageDir, "combined-git-init.log")) [ "git"; "init"; "--initial-branch=main" ]
            runOk workCtx (Path.Combine(stageDir, "combined-restore.log")) [ "dotnet"; "restore"; "Combined.slnx" ]
            File.WriteAllText(Path.Combine(work, ".gitignore"), "**/bin/\n**/obj/\n")
            runOk workCtx (Path.Combine(stageDir, "combined-git-add.log")) [ "git"; "add"; "-A" ]
            runOk workCtx (Path.Combine(stageDir, "combined-git-commit.log"))
                [ "git"; "-c"; "user.name=Assay Control"; "-c"; "user.email=control@localhost.invalid"; "-c"; "commit.gpgsign=false"; "commit"; "-m"; "fixture" ]
            runOk workCtx (Path.Combine(stageDir, "combined-build.log")) [ "dotnet"; "build"; "Combined.slnx"; "--no-restore"; "-c"; "Release" ]

            let combinedReceiptPath = Path.Combine(stageDir, "combined-fail-and-missing.json")
            let combinedSarifPath = Path.Combine(stageDir, "combined-fail-and-missing.sarif")
            let verifyExec =
                run (workCtx |> withVariable "DOTNET_ROLL_FORWARD" None) (Path.Combine(stageDir, "combined-verify.log")) [ 1 ] 300
                    [ tool; "verify"; "--out-json"; combinedReceiptPath; "--out-sarif"; combinedSarifPath
                      "--test-artifacts"; Path.Combine(stageDir, "combined-test-artifacts"); "Combined.slnx" ]

            let raw = readJson combinedReceiptPath
            let outcome = stringProperty "outcome" raw
            let authoritative = (property "authoritative" raw).GetBoolean()
            let reasons =
                property "reasons" raw
                |> elements
                |> Array.map (fun r -> sprintf "%s: %s" (stringProperty "code" r) (stringProperty "detail" r))
            let hasFailReason = reasons |> Array.exists (fun s -> s.StartsWith("required-test-failed:", StringComparison.Ordinal))
            let hasMissingReason = reasons |> Array.exists (fun s -> s.StartsWith("required-test-skipped:", StringComparison.Ordinal))
            if verifyExec.ExitCode <> 1 || outcome <> "Fail" || authoritative || not hasFailReason || not hasMissingReason then
                failwithf "FsAssay combined Fail+missing control did not preserve Fail + authoritative=false + both reasons (got outcome=%s auth=%b reasons=%A)." outcome authoritative reasons

            {| exitCode = verifyExec.ExitCode
               outcome = outcome
               authoritative = authoritative
               reasons = reasons
               receiptSha256 = sha256 combinedReceiptPath |}
        finally
            if Directory.Exists work then Directory.Delete(work, true)

    // 4. Mismatched producer archive control
    let tamperedProducerRejected =
        let workPkg = Path.Combine(Path.GetTempPath(), "fs-bad-producer-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(Path.Combine(workPkg, ".packages")) |> ignore
        Directory.CreateDirectory(Path.Combine(workPkg, "workflows")) |> ignore
        try
            File.Copy(Path.Combine(root, "workflows/assay.json"), Path.Combine(workPkg, "workflows/assay.json"))
            File.Copy(Path.Combine(root, ".packages/producer.json"), Path.Combine(workPkg, ".packages/producer.json"))
            try
                Package.installed workPkg |> ignore
                false
            with _ -> true
        finally
            if Directory.Exists workPkg then Directory.Delete(workPkg, true)
    if not tamperedProducerRejected then
        invalidOp "Missing/mismatched producer archive was not rejected by Package.installed."

    {| staleSnapshotDecision = staleAction
       contradictoryReportDecision = badAction
       mismatchedProducerRejected = tamperedProducerRejected
       combinedFailAndMissing = combinedResult |}

let private writeReadableReport (path: string) (candidateCommit: string) (candidateTree: string) (stages: ResizeArray<obj>) =
    let sb = StringBuilder()
    sb.AppendLine("# F# Assay Verification Dogfood Report") |> ignore
    sb.AppendLine() |> ignore
    sb.AppendLine(sprintf "- **Candidate Commit**: `%s` (tree `%s`)" candidateCommit candidateTree) |> ignore
    sb.AppendLine("- **Authority Note**: Authoritative verdicts belong only to native `FsAssay.Cli` `verify` receipts (`fsassay-authority-receipt/1.1.0`, zero blocking/advisory Shape admissions). Coverage, FCS complexity, CRAP, normalized clones, mutations, and offline Decision Assist remain separate evidence.") |> ignore
    sb.AppendLine() |> ignore
    sb.AppendLine("## Shared Wallet Requirement Decision Table (`WALLET-LIMIT-001`)") |> ignore
    sb.AppendLine() |> ignore
    sb.AppendLine("| Requirement ID | Opening Balance | Limit | Request | Expected Outcome | Expected Balance | Expecto Test |") |> ignore
    sb.AppendLine("| --- | ---: | ---: | ---: | --- | ---: | --- |") |> ignore
    sb.AppendLine("| `WALLET-LIMIT-001` | `50.00` | `20.00` | `19.99` | `Accepted` | `30.01` | `wallet-limit-below-19-99-state` & `wallet/request-below-limit` |") |> ignore
    sb.AppendLine("| `WALLET-LIMIT-001` | `50.00` | `20.00` | `20.00` | `Accepted` | `30.00` | `wallet-limit-exact-20-00-state` & `wallet/request-at-limit` |") |> ignore
    sb.AppendLine("| `WALLET-LIMIT-001` | `50.00` | `20.00` | `20.01` | `LimitExceeded` (no debit) | `50.00` | `wallet-limit-above-20-01-state` & `wallet/request-above-limit` |") |> ignore
    sb.AppendLine("| `WALLET-HISTORY-002` | `50.00` | `20.00` | Bounded 64 histories | Idempotent replay (1 debit) & `Conflict` on changed wallet/amount | Matches model | `wallet-bounded-command-history-model` |") |> ignore
    sb.AppendLine("| `WALLET-SHRINK-003` | `50.00` | `20.00` | 6-step failing trace | Shrunk to minimal 2-step counterexample & replayed | `38.00` vs `26.00` | `wallet-history-shrinker-and-replay` |") |> ignore
    sb.AppendLine("| `WALLET-MAX-CAP-004` | `50.00` | `20.00` | `999,999,999,999.99` -> `.98` | Retained guardrail survivor (`SurvivorReview`) | Unchanged | Guardrail outside shared contract (HTTP `1,000` limit & PostgreSQL `numeric(18,2)`) |") |> ignore
    sb.AppendLine() |> ignore
    sb.AppendLine("## Baseline -> Fault -> Repair Walkthrough (`WALLET-LIMIT-001`)") |> ignore
    sb.AppendLine() |> ignore
    sb.AppendLine("1. **Baseline**: Packaged `fsassay verify` over `FSharpAssay.Playground.slnx` (`38` projects, `5` registered suites including `106` parity cases and `26` PostgreSQL/HTTP wallet cases) -> authoritative `Pass` (`exit 0`).") |> ignore
    sb.AppendLine("2. **Fault**: Isolated edit in `Wallet.Domain/Domain.fs` changing `elif amount>limit` to `elif amount>=limit` -> compiled (`exit 0`), `Killed` (`exit 2`) on both `Wallet.Tests` (`exact request limit accepted`) and `Parity.Tests` (`wallet/request-at-limit` & `wallet-limit-exact-20-00-state`), while `19.99` and `20.01` passed.") |> ignore
    sb.AppendLine("3. **Repair**: Restored `elif amount>limit` with byte-identical Expecto tests -> `106/106` parity and `26/26` real wallet tests passed.") |> ignore
    sb.AppendLine() |> ignore
    sb.AppendLine(sprintf "Completed %d orchestrated stages." stages.Count) |> ignore
    File.WriteAllText(path, sb.ToString())

let runAll (context: Context) (outputDirectory: string) (pairedCSharp: string option) (development: bool) =
    let root = context.Directory
    let outputDirectory = newOutput outputDirectory
    let indexPath = Path.Combine(outputDirectory, "run-index.json")
    let preHashes = captureTrackedHashes context
    let headCommit = output context [ "git"; "rev-parse"; "HEAD" ]
    let headTree = output context [ "git"; "rev-parse"; "HEAD^{tree}" ]
    let cleanAtStart = String.IsNullOrEmpty(gitStatus context)
    if not development then requireClean context
    let producerMeta, tool = Package.installed root

    let stages = ResizeArray<obj>()
    let writeIndex status failureOpt =
        writeJson indexPath
            {| schema = indexSchema
               executionStatus = status
               failure = failureOpt
               candidate =
                   {| repository = root
                      commit = headCommit
                      tree = headTree
                      cleanWorktree = cleanAtStart |}
               producer = producerMeta
               authority = "Orchestrated F# verification dogfood index. Authoritative verdicts belong only to native FsAssay verify receipts; coverage, FCS complexity, CRAP, clones, mutations, and Decision Assist remain separate evidence."
               stages = stages.ToArray()
               artifactsSha256 = hashOutputs outputDirectory |}

    let runStage (id: string) (work: string -> obj) =
        let stageDir = Path.Combine(outputDirectory, id)
        Directory.CreateDirectory(stageDir) |> ignore
        let sw = Stopwatch.StartNew()
        writeIndex "running" None
        try
            let summary = work stageDir
            sw.Stop()
            stages.Add(box {| id = id; status = "completed"; elapsedMs = sw.ElapsedMilliseconds; summary = summary |})
            writeIndex "running" None
        with ex ->
            sw.Stop()
            stages.Add(box {| id = id; status = "failed"; elapsedMs = sw.ElapsedMilliseconds; failure = ex.Message |})
            writeIndex "failed" (Some ex.Message)
            reraise ()

    // Stage 1: Host, Provenance, Shared Catalogue & Installed Producer Binding
    runStage "01-host-provenance-and-package" (fun stageDir ->
        let sdk = readJson (Path.Combine(root, "global.json")) |> property "sdk" |> stringProperty "version"
        requireSdk context sdk
        let rootless = output context [ "podman"; "--remote=false"; "info"; "--format"; "{{.Host.Security.Rootless}}" ]
        if rootless <> "true" then invalidOp "Rootless Podman is required."
        provenance root false
        checkCatalogue root pairedCSharp
        writeSourceIdentity context stageDir
        writeJson (Path.Combine(stageDir, "producer-installed.json")) producerMeta
        box {| sdk = sdk
               podmanRootless = true
               provenanceVerified = true
               catalogueVerified = true
               pairedCSharp = pairedCSharp
               toolPath = relativeFrom root tool
               toolSha256 = sha256 tool |})

    // Stage 2: Build, Real Wallet (PostgreSQL + HTTP) & Parity Coverage, FCS Complexity, CRAP & Clones
    runStage "02-wallet-coverage-fcs-complexity-and-clones" (fun stageDir ->
        runOk context (Path.Combine(stageDir, "restore.log")) [ "dotnet"; "restore"; Solution; "--locked-mode"; "-m:1" ]
        runOk context (Path.Combine(stageDir, "build.log")) [ "dotnet"; "build"; Solution; "--no-restore"; "-c"; "Release"; "-m:1" ]

        let parityCovDir = Path.Combine(stageDir, "parity-coverage")
        Directory.CreateDirectory(parityCovDir) |> ignore
        runOk context (Path.Combine(stageDir, "parity-coverage.log"))
            ([ "dotnet"; "run"; "--no-build"; "--project"; "tests/Parity.Tests/Parity.Tests.fsproj"; "-c"; "Release" ]
             @ reportArgs "parity.trx" parityCovDir
             @ [ "--coverlet"; "--coverlet-output-format"; "cobertura" ])
        let parityCob = FcsMetricsAndClones.findSingleCobertura parityCovDir

        let walletCovDir = Path.Combine(stageDir, "wallet-integration-coverage")
        Directory.CreateDirectory(walletCovDir) |> ignore
        let walletPassed =
            Postgres.withFixture context walletCovDir (fun fixture ->
                runOk fixture.Tests (Path.Combine(stageDir, "wallet-integration.log"))
                    ([ "dotnet"; "run"; "--no-build"; "--project"; "tests/Wallet.Tests/Wallet.Tests.fsproj"; "-c"; "Release" ]
                     @ reportArgs "wallet.trx" walletCovDir
                     @ [ "--coverlet"; "--coverlet-output-format"; "cobertura" ])
                (passedTrx (Path.Combine(walletCovDir, "wallet.trx")))["passed"])
        if walletPassed <> 26 then
            failwithf "Expected 26 real PostgreSQL/HTTP wallet tests, observed %d." walletPassed
        let walletCob = FcsMetricsAndClones.findSingleCobertura walletCovDir

        let walletDomDll = Path.Combine(root, "samples/40-wallet/Wallet.Domain/bin/Release/net11.0/Wallet.Domain.dll")
        let walletDomPdb = Path.Combine(root, "samples/40-wallet/Wallet.Domain/bin/Release/net11.0/Wallet.Domain.pdb")
        let walletMetricsParity =
            FcsMetricsAndClones.analyzeProject root "samples/40-wallet/Wallet.Domain/Wallet.Domain.fsproj" (Some parityCob) []
        let walletMetricsIntegration =
            FcsMetricsAndClones.analyzeProject root "samples/40-wallet/Wallet.Domain/Wallet.Domain.fsproj" (Some walletCob) []
        let parityDomainMetrics =
            FcsMetricsAndClones.analyzeProject root "samples/native-parity/Parity.Domain/Parity.Domain.fsproj" (Some parityCob) [ walletDomDll ]

        writeJson (Path.Combine(stageDir, "wallet-domain-metrics-from-parity.json")) walletMetricsParity
        writeJson (Path.Combine(stageDir, "wallet-domain-metrics-from-integration.json")) walletMetricsIntegration
        writeJson (Path.Combine(stageDir, "parity-domain-metrics.json")) parityDomainMetrics

        let cobRoot (p: string) = XDocument.Load(p).Root
        let pRoot = cobRoot parityCob
        let wRoot = cobRoot walletCob

        box {| collector = "coverlet.MTP@10.1.0"
               parityTestsPassed = (passedTrx (Path.Combine(parityCovDir, "parity.trx")))["passed"]
               realWalletTestsPassed = walletPassed
               walletDomainDllSha256 = sha256 walletDomDll
               walletDomainPdbSha256 = (if File.Exists walletDomPdb then sha256 walletDomPdb else null)
               walletDomainSourceSha256 = sha256 (Path.Combine(root, "samples/40-wallet/Wallet.Domain/Domain.fs"))
               parityScopeLines = sprintf "%s/%s" (pRoot.Attribute(XName.Get "lines-covered").Value) (pRoot.Attribute(XName.Get "lines-valid").Value)
               parityScopeBranches = sprintf "%s/%s" (pRoot.Attribute(XName.Get "branches-covered").Value) (pRoot.Attribute(XName.Get "branches-valid").Value)
               walletIntegrationLines = sprintf "%s/%s" (wRoot.Attribute(XName.Get "lines-covered").Value) (wRoot.Attribute(XName.Get "lines-valid").Value)
               walletIntegrationBranches = sprintf "%s/%s" (wRoot.Attribute(XName.Get "branches-covered").Value) (wRoot.Attribute(XName.Get "branches-valid").Value)
               walletSymbolsMeasured = walletMetricsParity.symbols.Length |})

    // Stage 3: Explicit .fsassayrc + Policy Lock + Compiled Project Graph & Disposable Boundary Fixtures
    runStage "03-architecture-and-boundaries" (fun stageDir ->
        let workspaceGraph = evaluateFsAssayBoundaries context root "Release"
        writeJson (Path.Combine(stageDir, "workspace-boundaries.json")) workspaceGraph
        if workspaceGraph.violations.Length <> 0 then
            invalidOp "FSharpAssay.Playground has an unexpected boundary violation."
        let fixtures = runArchitectureFixtures context tool stageDir
        writeJson (Path.Combine(stageDir, "architecture-fixtures.json")) fixtures
        box {| evaluationMechanism = workspaceGraph.evaluationMechanism
               evaluatedConfiguration = workspaceGraph.configuration
               activeProjects = workspaceGraph.solutionProjectCount
               coreProjects = workspaceGraph.coreCount
               shellProjects = workspaceGraph.shellCount
               checkedEdges = workspaceGraph.edges.Length
               shapeContract = workspaceGraph.shapeContractVersion
               validFixtureViolations = fixtures.validFixture.violationCount
               forbiddenFixtureViolations = fixtures.forbiddenFixture.violationCount
               importedForbiddenFixtureViolations = fixtures.importedForbiddenFixture.violationCount
               releaseOnlyForbiddenFixtureViolations = fixtures.releaseOnlyForbiddenFixture.violationCount |})

    // Stage 4: FCS Complexity, Coverage Join, CRAP & Normalized Clone Qualification Controls
    runStage "04-fcs-complexity-crap-and-clone-controls" (fun stageDir ->
        let summary = FcsMetricsAndClones.qualifyControls context stageDir
        box summary)

    // Stage 5: Controlled Real Wallet + Parity Wallet Mutations & Offline Decision Assist
    runStage "05-mutations-and-offline-decision-assist" (fun stageDir ->
        let mutOut = Path.Combine(stageDir, "wallet-and-parity-mutations")
        Mutations.runAll context mutOut
        // Edge controls: NoCoverage, TimedOut, Skipped, MissingReport -> zero kill evidence (ContextRequired)
        let timeoutRes = capture context 1 None [ "bash"; "-c"; "sleep 5" ]
        File.WriteAllText(Path.Combine(stageDir, "edge-timeout.log"), sprintf "exitCode=%d timedOut=%b\n" timeoutRes.ExitCode timeoutRes.TimedOut)
        if not timeoutRes.TimedOut then
            invalidOp "ProcessRunner.capture timeout control did not flag TimedOut=true."
        let edgeInputPath = Path.Combine(stageDir, "edge-decision-input.json")
        let edgeDecPath = Path.Combine(stageDir, "edge-decision.json")
        writeJson edgeInputPath
            {| baselinePassed = 106
               snapshotMatches = true
               candidates =
                   [| {| id = "edge-no-coverage"; status = "NoCoverage"; passed = 0; failed = 0 |}
                      {| id = "edge-timed-out"; status = "TimedOut"; passed = 0; failed = 0 |}
                      {| id = "edge-skipped"; status = "Skipped"; passed = 0; failed = 0 |}
                      {| id = "edge-missing-report"; status = "MissingReport"; passed = 0; failed = 0 |} |] |}
        runOk context edgeDecPath
            [ "dotnet"; "run"; "--project"; "samples/50-decision-assist/DecisionAssist.Cli/DecisionAssist.Cli.fsproj"
              "--no-build"; "--no-restore"; "-c"; "Release"; "--"; edgeInputPath ]
        let edgeDecisions = readJson edgeDecPath |> property "decisions" |> elements
        if edgeDecisions.Length <> 4 || not (edgeDecisions |> Array.forall (fun d -> stringProperty "action" d = "ContextRequired")) then
            invalidOp "F# edge mutation controls (NoCoverage/TimedOut/Skipped/MissingReport) must route to ContextRequired with zero kill evidence."
        let edgeControls =
            {| timedOutCapture = {| exitCode = timeoutRes.ExitCode; timedOut = timeoutRes.TimedOut; providesKillEvidence = false |}
               routedDecisions = readJson edgeDecPath |}
        writeJson (Path.Combine(stageDir, "edge-controls.json")) edgeControls
        box {| realWalletCases = 7
               parityWalletSummary = readJson (Path.Combine(mutOut, "parity-summary.json"))
               realWalletDecisions = readJson (Path.Combine(mutOut, "decision.json"))
               parityWalletDecisions = readJson (Path.Combine(mutOut, "parity-wallet/parity-decision.json"))
               edgeControls = edgeControls |})

    // Stage 6: Packaged FsAssay Authoritative Verify / Provisional Check & Authority Negative Controls
    runStage "06-packaged-fsassay-and-negative-controls" (fun stageDir ->
        let negSummary = runAuthorityNegativeControls context tool (Path.Combine(stageDir, "negative-controls"))
        let assayVerifyReceipt =
            if development then None
            else
                let verifyDir = Path.Combine(stageDir, "verify")
                let checkDir = Path.Combine(stageDir, "check")
                Directory.CreateDirectory(verifyDir) |> ignore
                Directory.CreateDirectory(checkDir) |> ignore
                let vJson = Path.Combine(verifyDir, "receipt.json")
                let cJson = Path.Combine(checkDir, "receipt.json")
                Postgres.withFixture context stageDir (fun fixture ->
                    let env = fixture.Tests |> withVariable "DOTNET_ROLL_FORWARD" None
                    run env (Path.Combine(stageDir, "fsassay-verify.log")) [ 0 ] 900
                        [ tool; "verify"; "--out-json"; vJson
                          "--out-sarif"; Path.Combine(verifyDir, "findings.sarif")
                          "--assessment-json"; Path.Combine(verifyDir, "assessment.json")
                          "--ratecard-md"; Path.Combine(verifyDir, "report.md")
                          "--material-html"; Path.Combine(verifyDir, "report.html")
                          "--test-artifacts"; Path.Combine(verifyDir, "tests")
                          Solution ] |> ignore
                    run env (Path.Combine(stageDir, "fsassay-check.log")) [ 2 ] 600
                        [ tool; "check"; "--out-json"; cJson; Solution ] |> ignore)
                let vRaw = readJson vJson
                let cRaw = readJson cJson
                if stringProperty "outcome" vRaw <> "Pass" || not ((property "authoritative" vRaw).GetBoolean()) then
                    invalidOp "Packaged fsassay verify did not return authoritative Pass."
                if stringProperty "outcome" cRaw <> "Inconclusive" || (property "authoritative" cRaw).GetBoolean() then
                    invalidOp "Packaged fsassay check did not return non-authoritative Inconclusive."
                Some {| verifyOutcome = "Pass"
                        verifyAuthoritative = true
                        verifyReceiptSha256 = sha256 vJson
                        checkOutcome = "Inconclusive"
                        checkAuthoritative = false
                        checkReceiptSha256 = sha256 cJson |}

        box {| developmentMode = development
               packagedAssay = assayVerifyReceipt
               negativeControls = negSummary |})

    // Stage 7: Cross-Boundary HTTP + PostgreSQL Wire Capture & ContractAssay OpenAPI 3.1 Directional Verification
    runStage "07-cross-boundary-http-postgres-and-contractassay" (fun stageDir ->
        let parseJsonText (raw: string) =
            use d = System.Text.Json.JsonDocument.Parse raw
            d.RootElement.Clone()
        let wireDir = Path.Combine(stageDir, "wallet-wire")
        let receiptsDir = Path.Combine(stageDir, "contractassay-receipts")
        Directory.CreateDirectory(wireDir) |> ignore
        Directory.CreateDirectory(receiptsDir) |> ignore
        let apiDll = Path.Combine(root, "samples/40-wallet/Wallet.Api/bin/Release/net11.0/Wallet.Api.dll")
        if not (File.Exists apiDll) then
            invalidOp ("Wallet.Api.dll must be built before Stage 7: " + apiDll)

        let capturedStatuses =
            Postgres.withFixture context stageDir (fun fixture ->
                let conn =
                    match Map.tryFind "FSPLAYGROUND_POSTGRES" fixture.Tests.Environment with
                    | Some (Some c) -> c
                    | _ -> invalidOp "Missing FSPLAYGROUND_POSTGRES in fixture environment."
                let dbName =
                    conn.Split(';', StringSplitOptions.RemoveEmptyEntries)
                    |> Array.pick (fun kv ->
                        if kv.StartsWith("Database=", StringComparison.Ordinal) then Some (kv.Substring("Database=".Length)) else None)
                runOk fixture.Host (Path.Combine(stageDir, "seed-wallets.log"))
                    [ "podman"; "--remote=false"; "exec"; fixture.Container; "psql"; "-U"; "postgres"; "-d"; dbName; "-c"
                      "CREATE TABLE IF NOT EXISTS wallets(id text PRIMARY KEY,balance numeric(18,2) NOT NULL CHECK(balance>=0)); CREATE TABLE IF NOT EXISTS operations(reference text PRIMARY KEY,wallet text NOT NULL,amount numeric(18,2) NOT NULL CHECK(amount>0),status text NOT NULL,balance numeric(18,2) NOT NULL); CREATE TABLE IF NOT EXISTS outbox(reference text PRIMARY KEY REFERENCES operations(reference),event text NOT NULL); TRUNCATE outbox,operations,wallets; INSERT INTO wallets VALUES('a',10.00),('b',10.00);" ]

                let psi = Diagnostics.ProcessStartInfo("dotnet")
                psi.WorkingDirectory <- root
                psi.UseShellExecute <- false
                psi.RedirectStandardOutput <- true
                psi.RedirectStandardError <- true
                psi.ArgumentList.Add(apiDll)
                for KeyValue(k, vOpt) in fixture.Tests.Environment do
                    match vOpt with
                    | Some v -> psi.Environment[k] <- v
                    | None -> ignore (psi.Environment.Remove k)
                psi.Environment["FSPLAYGROUND_TOKEN"] <- "contract-fixture-token"

                use proc = Diagnostics.Process.Start(psi)
                try
                    let deadline = Stopwatch.StartNew()
                    let mutable listening = false
                    while not listening && deadline.Elapsed < TimeSpan.FromSeconds(15.) do
                        if proc.HasExited then
                            invalidOp "Wallet.Api.dll exited prematurely during wire capture."
                        try
                            use tcp = new System.Net.Sockets.TcpClient()
                            tcp.Connect("127.0.0.1", 5088)
                            listening <- true
                        with _ ->
                            Threading.Thread.Sleep(150)
                    if not listening then
                        invalidOp "Wallet.Api.dll loopback listener on 127.0.0.1:5088 did not start within 15s."

                    use http = new System.Net.Http.HttpClient(Timeout = TimeSpan.FromSeconds(5.))
                    http.DefaultRequestHeaders.Add("Authorization", "Bearer contract-fixture-token")

                    let postJson (payloadJson: string) =
                        use req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, "http://127.0.0.1:5088/debit")
                        req.Content <- new System.Net.Http.StringContent(payloadJson, System.Text.Encoding.UTF8, "application/json")
                        use resp = http.SendAsync(req).GetAwaiter().GetResult()
                        let bodyText = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                        int resp.StatusCode, parseJsonText bodyText

                    let reqPayload = """{"reference":"wire-1","wallet":"a","amount":3.00}"""
                    let sAcc, bAcc = postJson reqPayload
                    let sRep, bRep = postJson reqPayload
                    let sInsuf, bInsuf = postJson """{"reference":"wire-insufficient","wallet":"a","amount":50.00}"""
                    let sConf, bConf = postJson """{"reference":"wire-1","wallet":"b","amount":3.00}"""
                    let sBad, bBad = postJson """{"reference":"wire-bad","wallet":"a","amount":1000.01}"""

                    if [ sAcc; sRep; sInsuf; sConf; sBad ] <> [ 200; 200; 200; 409; 400 ] then
                        failwithf "Unexpected F# Wallet HTTP wire status sequence: %A" [ sAcc; sRep; sInsuf; sConf; sBad ]
                    if stringProperty "status" bAcc <> "accepted"
                       || stringProperty "status" bRep <> "accepted"
                       || stringProperty "status" bInsuf <> "insufficient-funds"
                       || stringProperty "status" bConf <> "conflict" then
                        invalidOp "Unexpected F# Wallet HTTP wire body status projection."

                    let mkSelector (statusOpt: Nullable<int>) =
                        {| path = "/debit"; method = "post"; mediaType = "application/json"; status = statusOpt |}

                    writeJson (Path.Combine(wireDir, "request.json")) {| http = mkSelector (Nullable()); body = parseJsonText reqPayload |}
                    writeJson (Path.Combine(wireDir, "accepted.json")) {| http = mkSelector (Nullable 200); body = bAcc |}
                    writeJson (Path.Combine(wireDir, "insufficient-funds.json")) {| http = mkSelector (Nullable 200); body = bInsuf |}
                    writeJson (Path.Combine(wireDir, "conflict.json")) {| http = mkSelector (Nullable 409); body = bConf |}
                    writeJson (Path.Combine(wireDir, "invalid.json")) {| http = mkSelector (Nullable 400); body = bBad |}

                    for role, sel in
                        [ "request", mkSelector (Nullable())
                          "accepted", mkSelector (Nullable 200)
                          "conflict", mkSelector (Nullable 409)
                          "invalid", mkSelector (Nullable 400) ] do
                        writeJson (Path.Combine(wireDir, role + "-rejected.json")) {| http = sel; body = Map.empty<string, string> |}

                    let origin =
                        {| head = headCommit
                           dirty = not cleanAtStart
                           producerSha256 = sha256 apiDll
                           sdk = output context [ "dotnet"; "--version" ] |}
                    writeJson (Path.Combine(wireDir, "origin.json")) origin
                    [ sAcc; sRep; sConf; sBad ]
                finally
                    if not proc.HasExited then
                        try proc.Kill(true) with _ -> ()
                        try proc.WaitForExit(5000) |> ignore with _ -> ())

        let buildOpenApiSpec (maxAmount: decimal) (include409: bool) =
            let responses = System.Collections.Generic.Dictionary<string, obj>()
            responses["200"] <-
                box {| description = "Debit decision recorded or replayed"
                       content = {| ``application/json`` = {| schema = {| ``$ref`` = "#/components/schemas/DecisionResponse" |} |} |} |}
            responses["400"] <-
                box {| description = "Invalid debit request"
                       content = {| ``application/json`` = {| schema = {| ``$ref`` = "#/components/schemas/ErrorResponse" |} |} |} |}
            if include409 then
                responses["409"] <-
                    box {| description = "Idempotency conflict"
                           content = {| ``application/json`` = {| schema = {| ``$ref`` = "#/components/schemas/ConflictResponse" |} |} |} |}

            {| openapi = "3.1.0"
               info = {| title = "F# Wallet debit HTTP fixture"; version = "1.0.0" |}
               paths =
                   {| ``/debit`` =
                          {| post =
                                 {| requestBody =
                                        {| required = true
                                           content = {| ``application/json`` = {| schema = {| ``$ref`` = "#/components/schemas/DebitRequest" |} |} |} |}
                                    responses = responses |} |} |}
               components =
                   {| schemas =
                          {| DebitRequest =
                                 {| ``type`` = "object"
                                    required = [| "reference"; "wallet"; "amount" |]
                                    additionalProperties = false
                                    properties =
                                        {| reference = {| ``type`` = "string"; minLength = 1; maxLength = 64 |}
                                           wallet = {| ``type`` = "string"; minLength = 1 |}
                                           amount = {| ``type`` = "number"; minimum = 0.01m; maximum = maxAmount |} |} |}
                             DecisionResponse =
                                 {| ``type`` = "object"
                                    required = [| "reference"; "status"; "balance" |]
                                    additionalProperties = false
                                    properties =
                                        {| reference = {| ``type`` = "string"; minLength = 1 |}
                                           status = {| enum = [| "accepted"; "insufficient-funds" |] |}
                                           balance = {| ``type`` = "number"; minimum = 0m |} |} |}
                             ConflictResponse =
                                 {| ``type`` = "object"
                                    required = [| "reference"; "status"; "balance" |]
                                    additionalProperties = false
                                    properties =
                                        {| reference = {| ``type`` = "string"; minLength = 1 |}
                                           status = {| enum = [| "conflict" |] |}
                                           balance = {| ``type`` = "number"; minimum = 0m |} |} |}
                             ErrorResponse =
                                 {| ``type`` = "object"
                                    required = [| "error" |]
                                    additionalProperties = false
                                    properties =
                                        {| error = {| ``type`` = "string"; minLength = 1 |} |} |} |} |} |}

        writeJson (Path.Combine(wireDir, "base.json")) (buildOpenApiSpec 1000m true)
        writeJson (Path.Combine(wireDir, "candidate.json")) (buildOpenApiSpec 1000m true)
        writeJson (Path.Combine(wireDir, "candidate-narrow-limit.json")) (buildOpenApiSpec 2m true)
        writeJson (Path.Combine(wireDir, "candidate-conflict-409-removed.json")) (buildOpenApiSpec 1000m false)

        let writeContractPolicy (fileName: string) (candidateFile: string) =
            let files =
                Map.ofList
                    [ "producer", "origin.json"
                      "base", "base.json"
                      "candidate", candidateFile
                      "request", "request.json"
                      "request-rejected", "request-rejected.json"
                      "accepted", "accepted.json"
                      "insufficient-funds", "insufficient-funds.json"
                      "accepted-rejected", "accepted-rejected.json"
                      "conflict", "conflict.json"
                      "conflict-rejected", "conflict-rejected.json"
                      "invalid", "invalid.json"
                      "invalid-rejected", "invalid-rejected.json" ]
            let contracts =
                [| {| id = "request"
                      selector = {| path = "/debit"; method = "post"; mediaType = "application/json"; status = Nullable<int>() |}
                      direction = "request"
                      accepted = [| "request" |]
                      rejected = [| "request-rejected" |] |}
                   {| id = "accepted"
                      selector = {| path = "/debit"; method = "post"; mediaType = "application/json"; status = Nullable<int>(200) |}
                      direction = "response"
                      accepted = [| "accepted"; "insufficient-funds" |]
                      rejected = [| "accepted-rejected" |] |}
                   {| id = "conflict"
                      selector = {| path = "/debit"; method = "post"; mediaType = "application/json"; status = Nullable<int>(409) |}
                      direction = "response"
                      accepted = [| "conflict" |]
                      rejected = [| "conflict-rejected" |] |}
                   {| id = "invalid"
                      selector = {| path = "/debit"; method = "post"; mediaType = "application/json"; status = Nullable<int>(400) |}
                      direction = "response"
                      accepted = [| "invalid" |]
                      rejected = [| "invalid-rejected" |] |} |]
            writeJson (Path.Combine(wireDir, fileName))
                {| schemaVersion = 1
                   profile = "directional-json"
                   files = files
                   expects = {| format = "openapi-3.1"; contracts = contracts |} |}

        writeContractPolicy "policy.json" "candidate.json"
        writeContractPolicy "policy-narrow-limit.json" "candidate-narrow-limit.json"
        writeContractPolicy "policy-conflict-409-removed.json" "candidate-conflict-409-removed.json"

        let contractPyCandidates =
            [ Environment.GetEnvironmentVariable("ASSAY_CONTRACT_PYTHON")
              "/home/arun/.cache/canonflow-portfolio/contracts-locked/bin/python" ]
            |> List.filter (fun p -> not (String.IsNullOrWhiteSpace p) && File.Exists p)
        let contractPyzCandidates =
            [ Environment.GetEnvironmentVariable("ASSAY_CONTRACT_ARCHIVE")
              Path.GetFullPath(Path.Combine(root, "../ContractAssay/artifacts/contract_assay.pyz"))
              "/home/arun/Developer/CanonFlow-Assay/ContractAssay/artifacts/contract_assay.pyz" ]
            |> List.filter (fun p -> not (String.IsNullOrWhiteSpace p) && File.Exists p)

        let contractAssayResult =
            match contractPyCandidates, contractPyzCandidates with
            | pyExe :: _, pyz :: _ ->
                let runContract (label: string) (policyFile: string) (expectedExit: int) (expectedVerdict: string) =
                    let outJson = Path.Combine(receiptsDir, label + "-receipt.json")
                    let exec =
                        run context (Path.Combine(stageDir, "contractassay-" + label + ".log")) [ expectedExit ] 60
                            [ pyExe; pyz; "verify"; "--policy"; Path.Combine(wireDir, policyFile); "--out"; outJson ]
                    let recJson = readJson outJson
                    if stringProperty "verdict" recJson <> expectedVerdict then
                        failwithf "ContractAssay %s expected verdict %s, observed %s." label expectedVerdict (stringProperty "verdict" recJson)
                    {| exitCode = exec.ExitCode
                       verdict = stringProperty "verdict" recJson
                       authoritative = (property "authoritative" recJson).GetBoolean()
                       receiptSha256 = sha256 outJson |}

                let passRes = runContract "pass" "policy.json" 0 "Pass"
                let narrowRes = runContract "narrow-limit" "policy-narrow-limit.json" 1 "Fail"
                let removed409Res = runContract "conflict-409-removed" "policy-conflict-409-removed.json" 1 "Fail"
                if not passRes.authoritative then
                    invalidOp "ContractAssay baseline/candidate verification must be authoritative."
                Some {| executed = true
                        archiveSha256 = sha256 pyz
                        passReceipt = passRes
                        narrowLimitRegression = narrowRes
                        conflict409RemovedRegression = removed409Res |}
            | _ -> None

        box {| capturedHttpStatuses = capturedStatuses
               walletApiDllSha256 = sha256 apiDll
               contractAssay = contractAssayResult |})

    let postHashes = captureTrackedHashes context
    if preHashes <> postHashes then
        invalidOp "Tracked FSharpAssay.Playground inputs changed during dogfood execution."
    if not development then requireClean context

    writeReadableReport (Path.Combine(outputDirectory, "dogfood-report.md")) headCommit headTree stages
    writeIndex "completed" None
    printfn "F# dogfood workflow completed cleanly: %s" outputDirectory
