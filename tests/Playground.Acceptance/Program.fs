module Playground.Acceptance.Program

open System
open System.Text.Json
open Expecto

module W = WebuyCore.Domain.ValueObjects
module WM = WebuyCore.Domain.DomainModel
module WS = WebuyCore.Domain.StateMachines
module WE = WebuyCore.Domain.Enums
module WB = WebuyCore.Domain.ONDCBehavior

let value = function Ok x -> x | Error e -> failwithf "invalid fixture: %A" e
let count (item: 'a) =
    let _,fields = Microsoft.FSharp.Reflection.FSharpValue.GetUnionFields(box item, typeof<'a>, System.Reflection.BindingFlags.Public ||| System.Reflection.BindingFlags.NonPublic)
    unbox<int> fields.[0]
let now = DateTimeOffset(2026,1,10,12,0,0,TimeSpan.Zero)
let origin = W.GeoCoord.create 0.0 0.0 |> value
let order status : WM.Order = {
    Id=Guid.Empty; ONDC_txn_id=W.TransactionId Guid.Empty; ONDC_message_id=W.MessageId Guid.Empty
    ConsumerId=Guid.Empty; StoreId=Guid.Empty; StoreLocation=origin; PartnerId=None; Items=[]
    SubTotal=W.Money.create 100m |> value; DeliveryFee=W.Money.create 0m |> value
    SurgeFee=W.Money.create 0m |> value; Discount=W.Money.create 0m |> value; TotalFare=W.Money.create 100m |> value
    PaymentMethod=WE.PaymentMethod.UPI; PaymentStatus=WE.PaymentStatus.Initiated; Status=status
    OTP=W.OTP.create "1234" |> value; DeliveryAddress="fixture"; DeliveryLocation=origin
    DeliveryETA=W.DeliveryETA.create 30 |> value; Distance=W.Distance.create 1.0 |> value
    CreatedAt=now; ConfirmedAt=None; PackedAt=None; PickedUpAt=None; InTransitAt=None; DeliveredAt=None; CancelledAt=None; CancellationReason=None
}
let inventory () : WM.InventoryItem = {
    ProductId=Guid.Empty; StoreId=Guid.Empty
    Stock=W.StockCount.create 5 |> value; Reserved=W.StockCount.create 1 |> value; Available=W.StockCount.create 4 |> value
    ShelfLocation="A"; ExpiryBatch=Some(W.ExpiryDate.create (now.Date.AddDays(-1.)) (now.Date.AddDays(-2.)) |> value)
    StorageTemp=None; LastRestocked=now.AddDays(-2.); Status=WE.InventoryStatus.InStock
}

let evaluateMsbuildProjectReferences (root: string) (configuration: string) (targetFramework: string) (projRel: string) =
    let fullProj = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, projRel))
    let projDir = System.IO.Path.GetDirectoryName(fullProj)
    let dotnetExe =
        match Environment.GetEnvironmentVariable("ASSAY_DOTNET_ROOT") with
        | s when not (String.IsNullOrWhiteSpace s) -> System.IO.Path.Combine(s, "dotnet")
        | _ -> "dotnet"
    let outJson = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "fs-acc-msbuild-" + Guid.NewGuid().ToString("N") + ".json")
    try
        let psi =
            System.Diagnostics.ProcessStartInfo(
                dotnetExe,
                WorkingDirectory = root,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true)
        for arg in
            [ "msbuild"; fullProj
              "-nologo"
              "-nodeReuse:false"
              sprintf "-p:Configuration=%s" configuration
              sprintf "-p:TargetFramework=%s" targetFramework
              "-getItem:ProjectReference"
              sprintf "-getResultOutputFile:%s" outJson ] do
            psi.ArgumentList.Add(arg)
        psi.Environment["MSBUILDDISABLENODEREUSE"] <- "1"
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] <- "1"
        use proc = System.Diagnostics.Process.Start(psi)
        let stdout = proc.StandardOutput.ReadToEnd()
        let stderr = proc.StandardError.ReadToEnd()
        if not (proc.WaitForExit(60000)) then
            proc.Kill(entireProcessTree = true)
            failwithf "Timed out evaluating MSBuild ProjectReference items for %s" projRel
        if proc.ExitCode <> 0 || not (System.IO.File.Exists outJson) then
            failwithf "MSBuild ProjectReference evaluation failed for %s (%s/%s, exit %d): %s %s" projRel configuration targetFramework proc.ExitCode stdout stderr
        use doc = JsonDocument.Parse(System.IO.File.ReadAllText(outJson))
        let mutable itemsEl = Unchecked.defaultof<JsonElement>
        let mutable prEl = Unchecked.defaultof<JsonElement>
        if not (doc.RootElement.TryGetProperty("Items", &itemsEl)) || not (itemsEl.TryGetProperty("ProjectReference", &prEl)) then
            [||]
        else
            [| for item in prEl.EnumerateArray() do
                   let mutable fp = Unchecked.defaultof<JsonElement>
                   let mutable idEl = Unchecked.defaultof<JsonElement>
                   let fullPathProp = if item.TryGetProperty("FullPath", &fp) then fp.GetString() else ""
                   let identity = (if item.TryGetProperty("Identity", &idEl) then idEl.GetString() else "").Replace('\\', '/')
                   if not (String.IsNullOrEmpty fullPathProp && String.IsNullOrEmpty identity) then
                       let targetFull =
                           if not (String.IsNullOrEmpty fullPathProp) then System.IO.Path.GetFullPath(fullPathProp)
                           else System.IO.Path.GetFullPath(System.IO.Path.Combine(projDir, identity))
                       let mutable defEl = Unchecked.defaultof<JsonElement>
                       let defRaw = if item.TryGetProperty("DefiningProjectFullPath", &defEl) then defEl.GetString() else ""
                       let defFull = if not (String.IsNullOrEmpty defRaw) then System.IO.Path.GetFullPath(defRaw) else fullProj
                       let viaImported = not (String.Equals(defFull, fullProj, StringComparison.Ordinal))
                       let targetRel = System.IO.Path.GetRelativePath(root, targetFull).Replace('\\', '/')
                       let defRel =
                           if defFull.StartsWith(root + string System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal) then
                               System.IO.Path.GetRelativePath(root, defFull).Replace('\\', '/')
                           else defFull
                       yield targetRel, defRel, viaImported |]
    finally
        if System.IO.File.Exists outJson then System.IO.File.Delete(outJson)

[<Tests>]
let tests = testList "Imported enterprise acceptance" [
    for bad in [Double.NaN; Double.PositiveInfinity; Double.NegativeInfinity] do
        testCase (sprintf "coordinates reject nonfinite %A" bad) <| fun _ ->
            Expect.isError (W.GeoCoord.create bad 0.) "latitude must be finite"
            Expect.isError (W.GeoCoord.create 0. bad) "longitude must be finite"
        testCase (sprintf "distance rejects nonfinite %A" bad) <| fun _ -> Expect.isError (W.Distance.create bad) "distance must be finite"
        testCase (sprintf "discount rejects nonfinite %A" bad) <| fun _ -> Expect.isError (W.DiscountPct.create bad) "discount must be finite"
        testCase (sprintf "radius rejects nonfinite %A" bad) <| fun _ -> Expect.isError (W.DeliveryRadius.create bad) "radius must be finite"
    testCase "identifier fixture fits both domain and fifteen-character SQL field" <| fun _ ->
        Expect.isOk (W.GSTIN.create "22AAAAA0000A1Z5") "shared fifteen-character fixture"
        Expect.isError (W.GSTIN.create "22AAAAA0000A11Z5") "sixteen characters exceed the schema field"
    testCase "same location has zero distance" <| fun _ -> Expect.floatClose Accuracy.high (WebuyCore.Domain.DistanceUtil.calculate origin origin) 0. "same point"
    testCase "one degree is more than one hundred kilometres" <| fun _ ->
        let far=W.GeoCoord.create 1. 0. |> value
        Expect.isGreaterThan (WebuyCore.Domain.DistanceUtil.calculate origin far) 100. "geofence cannot use a constant mock"
    testCase "far partner cannot deliver an in-transit order" <| fun _ ->
        let far=W.GeoCoord.create 1. 0. |> value
        Expect.isError (WS.OrderStateMachine.onDeliver (order WE.OrderStatus.InTransit) far now) "outside 100m"
    testCase "near partner can deliver" <| fun _ ->
        let result=WS.OrderStateMachine.onDeliver (order WE.OrderStatus.InTransit) origin now |> value
        Expect.equal result.Status WE.OrderStatus.Delivered "valid transition"
    testCase "expiry quarantines inventory without constructing invalid quantity" <| fun _ ->
        let initial=inventory()
        let expired=WS.InventoryStateMachine.checkExpiry initial now |> value
        Expect.equal expired.Status WE.InventoryStatus.Expired "expired status"
        Expect.equal (count expired.Available) 0 "expired stock cannot be available"
        Expect.equal expired.Stock initial.Stock "physical stock retained for reconciliation"
        Expect.equal expired.Reserved initial.Reserved "reservations retained for explicit resolution"
    testCase "future cancellation is rejected" <| fun _ ->
        Expect.isError (WS.OrderStateMachine.onCancel (order WE.OrderStatus.Created) (now.AddSeconds(-1.))) "time cannot precede creation"
    testCase "wrong pickup OTP is rejected" <| fun _ -> Expect.isError (WS.OrderStateMachine.onPickup (order WE.OrderStatus.Packed) "0000" now) "OTP boundary"
    testCase "created order cannot be delivered directly" <| fun _ -> Expect.isError (WS.OrderStateMachine.onDeliver (order WE.OrderStatus.Created) origin now) "transition boundary"
    testCase "signature verification fails closed without a verifier" <| fun _ ->
        Expect.isError (WB.verifySignature "payload" "nonempty-fake-signature" "nonempty-fake-key") "nonempty strings are not cryptographic evidence"
    testCase "NACK error text remains JSON data" <| fun _ ->
        use parsed=JsonDocument.Parse(WB.handleAckNack (Error "quote\" and newline\n" : Result<unit,string>))
        Expect.equal (parsed.RootElement.GetProperty("error").GetProperty("message").GetString()) "quote\" and newline\n" "proper escaping"
    testCase "JSON null is rejected at the typed boundary" <| fun _ ->
        Expect.isError (WB.parseMessage<WebuyCore.Domain.BecknProtocol.SearchRequest> "null") "null is not a valid request"
    testCase "wallet rejects a negative debit" <| fun _ ->
        let balance : FintechWallet.Domain.WalletBalance = { WalletId=Guid.Empty;AvailableBalance=10m;LockedBalance=0m;UpdatedAt=now }
        Expect.isFalse (FintechWallet.Domain.WalletRules.canDebit balance -1m) "negative debit must not credit funds"
    testCase "wallet rejects a zero debit" <| fun _ ->
        let balance : FintechWallet.Domain.WalletBalance = { WalletId=Guid.Empty;AvailableBalance=10m;LockedBalance=0m;UpdatedAt=now }
        Expect.isFalse (FintechWallet.Domain.WalletRules.canDebit balance 0m) "zero is not a debit"
    testCase "wallet allows exact balance debit" <| fun _ ->
        let balance : FintechWallet.Domain.WalletBalance = { WalletId=Guid.Empty;AvailableBalance=10m;LockedBalance=0m;UpdatedAt=now }
        Expect.isTrue (FintechWallet.Domain.WalletRules.canDebit balance 10m) "inclusive funds boundary"
    testCase "airport null produces expected error" <| fun _ -> Expect.isError (AirlineCore.Domain.AirportCode.create null) "external null is rejected"
    testCase "banking positive amount rejects zero" <| fun _ -> Expect.isError (BankingCore.Domain.ValueObjects.PositiveAmount.create 0m) "positive amount invariant"
    testCase "hospital cannot register an existing patient" <| fun _ ->
        let dob=HospitalCore.Domain.DateOfBirth.create (DateTime(2000,1,1)) |> value
        let patient : HospitalCore.Domain.Patient = {Id=HospitalCore.Domain.PatientId Guid.Empty;FirstName="A";LastName="B";Dob=dob;Gender=HospitalCore.Domain.Other;Status=HospitalCore.Domain.Registered}
        Expect.isError (HospitalCore.Domain.PatientBehavior.execute (HospitalCore.Domain.PatientBehavior.Register("A","B",DateTime(2000,1,1),HospitalCore.Domain.Other)) (Some patient)) "closed command/state coverage"
    testCase "chat rejects read before send" <| fun _ ->
        let message : WecarCore.Domain.DomainModel.Message = {
            Id=WecarCore.Domain.DomainModel.MessageId Guid.Empty;SenderId=WecarCore.Domain.DomainModel.UserId Guid.Empty
            Target=WecarCore.Domain.DomainModel.DirectMessage(WecarCore.Domain.DomainModel.UserId Guid.Empty)
            Content=WecarCore.Domain.ValueObjects.MessageContent.create "hello" |> value;Type=WecarCore.Domain.DomainModel.Text;SentAt=now;ReadAt=None }
        Expect.isError (WecarCore.Domain.ChatBehavior.markRead message (now.AddSeconds(-1.))) "temporal invariant"
    testCase "explicit .fsassayrc boundaries classify all solution projects and forbid core-to-shell edges" <| fun _ ->
        let rec findRoot (dir: System.IO.DirectoryInfo) =
            if isNull dir then failwith "Repository root not found."
            elif System.IO.File.Exists(System.IO.Path.Combine(dir.FullName, "FSharpAssay.Playground.slnx")) then dir.FullName
            else findRoot dir.Parent
        let root = findRoot (System.IO.DirectoryInfo(AppContext.BaseDirectory))
        use rcDoc = JsonDocument.Parse(System.IO.File.ReadAllText(System.IO.Path.Combine(root, ".fsassayrc")))
        let strings (name: string) = [ for x in rcDoc.RootElement.GetProperty(name).EnumerateArray() -> x.GetString() ]
        let coreSet = strings "coreProjects" |> Set.ofList
        let shellSet = strings "shellProjects" |> Set.ofList
        Expect.isEmpty (Set.intersect coreSet shellSet) "coreProjects and shellProjects must be disjoint"

        let slnxDoc = System.Xml.Linq.XDocument.Load(System.IO.Path.Combine(root, "FSharpAssay.Playground.slnx"))
        let slnxProjects =
            [ for el in slnxDoc.Descendants(System.Xml.Linq.XName.Get "Project") -> el.Attribute(System.Xml.Linq.XName.Get "Path").Value.Replace('\\', '/') ]
            |> Set.ofList
        Expect.equal (Set.union coreSet shellSet) slnxProjects "every active solution project must have an explicit .fsassayrc boundary"

        use lockDoc = JsonDocument.Parse(System.IO.File.ReadAllText(System.IO.Path.Combine(root, "fsassay-policy.lock.json")))
        Expect.equal (lockDoc.RootElement.GetProperty("shapeContractVersion").GetString()) "fsharp-shape/1.0.0" "Shape contract identity"
        Expect.equal (lockDoc.RootElement.GetProperty("approvedBlockingRules").GetArrayLength()) 0 "zero blocking rule admissions"
        Expect.equal (lockDoc.RootElement.GetProperty("advisoryRules").GetArrayLength()) 0 "zero advisory rule admissions"

        let tfms =
            let xs = [ for x in lockDoc.RootElement.GetProperty("requiredTargetFrameworks").EnumerateArray() -> x.GetString() ]
            if List.isEmpty xs then [ "net11.0" ] else xs
        let runningConfig =
            let attr = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyConfigurationAttribute>(typeof<WM.Order>.Assembly)
            if isNull (box attr) then "" else attr.Configuration
        let configs =
            [ "Release"; runningConfig ]
            |> List.filter (String.IsNullOrWhiteSpace >> not)
            |> List.distinct

        let specs = [| for coreRel in coreSet do for cfg in configs do for tfm in tfms -> coreRel, cfg, tfm |]
        let evaluatedCoreEdges =
            specs
            |> Array.map (fun (coreRel, cfg, tfm) -> async { return coreRel, cfg, tfm, evaluateMsbuildProjectReferences root cfg tfm coreRel })
            |> fun jobs -> Async.Parallel(jobs, maxDegreeOfParallelism = 4)
            |> Async.RunSynchronously
        for coreRel, cfg, tfm, refs in evaluatedCoreEdges do
            for targetRel, definingRel, _ in refs do
                Expect.isFalse (Set.contains targetRel shellSet) (sprintf "forbidden core->shell edge (%s/%s): %s -> %s (defined in %s)" cfg tfm coreRel targetRel definingRel)
                Expect.isTrue (Set.contains targetRel coreSet) (sprintf "core project reference must stay inside coreProjects (%s/%s): %s -> %s (defined in %s)" cfg tfm coreRel targetRel definingRel)
    testCase "msbuild boundary evaluation detects core-to-shell project reference imported via Directory.Build.targets" <| fun _ ->
        let rec findRoot (dir: System.IO.DirectoryInfo) =
            if isNull dir then failwith "Repository root not found."
            elif System.IO.File.Exists(System.IO.Path.Combine(dir.FullName, "FSharpAssay.Playground.slnx")) then dir.FullName
            else findRoot dir.Parent
        let repoRoot = findRoot (System.IO.DirectoryInfo(AppContext.BaseDirectory))
        let work = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "fs-imported-ref-test-" + Guid.NewGuid().ToString("N"))
        System.IO.Directory.CreateDirectory(System.IO.Path.Combine(work, "Core")) |> ignore
        System.IO.Directory.CreateDirectory(System.IO.Path.Combine(work, "Shell")) |> ignore
        try
            System.IO.File.Copy(System.IO.Path.Combine(repoRoot, "global.json"), System.IO.Path.Combine(work, "global.json"))
            System.IO.File.WriteAllText(
                System.IO.Path.Combine(work, "Core/Core.fsproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>\n")
            System.IO.File.WriteAllText(
                System.IO.Path.Combine(work, "Shell/Shell.fsproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>\n")
            System.IO.File.WriteAllText(
                System.IO.Path.Combine(work, "Core/Directory.Build.targets"),
                "<Project><ItemGroup><ProjectReference Include=\"../Shell/Shell.fsproj\" /></ItemGroup></Project>\n")
            let refs = evaluateMsbuildProjectReferences work "Release" "net11.0" "Core/Core.fsproj"
            Expect.equal refs [| ("Shell/Shell.fsproj", "Core/Directory.Build.targets", true) |] "imported Directory.Build.targets ProjectReference must be detected"
        finally
            if System.IO.Directory.Exists work then System.IO.Directory.Delete(work, true)
    testCase "msbuild boundary evaluation detects Release-only core-to-shell project reference" <| fun _ ->
        let rec findRoot (dir: System.IO.DirectoryInfo) =
            if isNull dir then failwith "Repository root not found."
            elif System.IO.File.Exists(System.IO.Path.Combine(dir.FullName, "FSharpAssay.Playground.slnx")) then dir.FullName
            else findRoot dir.Parent
        let repoRoot = findRoot (System.IO.DirectoryInfo(AppContext.BaseDirectory))
        let work = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "fs-release-only-ref-test-" + Guid.NewGuid().ToString("N"))
        System.IO.Directory.CreateDirectory(System.IO.Path.Combine(work, "Core")) |> ignore
        System.IO.Directory.CreateDirectory(System.IO.Path.Combine(work, "Shell")) |> ignore
        try
            System.IO.File.Copy(System.IO.Path.Combine(repoRoot, "global.json"), System.IO.Path.Combine(work, "global.json"))
            System.IO.File.WriteAllText(
                System.IO.Path.Combine(work, "Core/Core.fsproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>\n  <ItemGroup Condition=\"'$(Configuration)' == 'Release'\">\n    <ProjectReference Include=\"../Shell/Shell.fsproj\" />\n  </ItemGroup>\n</Project>\n")
            System.IO.File.WriteAllText(
                System.IO.Path.Combine(work, "Shell/Shell.fsproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>\n")
            let debugRefs = evaluateMsbuildProjectReferences work "Debug" "net11.0" "Core/Core.fsproj"
            Expect.isEmpty debugRefs "Debug configuration should not see Release-only reference"
            let releaseRefs = evaluateMsbuildProjectReferences work "Release" "net11.0" "Core/Core.fsproj"
            Expect.equal releaseRefs [| ("Shell/Shell.fsproj", "Core/Core.fsproj", false) |] "Release configuration must detect Release-only core-to-shell reference"
        finally
            if System.IO.Directory.Exists work then System.IO.Directory.Delete(work, true)
    testCase "msbuild boundary evaluation detects core-to-shell project reference imported via Directory.Build.props" <| fun _ ->
        let rec findRoot (dir: System.IO.DirectoryInfo) =
            if isNull dir then failwith "Repository root not found."
            elif System.IO.File.Exists(System.IO.Path.Combine(dir.FullName, "FSharpAssay.Playground.slnx")) then dir.FullName
            else findRoot dir.Parent
        let repoRoot = findRoot (System.IO.DirectoryInfo(AppContext.BaseDirectory))
        let work = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "fs-imported-props-ref-test-" + Guid.NewGuid().ToString("N"))
        System.IO.Directory.CreateDirectory(System.IO.Path.Combine(work, "Core")) |> ignore
        System.IO.Directory.CreateDirectory(System.IO.Path.Combine(work, "Shell")) |> ignore
        try
            System.IO.File.Copy(System.IO.Path.Combine(repoRoot, "global.json"), System.IO.Path.Combine(work, "global.json"))
            System.IO.File.WriteAllText(
                System.IO.Path.Combine(work, "Core/Core.fsproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>\n")
            System.IO.File.WriteAllText(
                System.IO.Path.Combine(work, "Shell/Shell.fsproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>\n")
            System.IO.File.WriteAllText(
                System.IO.Path.Combine(work, "Core/Directory.Build.props"),
                "<Project><ItemGroup><ProjectReference Include=\"../Shell/Shell.fsproj\" /></ItemGroup></Project>\n")
            let refs = evaluateMsbuildProjectReferences work "Release" "net11.0" "Core/Core.fsproj"
            Expect.equal refs [| ("Shell/Shell.fsproj", "Core/Directory.Build.props", true) |] "imported Directory.Build.props ProjectReference must be detected"
        finally
            if System.IO.Directory.Exists work then System.IO.Directory.Delete(work, true)
    testCase "DecisionAssist.Cli gauntlet evaluates advisory packet and rejects duplicate or unmapped JSON" <| fun _ ->
        let rec findRoot (dir: System.IO.DirectoryInfo) =
            if isNull dir then failwith "Repository root not found."
            elif System.IO.File.Exists(System.IO.Path.Combine(dir.FullName, "FSharpAssay.Playground.slnx")) then dir.FullName
            else findRoot dir.Parent
        let repoRoot = findRoot (System.IO.DirectoryInfo(AppContext.BaseDirectory))
        let cfgAttr = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyConfigurationAttribute>(typeof<WM.Order>.Assembly)
        let cfg = if isNull (box cfgAttr) || String.IsNullOrWhiteSpace cfgAttr.Configuration then "Release" else cfgAttr.Configuration
        let cliDllCandidates =
            [ System.IO.Path.Combine(repoRoot, sprintf "samples/50-decision-assist/DecisionAssist.Cli/bin/%s/net11.0/DecisionAssist.Cli.dll" cfg)
              System.IO.Path.Combine(repoRoot, "samples/50-decision-assist/DecisionAssist.Cli/bin/Release/net11.0/DecisionAssist.Cli.dll")
              System.IO.Path.Combine(repoRoot, "samples/50-decision-assist/DecisionAssist.Cli/bin/Debug/net11.0/DecisionAssist.Cli.dll") ]
        let cliDll =
            match cliDllCandidates |> List.tryFind System.IO.File.Exists with
            | Some p -> p
            | None -> failwith "DecisionAssist.Cli.dll must be built before running acceptance tests."

        let invokeCli (args: string list) =
            let psi = System.Diagnostics.ProcessStartInfo("dotnet")
            psi.WorkingDirectory <- repoRoot
            psi.RedirectStandardOutput <- true
            psi.RedirectStandardError <- true
            psi.UseShellExecute <- false
            psi.ArgumentList.Add(cliDll)
            for a in args do psi.ArgumentList.Add(a)
            use proc = System.Diagnostics.Process.Start(psi)
            let stdout = proc.StandardOutput.ReadToEnd()
            let stderr = proc.StandardError.ReadToEnd()
            if not (proc.WaitForExit(30000)) then
                try proc.Kill(true) with _ -> ()
                failwith "DecisionAssist.Cli timed out."
            proc.ExitCode, stdout, stderr

        let work = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "fs-gauntlet-cli-test-" + Guid.NewGuid().ToString("N"))
        System.IO.Directory.CreateDirectory(work) |> ignore
        try
            let validPath = System.IO.Path.Combine(work, "valid.json")
            System.IO.File.WriteAllText(
                validPath,
                """{"gauntletBaselinePassed":26,"gauntletSnapshotMatches":true,"coreProjects":["Core/Core.fsproj"],"shellProjects":["Shell/Shell.fsproj"],"edges":[{"fromProject":"Core/Core.fsproj","fromRole":"core","toProject":"Shell/Shell.fsproj","toRole":"shell","configuration":"Release","targetFramework":"net11.0","definingFile":"Core/Directory.Build.targets","viaImportedFile":true}],"symbols":[{"symbol":"Debit.create","cyclomaticComplexity":4,"coverageKind":"Reconciled","linesCovered":5,"linesValid":5,"branchesCovered":2,"branchesValid":4,"unknownReason":""}],"mutants":[{"id":"m1","status":"Killed","passed":25,"failed":1},{"id":"m2","status":"TimedOut","passed":0,"failed":0}]}""")
            let rcOk, outOk, errOk = invokeCli [ "gauntlet"; validPath ]
            Expect.equal rcOk 0 ("valid gauntlet packet must exit 0: " + errOk)
            use doc = JsonDocument.Parse(outOk)
            Expect.equal (doc.RootElement.GetProperty("schema").GetString()) "fsharp-gauntlet-results/0.1" "schema identity"
            Expect.equal (doc.RootElement.GetProperty("architectureViolationCount").GetInt32()) 1 "imported core->shell violation reported"
            Expect.equal (doc.RootElement.GetProperty("observedAssertionKills").GetInt32()) 1 "TimedOut separated from observedAssertionKills"
            Expect.equal (doc.RootElement.GetProperty("symbols").[0].GetProperty("score").GetDecimal()) 6.00m "CC=4 at 50% CRAP score"

            let inconsistentKillPath = System.IO.Path.Combine(work, "inconsistent-kill.json")
            System.IO.File.WriteAllText(
                inconsistentKillPath,
                """{"gauntletBaselinePassed":106,"gauntletSnapshotMatches":true,"coreProjects":["Core/Core.fsproj"],"shellProjects":["Shell/Shell.fsproj"],"edges":[],"symbols":[],"mutants":[{"id":"inconsistent-kill","status":"Killed","passed":106,"failed":0}]}""")
            let rcInc, outInc, errInc = invokeCli [ "gauntlet"; inconsistentKillPath ]
            Expect.equal rcInc 0 ("inconsistent-kill packet must exit 0 with ContextRequired: " + errInc)
            use incDoc = JsonDocument.Parse(outInc)
            Expect.equal (incDoc.RootElement.GetProperty("observedAssertionKills").GetInt32()) 0 "Killed with 106 passed and 0 failed must not increment observedAssertionKills"
            Expect.isFalse (incDoc.RootElement.GetProperty("mutants").[0].GetProperty("providesAssertionKillEvidence").GetBoolean()) "inconsistent Killed must report providesAssertionKillEvidence=false"
            Expect.equal (incDoc.RootElement.GetProperty("mutants").[0].GetProperty("action").GetString()) "ContextRequired" "inconsistent Killed must route to ContextRequired"

            let omittedStatusPath = System.IO.Path.Combine(work, "omitted-status.json")
            System.IO.File.WriteAllText(
                omittedStatusPath,
                """{"gauntletBaselinePassed":106,"gauntletSnapshotMatches":true,"coreProjects":["Core/Core.fsproj"],"shellProjects":["Shell/Shell.fsproj"],"edges":[],"symbols":[],"mutants":[{"id":"specimen","passed":105,"failed":1}]}""")
            let rcOmit, _, _ = invokeCli [ "gauntlet"; omittedStatusPath ]
            Expect.equal rcOmit 65 "omitted mutant status rejected at CLI boundary"

            let dupPath = System.IO.Path.Combine(work, "dup.json")
            System.IO.File.WriteAllText(dupPath, """{"baselinePassed":1,"baselinePassed":1}""")
            let rcDup, _, _ = invokeCli [ "gauntlet"; dupPath ]
            Expect.equal rcDup 65 "duplicate JSON property rejected"

            let unmappedPath = System.IO.Path.Combine(work, "unmapped.json")
            System.IO.File.WriteAllText(unmappedPath, """{"unknownProperty":123}""")
            let rcUnmapped, _, _ = invokeCli [ "gauntlet"; unmappedPath ]
            Expect.equal rcUnmapped 65 "unmapped JSON property rejected"

            let rcBadArgs, _, _ = invokeCli [ "unknown"; "extra"; "args" ]
            Expect.equal rcBadArgs 64 "invalid CLI shape exits 64"
        finally
            if System.IO.Directory.Exists work then System.IO.Directory.Delete(work, true)
    testCase "workflows/assay.json and qualify.yml bind pinned 40-char FsAssay commit and dogfood stage" <| fun _ ->
        let rec findRoot (dir: System.IO.DirectoryInfo) =
            if isNull dir then failwith "Repository root not found."
            elif System.IO.File.Exists(System.IO.Path.Combine(dir.FullName, "FSharpAssay.Playground.slnx")) then dir.FullName
            else findRoot dir.Parent
        let repoRoot = findRoot (System.IO.DirectoryInfo(AppContext.BaseDirectory))
        use pinDoc = JsonDocument.Parse(System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot, "workflows/assay.json")))
        let rev = pinDoc.RootElement.GetProperty("revision").GetString()
        Expect.equal rev.Length 40 "full 40-hex commit SHA pinned in workflows/assay.json"
        Expect.equal (pinDoc.RootElement.GetProperty("sdk").GetString()) "11.0.100" "SDK 11.0.100 pinned"
        let wf = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot, ".github/workflows/qualify.yml"))
        Expect.isTrue (wf.Contains("dogfood", StringComparison.Ordinal)) "qualify.yml executes dogfood workflow"
    testCase "DecisionAssist.Cli describe and versioned decide satisfy all six shared qualification cases and byte-for-byte repeatability" <| fun _ ->
        let rec findRoot (dir: System.IO.DirectoryInfo) =
            if isNull dir then failwith "Repository root not found."
            elif System.IO.File.Exists(System.IO.Path.Combine(dir.FullName, "FSharpAssay.Playground.slnx")) then dir.FullName
            else findRoot dir.Parent
        let repoRoot = findRoot (System.IO.DirectoryInfo(AppContext.BaseDirectory))
        let cfgAttr = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyConfigurationAttribute>(typeof<WM.Order>.Assembly)
        let cfg = if isNull (box cfgAttr) || String.IsNullOrWhiteSpace cfgAttr.Configuration then "Release" else cfgAttr.Configuration
        let cliDll =
            [ System.IO.Path.Combine(repoRoot, sprintf "samples/50-decision-assist/DecisionAssist.Cli/bin/%s/net11.0/DecisionAssist.Cli.dll" cfg)
              System.IO.Path.Combine(repoRoot, "samples/50-decision-assist/DecisionAssist.Cli/bin/Release/net11.0/DecisionAssist.Cli.dll")
              System.IO.Path.Combine(repoRoot, "samples/50-decision-assist/DecisionAssist.Cli/bin/Debug/net11.0/DecisionAssist.Cli.dll") ]
            |> List.find System.IO.File.Exists

        let invokeCli (args: string list) =
            let psi = System.Diagnostics.ProcessStartInfo("dotnet")
            psi.WorkingDirectory <- repoRoot
            psi.RedirectStandardOutput <- true
            psi.RedirectStandardError <- true
            psi.UseShellExecute <- false
            psi.ArgumentList.Add(cliDll)
            for a in args do psi.ArgumentList.Add(a)
            use proc = System.Diagnostics.Process.Start(psi)
            let stdout = proc.StandardOutput.ReadToEnd()
            let stderr = proc.StandardError.ReadToEnd()
            if not (proc.WaitForExit(30000)) then
                try proc.Kill(true) with _ -> ()
                failwith "DecisionAssist.Cli timed out."
            proc.ExitCode, stdout, stderr

        let work = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "fs-shared-decision-cli-" + Guid.NewGuid().ToString("N"))
        System.IO.Directory.CreateDirectory(work) |> ignore
        try
            let snap = String.replicate 64 "a"
            let polSha = String.replicate 64 "c"
            let srcCommit = "1cae447bc81b8bb9ee3fa503a1ff1337d4c308a4"
            let prodId = "FsAssay/1.0.4:43.13.404.0"
            let receiptPath = System.IO.Path.Combine(work, "fsassay-receipt.json")
            let rawReceipt =
                sprintf """{"schemaVersion":"fsassay-authority-receipt/1.1.0","tool":"FsAssay","toolVersion":"1.0.4","candidate":{"kind":"commit","commitSha":"%s","dirty":false},"policy":{"sha256":"%s"},"toolchain":{"fsharpCompilerServiceVersion":"43.13.404.0"},"outcome":"Pass","authoritative":true}""" srcCommit polSha
            System.IO.File.WriteAllText(receiptPath, rawReceipt)
            let receiptSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.IO.File.ReadAllBytes(receiptPath)))

            // 1. Discovery + byte-for-byte repeat
            let rcD1, outD1, _ = invokeCli [ "describe" ]
            let rcD2, outD2, _ = invokeCli [ "describe" ]
            Expect.equal rcD1 0 "describe exits 0"
            Expect.equal outD1 outD2 "describe output is byte-for-byte repeatable"
            use descDoc = JsonDocument.Parse(outD1)
            Expect.equal (descDoc.RootElement.GetProperty("schemaVersion").GetString()) "assay-decision-describe/1.0" "describe schemaVersion"
            let declaredActions =
                [ for a in descDoc.RootElement.GetProperty("actions").EnumerateArray() -> a.GetProperty("action").GetString() ]
                |> Set.ofList
            let declaredReasons =
                [ for a in descDoc.RootElement.GetProperty("actions").EnumerateArray() do
                      for c in a.GetProperty("reasonCodes").EnumerateArray() -> c.GetString() ]
                |> Set.ofList

            let runValidDecideTwice name payloadObj =
                let path = System.IO.Path.Combine(work, name + ".json")
                System.IO.File.WriteAllText(path, JsonSerializer.Serialize(payloadObj))
                let rc1, out1, err1 = invokeCli [ "decide"; path ]
                let rc2, out2, _ = invokeCli [ "decide"; path ]
                Expect.equal rc1 0 (name + " run1 exits 0: " + err1)
                Expect.equal rc2 0 (name + " run2 exits 0")
                Expect.equal out1 out2 (name + " canonical response is byte-for-byte repeatable")
                let parsed = JsonDocument.Parse(out1).RootElement.Clone()
                Expect.equal (parsed.GetProperty("schemaVersion").GetString()) "assay-decision-response/1.0" "response schemaVersion"
                Expect.isTrue (Set.contains (parsed.GetProperty("action").GetString()) declaredActions) "action declared in describe"
                Expect.isTrue (Set.contains (parsed.GetProperty("reasonCode").GetString()) declaredReasons) "reasonCode declared in describe"
                parsed

            let mkReq expSrc receiptOpt failedReq probes mutants =
                {| schemaVersion = "assay-decision-request/1.0"
                   sourceSnapshotSha256 = snap
                   evidenceSnapshotSha256 = snap
                   expectedSourceIdentity = expSrc
                   expectedProducerIdentity = prodId
                   expectedPolicySha256 = polSha
                   receipt = receiptOpt
                   baseline = {| state = "Passed"; passed = 106 |}
                   remainingProbeBudget = 2
                   failedRequirementId = failedReq
                   registeredProbes = probes
                   mutants = mutants |}

            let validRecRef = box {| path = receiptPath; expectedSha256 = receiptSha |}

            // 2. Registered probe
            let probeRes =
                runValidDecideTwice "probe"
                    (mkReq srcCommit validRecRef "WALLET-LIMIT-001"
                        [| {| id = "wallet-limit-boundary-probe"; requirementId = "WALLET-LIMIT-001"; ``module`` = "ParityAssay" |} |]
                        [||])
            Expect.equal (probeRes.GetProperty("action").GetString()) "RunRegisteredProbe" "probe action"
            Expect.equal (probeRes.GetProperty("probeId").GetString()) "wallet-limit-boundary-probe" "probeId retained"
            Expect.equal (probeRes.GetProperty("requirementId").GetString()) "WALLET-LIMIT-001" "requirementId retained"

            // 3. Evidence gaps (stale receipt + missing receipt) & fresh revisit
            let staleRes = runValidDecideTwice "stale" (mkReq "stale-commit" validRecRef null [||] [||])
            Expect.equal (staleRes.GetProperty("action").GetString()) "ContextRequired" "stale receipt stops decision"
            Expect.equal (staleRes.GetProperty("reasonCode").GetString()) "receipt-source-identity-mismatch" "stale receipt reasonCode"
            Expect.equal (staleRes.GetProperty("nativeReceipt").ValueKind) JsonValueKind.Null "unverified receipt omitted"

            let missingRes = runValidDecideTwice "missing" (mkReq srcCommit null null [||] [||])
            Expect.equal (missingRes.GetProperty("reasonCode").GetString()) "missing-required-evidence" "missing receipt reasonCode"

            // Valid JSON native receipts missing required fields (missing F# commitSha & missing C# policy object)
            let incFsPath = System.IO.Path.Combine(work, "incomplete-fs-missing-commit.json")
            System.IO.File.WriteAllText(
                incFsPath,
                sprintf """{"schemaVersion":"fsassay-authority-receipt/1.1.0","tool":"FsAssay","toolVersion":"1.0.4","candidate":{"kind":"commit","dirty":false},"policy":{"sha256":"%s"},"toolchain":{"fsharpCompilerServiceVersion":"43.13.404.0"},"outcome":"Pass","authoritative":true}""" polSha)
            let incFsSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.IO.File.ReadAllBytes(incFsPath)))
            let incFsRes = runValidDecideTwice "incomplete-fs-commit" (mkReq srcCommit (box {| path = incFsPath; expectedSha256 = incFsSha |}) null [||] [||])
            Expect.equal (incFsRes.GetProperty("action").GetString()) "ContextRequired" "missing F# commitSha returns ContextRequired"
            Expect.equal (incFsRes.GetProperty("reasonCode").GetString()) "missing-required-evidence" "missing F# commitSha reasonCode"
            Expect.equal (incFsRes.GetProperty("nativeReceipt").ValueKind) JsonValueKind.Null "incomplete F# receipt omitted"

            let incCsPath = System.IO.Path.Combine(work, "incomplete-cs-missing-policy.json")
            let analyzerSha = String.replicate 64 "e"
            let walletSha = String.replicate 64 "f"
            System.IO.File.WriteAllText(
                incCsPath,
                sprintf """{"schemaVersion":"1.2.0","verdict":"pass","exitCode":0,"evidence":{"toolVersion":"0.2.0-rc.1","authoritative":true,"analyzers":[{"sha256":"%s"}],"sources":[{"path":"Wallet.cs","sha256":"%s"}]}}""" analyzerSha walletSha)
            let incCsSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.IO.File.ReadAllBytes(incCsPath)))
            let incCsRes = runValidDecideTwice "incomplete-cs-policy" (mkReq srcCommit (box {| path = incCsPath; expectedSha256 = incCsSha |}) null [||] [||])
            Expect.equal (incCsRes.GetProperty("action").GetString()) "ContextRequired" "missing C# policy object returns ContextRequired"
            Expect.equal (incCsRes.GetProperty("reasonCode").GetString()) "missing-required-evidence" "missing C# policy object reasonCode"
            Expect.equal (incCsRes.GetProperty("nativeReceipt").ValueKind) JsonValueKind.Null "incomplete C# receipt omitted"

            let revisitRes = runValidDecideTwice "revisit" (mkReq srcCommit validRecRef null [||] [||])
            Expect.equal (revisitRes.GetProperty("action").GetString()) "NoInvestigation" "fresh revisit resolves ContextRequired"
            Expect.equal (revisitRes.GetProperty("nativeReceipt").GetProperty("receiptSha256").GetString()) receiptSha "verified receipt carried"

            // 4. Mutation evidence (0 failures vs valid kill)
            let zeroKillRes =
                runValidDecideTwice "mut-zero"
                    (mkReq srcCommit validRecRef null [||]
                        [| {| id = "m-zero"; requirementId = "WALLET-LIMIT-001"; status = "Killed"; passed = 106; failed = 0 |} |])
            Expect.equal (zeroKillRes.GetProperty("action").GetString()) "ContextRequired" "0 failures cannot count as kill"
            Expect.equal (zeroKillRes.GetProperty("observedAssertionKills").GetInt32()) 0 "observedAssertionKills=0"

            let validKillRes =
                runValidDecideTwice "mut-kill"
                    (mkReq srcCommit validRecRef null [||]
                        [| {| id = "m-kill"; requirementId = "WALLET-LIMIT-001"; status = "Killed"; passed = 105; failed = 1 |} |])
            Expect.equal (validKillRes.GetProperty("action").GetString()) "NoInvestigation" "valid kill action"
            Expect.equal (validKillRes.GetProperty("observedAssertionKills").GetInt32()) 1 "observedAssertionKills=1"

            // 5. Survivor (WALLET-MAX-CAP-004)
            let survRes =
                runValidDecideTwice "survivor"
                    (mkReq srcCommit validRecRef null [||]
                        [| {| id = "wallet-max-cap-survivor"; requirementId = "WALLET-MAX-CAP-004"; status = "Survived"; passed = 106; failed = 0 |} |])
            Expect.equal (survRes.GetProperty("action").GetString()) "ReviewSurvivor" "survivor routed to ReviewSurvivor"
            Expect.equal (survRes.GetProperty("survivingMutantCount").GetInt32()) 1 "survivingMutantCount=1"

            // 6. Reject unsupported version & preserve legacy 1-arg syntax
            let badVerPath = System.IO.Path.Combine(work, "bad-ver.json")
            let badPayload =
                {| (mkReq srcCommit validRecRef null [||] [||]) with schemaVersion = "assay-decision-request/9.9" |}
            System.IO.File.WriteAllText(badVerPath, JsonSerializer.Serialize(badPayload))
            let rcBadVer, _, _ = invokeCli [ "decide"; badVerPath ]
            Expect.equal rcBadVer 65 "unsupported schemaVersion rejected"

            let legacyPath = System.IO.Path.Combine(work, "legacy.json")
            System.IO.File.WriteAllText(legacyPath, """{"baselinePassed":106,"snapshotMatches":true,"candidates":[{"id":"c1","status":"Survived","passed":106,"failed":0}]}""")
            let rcLegacy, outLegacy, _ = invokeCli [ legacyPath ]
            Expect.equal rcLegacy 0 "legacy 1-arg invocation preserved"
            use legDoc = JsonDocument.Parse(outLegacy)
            Expect.equal (legDoc.RootElement.GetProperty("provider").GetString()) "offline" "legacy provider field preserved"
        finally
            if System.IO.Directory.Exists work then System.IO.Directory.Delete(work, true)
]
