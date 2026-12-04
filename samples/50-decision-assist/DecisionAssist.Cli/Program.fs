module Playground.DecisionAssist.Cli

open System
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open FsAssay.Playground.DecisionAssist

// System.Text.Json applies required-property checks to the boundary DTOs.
[<CLIMutable>]
type Candidate =
    { [<Serialization.JsonRequired>]
      id: string
      [<Serialization.JsonRequired>]
      status: string
      [<Serialization.JsonRequired>]
      passed: int
      [<Serialization.JsonRequired>]
      failed: int }

[<CLIMutable>]
type Execution =
    { [<Serialization.JsonRequired>]
      baselinePassed: int
      [<Serialization.JsonRequired>]
      snapshotMatches: bool
      [<Serialization.JsonRequired>]
      candidates: Candidate array }

[<CLIMutable>]
type SymbolDto =
    { [<Serialization.JsonRequired>]
      symbol: string
      [<Serialization.JsonRequired>]
      cyclomaticComplexity: int
      [<Serialization.JsonRequired>]
      coverageKind: string
      [<Serialization.JsonRequired>]
      linesCovered: int
      [<Serialization.JsonRequired>]
      linesValid: int
      [<Serialization.JsonRequired>]
      branchesCovered: int
      [<Serialization.JsonRequired>]
      branchesValid: int
      unknownReason: string }

[<CLIMutable>]
type BoundaryEdgeDto =
    { [<Serialization.JsonRequired>]
      fromProject: string
      [<Serialization.JsonRequired>]
      fromRole: string
      [<Serialization.JsonRequired>]
      toProject: string
      [<Serialization.JsonRequired>]
      toRole: string
      [<Serialization.JsonRequired>]
      configuration: string
      [<Serialization.JsonRequired>]
      targetFramework: string
      [<Serialization.JsonRequired>]
      definingFile: string
      [<Serialization.JsonRequired>]
      viaImportedFile: bool }

[<CLIMutable>]
type GauntletPacket =
    { [<Serialization.JsonRequired>]
      gauntletBaselinePassed: int
      [<Serialization.JsonRequired>]
      gauntletSnapshotMatches: bool
      [<Serialization.JsonRequired>]
      coreProjects: string array
      [<Serialization.JsonRequired>]
      shellProjects: string array
      [<Serialization.JsonRequired>]
      edges: BoundaryEdgeDto array
      [<Serialization.JsonRequired>]
      symbols: SymbolDto array
      [<Serialization.JsonRequired>]
      mutants: Candidate array }

[<CLIMutable>]
type SharedReceiptRefDto =
    { [<Serialization.JsonRequired>]
      path: string
      [<Serialization.JsonRequired>]
      expectedSha256: string }

[<CLIMutable>]
type SharedBaselineDto =
    { [<Serialization.JsonRequired>]
      state: string
      [<Serialization.JsonRequired>]
      passed: int }

[<CLIMutable>]
type SharedRegisteredProbeDto =
    { [<Serialization.JsonRequired>]
      id: string
      [<Serialization.JsonRequired>]
      requirementId: string
      [<Serialization.JsonRequired>]
      ``module``: string }

[<CLIMutable>]
type SharedMutantDto =
    { [<Serialization.JsonRequired>]
      id: string
      requirementId: string
      [<Serialization.JsonRequired>]
      status: string
      [<Serialization.JsonRequired>]
      passed: int
      [<Serialization.JsonRequired>]
      failed: int }

[<CLIMutable>]
type SharedDecisionRequestDto =
    { [<Serialization.JsonRequired>]
      schemaVersion: string
      [<Serialization.JsonRequired>]
      sourceSnapshotSha256: string
      [<Serialization.JsonRequired>]
      evidenceSnapshotSha256: string
      [<Serialization.JsonRequired>]
      expectedSourceIdentity: string
      [<Serialization.JsonRequired>]
      expectedProducerIdentity: string
      [<Serialization.JsonRequired>]
      expectedPolicySha256: string
      receipt: SharedReceiptRefDto
      baseline: SharedBaselineDto
      [<Serialization.JsonRequired>]
      remainingProbeBudget: int
      failedRequirementId: string
      [<Serialization.JsonRequired>]
      registeredProbes: SharedRegisteredProbeDto array
      [<Serialization.JsonRequired>]
      mutants: SharedMutantDto array }

let private checkUnique (root: JsonElement) =
    let rec walk (element: JsonElement) =
        match element.ValueKind with
        | JsonValueKind.Object ->
            let seen = HashSet<string>(StringComparer.Ordinal)
            for prop in element.EnumerateObject() do
                if not (seen.Add prop.Name) then
                    raise (JsonException("Duplicate JSON property: " + prop.Name))
                walk prop.Value
        | JsonValueKind.Array ->
            for item in element.EnumerateArray() do
                walk item
        | _ -> ()
    walk root

let private evidence baselinePassed (candidate: Candidate) =
    match candidate.status with
    | "Survived" when baselinePassed > 0 && candidate.passed = baselinePassed && candidate.failed = 0 -> Passed candidate.passed
    | "Killed" when baselinePassed > 0 && candidate.failed > 0 && candidate.passed >= 0 && candidate.passed + candidate.failed = baselinePassed -> Failed candidate.failed
    | "Invalid" when candidate.passed = 0 && candidate.failed = 0 -> Invalid "candidate did not compile"
    | _ -> Unavailable "candidate evidence is inconsistent"

let private advise execution (candidate: Candidate) =
    let observation =
        { Baseline = Passed execution.baselinePassed
          Candidate = Some (evidence execution.baselinePassed candidate)
          SnapshotMatches = execution.snapshotMatches
          RemainingBudget = 0
          Probe = None }

    let action, reason = observation |> Decision.decide |> Decision.describe
    {| id = candidate.id; action = action; reason = reason |}

let private parseRole = function
    | "core" | "Core" -> Core
    | "shell" | "Shell" -> Shell
    | "unclassified" | "Unclassified" -> Unclassified
    | other -> raise (JsonException("Unknown project role: " + other))

let private parseMutantStatus = function
    | "Killed" -> MutantOutcome.Killed
    | "Survived" -> MutantOutcome.Survived
    | "NoCoverage" -> MutantOutcome.NoCoverage
    | "Invalid" | "InvalidSource" | "InvalidMutant" -> MutantOutcome.InvalidSource
    | "TimedOut" -> MutantOutcome.TimedOut
    | "RunnerError" -> MutantOutcome.RunnerError
    | "Skipped" -> MutantOutcome.Skipped
    | "MissingReport" -> MutantOutcome.MissingReport
    | other -> raise (JsonException("Unknown mutant status: " + other))

let private tryParseVerdict = function
    | "Pass" | "pass" -> Some NativeVerdict.Pass
    | "Fail" | "fail" -> Some NativeVerdict.Fail
    | "Inconclusive" | "inconclusive" -> Some NativeVerdict.Inconclusive
    | "ToolFailure" | "toolFailure" | "tool-failure" -> Some NativeVerdict.ToolFailure
    | _ -> None

let private tryGetObject (name: string) (parent: JsonElement) =
    let mutable el = Unchecked.defaultof<JsonElement>
    if parent.ValueKind = JsonValueKind.Object && parent.TryGetProperty(name, &el) && el.ValueKind = JsonValueKind.Object then
        Some el
    else
        None

let private tryGetArray (name: string) (parent: JsonElement) =
    let mutable el = Unchecked.defaultof<JsonElement>
    if parent.ValueKind = JsonValueKind.Object && parent.TryGetProperty(name, &el) && el.ValueKind = JsonValueKind.Array then
        Some el
    else
        None

let private tryGetBool (name: string) (parent: JsonElement) =
    let mutable el = Unchecked.defaultof<JsonElement>
    if parent.ValueKind = JsonValueKind.Object
       && parent.TryGetProperty(name, &el)
       && (el.ValueKind = JsonValueKind.True || el.ValueKind = JsonValueKind.False) then
        Some (el.GetBoolean())
    else
        None

let private tryGetNonEmptyString (name: string) (parent: JsonElement) =
    let mutable el = Unchecked.defaultof<JsonElement>
    if parent.ValueKind = JsonValueKind.Object && parent.TryGetProperty(name, &el) && el.ValueKind = JsonValueKind.String then
        let s = el.GetString()
        if String.IsNullOrWhiteSpace s then None else Some s
    else
        None

let private tryGetSha256String (name: string) (parent: JsonElement) =
    match tryGetNonEmptyString name parent with
    | Some raw ->
        let lower = raw.ToLowerInvariant()
        if SharedDecision.isSha256 lower then Some lower else None
    | None -> None

let private parseBaselineState (dto: SharedBaselineDto) =
    if isNull (box dto) then
        BaselineMissing
    else
        match dto.state with
        | "Passed" -> BaselinePassed dto.passed
        | "Failed" -> BaselineFailed
        | "Invalid" -> BaselineInvalid
        | "Missing" -> BaselineMissing
        | other -> raise (JsonException("Unsupported baseline state: " + other))

let private decodeNativeReceiptFile (receiptPath: string) : ReceiptInput =
    if String.IsNullOrWhiteSpace receiptPath || not (File.Exists receiptPath) then
        MissingReceipt
    else
        let info = FileInfo(receiptPath)
        if info.Length > 16L * 1024L * 1024L then
            raise (JsonException("Native receipt exceeds 16 MiB boundary."))
        let rawBytes = File.ReadAllBytes(receiptPath)
        let actualSha256 = Convert.ToHexStringLower(SHA256.HashData(rawBytes))
        use doc = JsonDocument.Parse(rawBytes)
        let root = doc.RootElement
        checkUnique root
        match tryGetNonEmptyString "schemaVersion" root with
        | None -> IncompleteReceipt
        | Some schemaVer when schemaVer.StartsWith("fsassay-authority-receipt/", StringComparison.Ordinal) ->
            let parsed =
                match tryGetNonEmptyString "outcome" root |> Option.bind tryParseVerdict,
                      tryGetBool "authoritative" root,
                      tryGetNonEmptyString "toolVersion" root,
                      tryGetObject "toolchain" root |> Option.bind (tryGetNonEmptyString "fsharpCompilerServiceVersion"),
                      tryGetObject "candidate" root,
                      tryGetObject "policy" root |> Option.bind (tryGetSha256String "sha256") with
                | Some verdict, Some authoritative, Some toolVersion, Some fcsVersion, Some candidate, Some policySha ->
                    match tryGetNonEmptyString "commitSha" candidate, tryGetBool "dirty" candidate with
                    | Some sourceId, Some dirty ->
                        Some
                            { Verifier = "FSharpAssay"
                              Verdict = verdict
                              Authoritative = authoritative
                              Dirty = dirty
                              ActualSha256 = actualSha256
                              SourceIdentity = sourceId
                              ProducerIdentity = "FsAssay/" + toolVersion + ":" + fcsVersion
                              PolicySha256 = policySha }
                    | _ -> None
                | _ -> None
            match parsed with
            | Some obs -> ObservedReceipt obs
            | None -> IncompleteReceipt
        | Some _ ->
            match tryGetObject "evidence" root with
            | None -> IncompleteReceipt
            | Some ev ->
                match tryGetNonEmptyString "verdict" root |> Option.bind tryParseVerdict,
                      tryGetBool "authoritative" ev,
                      tryGetNonEmptyString "toolVersion" ev,
                      tryGetObject "policy" ev |> Option.bind (tryGetSha256String "sha256"),
                      tryGetArray "analyzers" ev,
                      tryGetArray "sources" ev with
                | Some verdict, Some authoritative, Some toolVersion, Some policySha, Some analyzersEl, Some sourcesEl
                    when analyzersEl.GetArrayLength() > 0 && sourcesEl.GetArrayLength() > 0 ->
                    let analyzerItems = [| for a in analyzersEl.EnumerateArray() -> tryGetSha256String "sha256" a |]
                    let mutable genEl = Unchecked.defaultof<JsonElement>
                    let excludedOpt =
                        if not (ev.TryGetProperty("generatedCode", &genEl)) || genEl.ValueKind = JsonValueKind.Null then
                            Some Set.empty
                        elif genEl.ValueKind <> JsonValueKind.Array then
                            None
                        else
                            let rec collect acc items =
                                match items with
                                | [] -> Some acc
                                | (g: JsonElement) :: rest ->
                                    if g.ValueKind <> JsonValueKind.Object then
                                        None
                                    else
                                        match tryGetBool "excluded" g with
                                        | Some true ->
                                            match tryGetNonEmptyString "path" g with
                                            | Some p -> collect (Set.add (p.Replace('\\', '/')) acc) rest
                                            | None -> None
                                        | _ -> collect acc rest
                            collect Set.empty [ for g in genEl.EnumerateArray() -> g ]
                    let sourceItems =
                        [| for s in sourcesEl.EnumerateArray() ->
                               match tryGetNonEmptyString "path" s, tryGetSha256String "sha256" s with
                               | Some p, Some h -> Some (p.Replace('\\', '/'), h)
                               | _ -> None |]
                    if Array.exists Option.isNone analyzerItems || Option.isNone excludedOpt || Array.exists Option.isNone sourceItems then
                        IncompleteReceipt
                    else
                        let excluded = excludedOpt.Value
                        let analyzerHashes = analyzerItems |> Array.choose id |> Array.sort
                        let canonicalSources =
                            sourceItems
                            |> Array.choose id
                            |> Array.filter (fun (p, _) ->
                                not (Set.contains p excluded)
                                && not (p.StartsWith("obj/", StringComparison.Ordinal))
                                && not (p.Contains("/obj/", StringComparison.Ordinal)))
                            |> Array.sortBy fst
                            |> Array.map (fun (p, h) -> p + ":" + h)
                        if Array.isEmpty canonicalSources then
                            IncompleteReceipt
                        else
                            let producerId = "CsAssay/" + toolVersion + ":" + String.Join(",", analyzerHashes)
                            let sourceId = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(String.Join("\n", canonicalSources))))
                            ObservedReceipt
                                { Verifier = "CSharpAssay"
                                  Verdict = verdict
                                  Authoritative = authoritative
                                  Dirty = false
                                  ActualSha256 = actualSha256
                                  SourceIdentity = sourceId
                                  ProducerIdentity = producerId
                                  PolicySha256 = policySha }
                | _ -> IncompleteReceipt

let private runDescribe () =
    let doc = SharedDecision.describe "DecisionAssist.Cli" "fsharp" "FSharpAssay"
    let payload =
        {| schemaVersion = doc.SchemaVersion
           adapter = doc.Adapter
           language = doc.Language
           nativeVerifier = doc.NativeVerifier
           supportedRequestVersions = doc.SupportedRequestVersions
           supportedResponseVersions = doc.SupportedResponseVersions
           nativeVerdicts = doc.NativeVerdicts |> List.map SharedDecision.verdictName
           actions =
               doc.Actions
               |> List.map (fun a ->
                   {| action = SharedDecision.actionName a.Action
                      reasonCodes = a.ReasonCodes
                      requiredEvidence = a.RequiredEvidence |})
           authority = doc.Authority |}
    printfn "%s" (JsonSerializer.Serialize(payload, JsonSerializerOptions(WriteIndented = true)))
    0

let private runSharedDecide (input: string) =
    let info = FileInfo(input)
    if info.Length > 2L * 1024L * 1024L then
        raise (JsonException("Packet exceeds 2 MiB boundary."))
    let text = File.ReadAllText input
    use doc = JsonDocument.Parse text
    checkUnique doc.RootElement
    let options = JsonSerializerOptions(UnmappedMemberHandling = Serialization.JsonUnmappedMemberHandling.Disallow)
    let req = JsonSerializer.Deserialize<SharedDecisionRequestDto>(text, options)
    if isNull (box req) || req.schemaVersion <> SharedDecision.RequestSchemaVersion
       || isNull req.registeredProbes || isNull req.mutants then
        raise (JsonException("Unsupported or incomplete shared decision request."))

    let probes =
        req.registeredProbes
        |> Array.toList
        |> List.map (fun p ->
            if isNull (box p) || String.IsNullOrWhiteSpace p.id || String.IsNullOrWhiteSpace p.requirementId || String.IsNullOrWhiteSpace p.``module`` then
                raise (JsonException("RegisteredProbe requires non-empty id, requirementId, and module."))
            { SharedRegisteredProbe.Id = p.id
              RequirementId = p.requirementId
              Module = p.``module`` })

    let mutants =
        req.mutants
        |> Array.toList
        |> List.map (fun m ->
            if isNull (box m) || String.IsNullOrWhiteSpace m.id then
                raise (JsonException("Mutant entry requires non-empty id."))
            { Id = m.id
              RequirementId = if isNull m.requirementId then "" else m.requirementId
              Outcome = parseMutantStatus m.status
              Passed = m.passed
              Failed = m.failed })

    let receiptInput =
        if isNull (box req.receipt) then MissingReceipt
        elif isNull req.receipt.path || isNull req.receipt.expectedSha256 then
            raise (JsonException("Receipt reference requires path and expectedSha256."))
        else decodeNativeReceiptFile req.receipt.path

    let binding =
        { SourceSnapshotSha256 = if isNull req.sourceSnapshotSha256 then "" else req.sourceSnapshotSha256
          EvidenceSnapshotSha256 = if isNull req.evidenceSnapshotSha256 then "" else req.evidenceSnapshotSha256
          ExpectedReceiptSha256 = if isNull (box req.receipt) || isNull req.receipt.expectedSha256 then "" else req.receipt.expectedSha256
          ExpectedSourceIdentity = if isNull req.expectedSourceIdentity then "" else req.expectedSourceIdentity
          ExpectedProducerIdentity = if isNull req.expectedProducerIdentity then "" else req.expectedProducerIdentity
          ExpectedPolicySha256 = if isNull req.expectedPolicySha256 then "" else req.expectedPolicySha256 }

    let failedReq =
        if String.IsNullOrWhiteSpace req.failedRequirementId then None
        else Some req.failedRequirementId

    let eval =
        SharedDecision.decide
            binding
            receiptInput
            (parseBaselineState req.baseline)
            req.remainingProbeBudget
            failedReq
            probes
            mutants

    let probeId, requirementId =
        match eval.SelectedProbe with
        | Some p -> p.Id, p.RequirementId
        | None -> null, null

    let nativeReceiptObj =
        match eval.NativeReceipt with
        | Some r ->
            box
                {| verifier = r.Verifier
                   verdict = SharedDecision.verdictName r.Verdict
                   authoritative = r.Authoritative
                   receiptSha256 = r.ReceiptSha256
                   sourceIdentity = r.SourceIdentity
                   producerIdentity = r.ProducerIdentity
                   policySha256 = r.PolicySha256 |}
        | None -> null

    let retainedPayload =
        eval.RetainedMutants
        |> List.map (fun r ->
            {| id = r.Id
               requirementId = r.RequirementId
               status = SharedDecision.mutantOutcomeName r.Outcome
               passed = r.Passed
               failed = r.Failed
               validatedAssertionKill = r.ValidatedAssertionKill |})

    let responsePayload =
        {| schemaVersion = eval.SchemaVersion
           sourceSnapshotSha256 = eval.SourceSnapshotSha256
           action = SharedDecision.actionName eval.Action
           reasonCode = eval.ReasonCode
           reason = eval.Reason
           probeId = probeId
           requirementId = requirementId
           nativeReceipt = nativeReceiptObj
           observedAssertionKills = eval.ObservedAssertionKills
           survivingMutantCount = eval.SurvivingMutantCount
           retainedMutants = retainedPayload
           authority = eval.Authority |}

    printfn "%s" (JsonSerializer.Serialize(responsePayload, JsonSerializerOptions(WriteIndented = true)))
    0

let private runGauntlet (input: string) =
    let info = FileInfo(input)
    if info.Length > 2L * 1024L * 1024L then
        raise (JsonException("Packet exceeds 2 MiB boundary."))
    let text = File.ReadAllText input
    use doc = JsonDocument.Parse text
    checkUnique doc.RootElement
    let options = JsonSerializerOptions(UnmappedMemberHandling = Serialization.JsonUnmappedMemberHandling.Disallow)
    let packet = JsonSerializer.Deserialize<GauntletPacket>(text, options)
    if isNull (box packet) || isNull packet.coreProjects || isNull packet.shellProjects
       || isNull packet.edges || isNull packet.symbols || isNull packet.mutants then
        raise (JsonException("Incomplete gauntlet packet."))

    let edges =
        packet.edges
        |> Array.toList
        |> List.map (fun e ->
            if isNull (box e) then
                raise (JsonException("Null boundary edge entry."))
            { FromProject = e.fromProject
              FromRole = parseRole e.fromRole
              ToProject = e.toProject
              ToRole = parseRole e.toRole
              Configuration = e.configuration
              TargetFramework = e.targetFramework
              DefiningFile = e.definingFile
              Origin = if e.viaImportedFile then ImportedBuildFile else DirectProjectFile })

    match Boundaries.evaluate (Array.toList packet.coreProjects) (Array.toList packet.shellProjects) edges with
    | Error err ->
        eprintfn "Invalid boundary graph: %s" err
        65
    | Ok violations ->
        let symbols =
            packet.symbols
            |> Array.map (fun s ->
                if isNull (box s) || String.IsNullOrWhiteSpace s.symbol then
                    raise (JsonException("Blank symbol identity."))
                let lines = { Covered = s.linesCovered; Valid = s.linesValid }
                let branches = { Covered = s.branchesCovered; Valid = s.branchesValid }
                let join =
                    match s.coverageKind with
                    | "Reconciled" -> Reconciled (lines, branches)
                    | "ZeroBranches" -> ZeroBranches lines
                    | "Unknown" -> UnknownCoverage (if isNull s.unknownReason then "" else s.unknownReason)
                    | other -> raise (JsonException("Unsupported coverageKind: " + other))
                match Crap.compute s.cyclomaticComplexity join with
                | MeasuredCrap (score, basis) ->
                    {| symbol = s.symbol; cyclomaticComplexity = s.cyclomaticComplexity; status = "measured"; score = Nullable<decimal>(score); basisOrReason = basis |}
                | UnavailableCrap reason ->
                    {| symbol = s.symbol; cyclomaticComplexity = s.cyclomaticComplexity; status = "unavailable"; score = Nullable<decimal>(); basisOrReason = reason |})

        let mutants =
            packet.mutants
            |> Array.map (fun (m: Candidate) ->
                if isNull (box m) || String.IsNullOrWhiteSpace m.id then
                    raise (JsonException("Blank mutant id."))
                let outcome = parseMutantStatus m.status
                let testExec = Mutants.toTestExecution packet.gauntletBaselinePassed m.passed m.failed outcome
                let advice =
                    { Baseline = Passed packet.gauntletBaselinePassed
                      Candidate = Some testExec
                      SnapshotMatches = packet.gauntletSnapshotMatches
                      RemainingBudget = 0
                      Probe = None }
                    |> Decision.decide
                let action, reason = Decision.describe advice
                {| id = m.id
                   status = m.status
                   providesAssertionKillEvidence = Mutants.providesAssertionKillEvidence advice
                   action = action
                   reason = reason |})

        let payload =
            {| schema = "fsharp-gauntlet-results/0.1"
               provider = "offline"
               architectureViolationCount = violations.Length
               architectureViolations =
                   violations
                   |> List.map (fun v ->
                       {| rule = v.Rule
                          fromProject = v.FromProject
                          toProject = v.ToProject
                          configuration = v.Configuration
                          targetFramework = v.TargetFramework
                          definingFile = v.DefiningFile
                          viaImportedFile = (v.Origin = ImportedBuildFile) |})
               symbols = symbols
               mutants = mutants
               observedAssertionKills = mutants |> Array.filter (fun m -> m.providesAssertionKillEvidence) |> Array.length
               authority = "Advisory gauntlet observations; native FsAssay verify receipts govern release authority." |}
        printfn "%s" (JsonSerializer.Serialize(payload, JsonSerializerOptions(WriteIndented = true)))
        0

[<EntryPoint>]
let main arguments =
    match arguments with
    | [| "describe" |] ->
        runDescribe ()
    | [| "decide"; input |] ->
        try
            runSharedDecide input
        with
        | :? JsonException
        | :? IOException
        | :? UnauthorizedAccessException
        | :? ArgumentException
        | :? InvalidOperationException
        | :? System.Collections.Generic.KeyNotFoundException
        | :? FormatException ->
            eprintfn "Invalid shared decision request JSON."
            65
    | [| "gauntlet"; input |] ->
        try
            runGauntlet input
        with
        | :? JsonException
        | :? IOException
        | :? UnauthorizedAccessException
        | :? ArgumentException
        | :? InvalidOperationException
        | :? System.Collections.Generic.KeyNotFoundException
        | :? FormatException ->
            eprintfn "Invalid gauntlet packet JSON."
            65
    | [| input |] ->
        try
            use stream = File.OpenRead input
            let options = JsonSerializerOptions(UnmappedMemberHandling = Serialization.JsonUnmappedMemberHandling.Disallow)
            let execution = JsonSerializer.Deserialize<Execution>(stream, options)
            if isNull (box execution) || isNull execution.candidates || Array.isEmpty execution.candidates
               || Array.exists (fun (candidate: Candidate) -> isNull (box candidate) || String.IsNullOrWhiteSpace candidate.id) execution.candidates then
                eprintfn "Invalid decision evidence. Supply a nonempty list of identified candidates."
                65
            else
                let decisions = execution.candidates |> Array.map (advise execution)
                printfn "%s" (JsonSerializer.Serialize({| provider = "offline"; decisions = decisions |}))
                0
        with :? JsonException ->
            eprintfn "Invalid decision evidence JSON."
            65
    | _ ->
        eprintfn "Usage: DecisionAssist.Cli <describe|[decide|gauntlet] packet.json>"
        64
