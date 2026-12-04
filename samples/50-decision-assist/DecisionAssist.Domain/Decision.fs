module FsAssay.Playground.DecisionAssist

open System

/// Executed test evidence, deliberately separate from FsAssay authority.
type TestExecution =
    | Passed of count: int
    | Failed of count: int
    | Invalid of reason: string
    | Unavailable of reason: string

type RegisteredProbe =
    { Id: string
      RequirementId: string }

type Observation =
    { Baseline: TestExecution
      Candidate: TestExecution option
      SnapshotMatches: bool
      RemainingBudget: int
      Probe: RegisteredProbe option }

/// Advice cannot construct a verification verdict, invoke a process or waive evidence.
[<RequireQualifiedAccess>]
type Advice =
    | RepairBaseline of reason: string
    | RepairCandidate of reason: string
    | ContextRequired of reason: string
    | BudgetExhausted
    | ProbeRequested of RegisteredProbe
    | SurvivorReview
    | NoInvestigation

[<RequireQualifiedAccess>]
module Decision =
    let decide observation =
        if not observation.SnapshotMatches then
            Advice.ContextRequired "source snapshot changed"
        else
            match observation.Baseline with
            | Failed _ -> Advice.RepairBaseline "original tests failed"
            | Invalid reason -> Advice.RepairBaseline reason
            | Unavailable reason -> Advice.ContextRequired reason
            | Passed count when count <= 0 -> Advice.ContextRequired "baseline contains no tests"
            | Passed _ ->
                match observation.Candidate with
                | None -> Advice.ContextRequired "candidate was not executed"
                | Some (Unavailable reason) -> Advice.ContextRequired reason
                | Some (Invalid reason) -> Advice.RepairCandidate reason
                | Some (Failed count) when count <= 0 -> Advice.ContextRequired "invalid failure count"
                | Some (Failed _) -> Advice.NoInvestigation
                | Some (Passed count) when count <= 0 -> Advice.ContextRequired "candidate contains no tests"
                | Some (Passed _) ->
                    match observation.Probe with
                    | None -> Advice.SurvivorReview
                    | Some _ when observation.RemainingBudget <= 0 -> Advice.BudgetExhausted
                    | Some probe -> Advice.ProbeRequested probe

    let describe = function
        | Advice.RepairBaseline reason -> "RepairBaseline", reason
        | Advice.RepairCandidate reason -> "RepairCandidate", reason
        | Advice.ContextRequired reason -> "ContextRequired", reason
        | Advice.BudgetExhausted -> "BudgetExhausted", "registered probe budget exhausted"
        | Advice.ProbeRequested probe -> "ProbeRequested", probe.Id
        | Advice.SurvivorReview -> "SurvivorReview", "survival does not establish equivalence"
        | Advice.NoInvestigation -> "NoInvestigation", "tests distinguished the candidate"

type CoverageCount =
    { Covered: int
      Valid: int }
    member this.IsValid =
        this.Valid >= 0 && this.Covered >= 0 && this.Covered <= this.Valid
    member this.Fraction =
        if this.Valid > 0 then decimal this.Covered / decimal this.Valid else 0m

type CoverageJoin =
    | Reconciled of lines: CoverageCount * branches: CoverageCount
    | ZeroBranches of lines: CoverageCount
    | UnknownCoverage of reason: string

type CrapObservation =
    | MeasuredCrap of score: decimal * basis: string
    | UnavailableCrap of reason: string

[<RequireQualifiedAccess>]
module Crap =
    [<Literal>]
    let BranchBasis = "reconciled-branch-cobertura/1.0"

    let compute (cyclomaticComplexity: int) (coverage: CoverageJoin) =
        if cyclomaticComplexity < 1 then
            UnavailableCrap "invalid-cyclomatic-complexity"
        else
            match coverage with
            | UnknownCoverage reason ->
                let normalized = if String.IsNullOrWhiteSpace reason then "coverage-unknown" else "coverage-unknown:" + reason
                UnavailableCrap normalized
            | ZeroBranches lines when not lines.IsValid ->
                UnavailableCrap "invalid-line-coverage-bounds"
            | ZeroBranches _ ->
                UnavailableCrap "zero-branch-opportunities"
            | Reconciled (lines, branches) when not lines.IsValid || not branches.IsValid ->
                UnavailableCrap "invalid-coverage-bounds"
            | Reconciled (_, branches) when branches.Valid = 0 ->
                UnavailableCrap "zero-branch-opportunities"
            | Reconciled (_, branches) ->
                let uncovered = 1m - branches.Fraction
                let raw = (decimal (cyclomaticComplexity * cyclomaticComplexity) * uncovered * uncovered * uncovered) + decimal cyclomaticComplexity
                MeasuredCrap (Math.Round(raw, 2, MidpointRounding.AwayFromZero), BranchBasis)

type CloneKind =
    | ExactNormalized
    | StructuralNearMiss

type CloneLocation =
    { Project: string
      File: string
      Symbol: string
      StartLine: int
      EndLine: int }

type CloneCandidate =
    { AlgorithmVersion: string
      Kind: CloneKind
      Left: CloneLocation
      Right: CloneLocation
      Similarity: decimal
      NormalizedSha256: string
      DistinguishingTokens: string list }

[<RequireQualifiedAccess>]
module Clones =
    let rank (candidates: CloneCandidate list) =
        let invalid =
            candidates
            |> List.exists (fun c ->
                String.IsNullOrWhiteSpace c.AlgorithmVersion
                || String.IsNullOrWhiteSpace c.Left.File
                || String.IsNullOrWhiteSpace c.Right.File
                || c.Similarity < 0m
                || c.Similarity > 1m)
        if invalid then
            Error "invalid-clone-candidate"
        else
            candidates
            |> List.sortBy (fun c ->
                (match c.Kind with ExactNormalized -> 0 | StructuralNearMiss -> 1),
                -c.Similarity,
                c.Left.File,
                c.Left.StartLine,
                c.Right.File,
                c.Right.StartLine)
            |> Ok

[<RequireQualifiedAccess>]
type MutantOutcome =
    | Killed
    | Survived
    | NoCoverage
    | InvalidSource
    | TimedOut
    | RunnerError
    | Skipped
    | MissingReport

[<RequireQualifiedAccess>]
module Mutants =
    let toTestExecution (baselinePassed: int) (passed: int) (failed: int) = function
        | _ when baselinePassed <= 0 -> Unavailable "baseline contains no tests"
        | MutantOutcome.Killed when failed > 0 && passed >= 0 && passed + failed = baselinePassed -> Failed failed
        | MutantOutcome.Survived when passed = baselinePassed && failed = 0 -> Passed passed
        | MutantOutcome.NoCoverage when passed >= 0 && failed = 0 -> Unavailable "mutant-not-covered"
        | MutantOutcome.InvalidSource when passed = 0 && failed = 0 -> Invalid "candidate did not compile"
        | MutantOutcome.TimedOut -> Unavailable "mutant-timed-out"
        | MutantOutcome.RunnerError -> Unavailable "mutant-runner-error"
        | MutantOutcome.Skipped -> Unavailable "mutant-skipped"
        | MutantOutcome.MissingReport -> Unavailable "mutant-missing-report"
        | _ -> Unavailable "candidate evidence is inconsistent"

    let providesAssertionKillEvidence = function
        | Advice.NoInvestigation -> true
        | Advice.RepairBaseline _
        | Advice.RepairCandidate _
        | Advice.ContextRequired _
        | Advice.BudgetExhausted
        | Advice.ProbeRequested _
        | Advice.SurvivorReview -> false

type ProjectRole =
    | Core
    | Shell
    | Unclassified

type ReferenceOrigin =
    | DirectProjectFile
    | ImportedBuildFile

type BoundaryEdge =
    { FromProject: string
      FromRole: ProjectRole
      ToProject: string
      ToRole: ProjectRole
      Configuration: string
      TargetFramework: string
      DefiningFile: string
      Origin: ReferenceOrigin }

type BoundaryViolation =
    { Rule: string
      FromProject: string
      ToProject: string
      Configuration: string
      TargetFramework: string
      DefiningFile: string
      Origin: ReferenceOrigin }

[<RequireQualifiedAccess>]
module Boundaries =
    [<Literal>]
    let CoreToShellRule = "CORE-TO-SHELL-FORBIDDEN"
    [<Literal>]
    let CoreToUnclassifiedRule = "CORE-TO-UNCLASSIFIED-FORBIDDEN"

    let evaluate (coreProjects: string list) (shellProjects: string list) (edges: BoundaryEdge list) =
        let coreSet = Set.ofList coreProjects
        let shellSet = Set.ofList shellProjects
        let expectedRole project =
            if coreSet.Contains project then Core
            elif shellSet.Contains project then Shell
            else Unclassified

        let invalid =
            (List.isEmpty coreProjects && List.isEmpty shellProjects)
            || List.exists String.IsNullOrWhiteSpace coreProjects
            || List.exists String.IsNullOrWhiteSpace shellProjects
            || coreSet.Count <> coreProjects.Length
            || shellSet.Count <> shellProjects.Length
            || not (Set.intersect coreSet shellSet |> Set.isEmpty)
            || (edges |> List.exists (fun e ->
                String.IsNullOrWhiteSpace e.FromProject
                || String.IsNullOrWhiteSpace e.ToProject
                || String.IsNullOrWhiteSpace e.Configuration
                || String.IsNullOrWhiteSpace e.TargetFramework
                || String.IsNullOrWhiteSpace e.DefiningFile
                || e.FromRole <> expectedRole e.FromProject
                || e.ToRole <> expectedRole e.ToProject))

        if invalid then
            Error "invalid-boundary-graph"
        else
            edges
            |> List.choose (fun e ->
                match e.FromRole, e.ToRole with
                | Core, Shell ->
                    Some
                        { Rule = CoreToShellRule
                          FromProject = e.FromProject
                          ToProject = e.ToProject
                          Configuration = e.Configuration
                          TargetFramework = e.TargetFramework
                          DefiningFile = e.DefiningFile
                          Origin = e.Origin }
                | Core, Unclassified ->
                    Some
                        { Rule = CoreToUnclassifiedRule
                          FromProject = e.FromProject
                          ToProject = e.ToProject
                          Configuration = e.Configuration
                          TargetFramework = e.TargetFramework
                          DefiningFile = e.DefiningFile
                          Origin = e.Origin }
                | _ -> None)
            |> List.sortBy (fun v -> v.Rule, v.FromProject, v.ToProject, v.Configuration, v.TargetFramework, v.DefiningFile)
            |> Ok

type NativeVerdict =
    | Pass
    | Fail
    | Inconclusive
    | ToolFailure

type ObservedNativeReceipt =
    { Verifier: string
      Verdict: NativeVerdict
      Authoritative: bool
      Dirty: bool
      ActualSha256: string
      SourceIdentity: string
      ProducerIdentity: string
      PolicySha256: string }

type ReceiptInput =
    | MissingReceipt
    | IncompleteReceipt
    | ObservedReceipt of ObservedNativeReceipt

type ExpectedReceiptBinding =
    { SourceSnapshotSha256: string
      EvidenceSnapshotSha256: string
      ExpectedReceiptSha256: string
      ExpectedSourceIdentity: string
      ExpectedProducerIdentity: string
      ExpectedPolicySha256: string }

type BaselineObservation =
    | BaselinePassed of passed: int
    | BaselineFailed
    | BaselineInvalid
    | BaselineMissing

type SharedRegisteredProbe =
    { Id: string
      RequirementId: string
      Module: string }

type SharedMutantObservation =
    { Id: string
      RequirementId: string
      Outcome: MutantOutcome
      Passed: int
      Failed: int }

type SharedRetainedMutant =
    { Id: string
      RequirementId: string
      Outcome: MutantOutcome
      Passed: int
      Failed: int
      ValidatedAssertionKill: bool }

type VerifiedNativeReceipt =
    { Verifier: string
      Verdict: NativeVerdict
      Authoritative: bool
      ReceiptSha256: string
      SourceIdentity: string
      ProducerIdentity: string
      PolicySha256: string }

[<RequireQualifiedAccess>]
type SharedDecisionAction =
    | RunRegisteredProbe
    | ReviewSurvivor
    | NoInvestigation
    | RepairBaseline
    | RepairCandidate
    | BudgetExhausted
    | ContextRequired

type SharedActionContract =
    { Action: SharedDecisionAction
      ReasonCodes: string list
      RequiredEvidence: string list }

type SharedDescribeDocument =
    { SchemaVersion: string
      Adapter: string
      Language: string
      NativeVerifier: string
      SupportedRequestVersions: string list
      SupportedResponseVersions: string list
      NativeVerdicts: NativeVerdict list
      Actions: SharedActionContract list
      Authority: string }

type SharedDecisionEvaluation =
    { SchemaVersion: string
      SourceSnapshotSha256: string
      Action: SharedDecisionAction
      ReasonCode: string
      Reason: string
      SelectedProbe: RegisteredProbe option
      NativeReceipt: VerifiedNativeReceipt option
      ObservedAssertionKills: int
      SurvivingMutantCount: int
      RetainedMutants: SharedRetainedMutant list
      Authority: string }

[<RequireQualifiedAccess>]
module SharedDecision =
    [<Literal>]
    let DescribeSchemaVersion = "assay-decision-describe/1.0"
    [<Literal>]
    let RequestSchemaVersion = "assay-decision-request/1.0"
    [<Literal>]
    let ResponseSchemaVersion = "assay-decision-response/1.0"
    [<Literal>]
    let AuthorityStatement = "Advisory only; native CSharpAssay and FSharpAssay verify receipts govern release authority."

    let isSha256 (value: string) =
        not (isNull value)
        && value.Length = 64
        && (value |> Seq.forall Char.IsAsciiHexDigit)

    let verdictName = function
        | Pass -> "Pass"
        | Fail -> "Fail"
        | Inconclusive -> "Inconclusive"
        | ToolFailure -> "ToolFailure"

    let actionName = function
        | SharedDecisionAction.RunRegisteredProbe -> "RunRegisteredProbe"
        | SharedDecisionAction.ReviewSurvivor -> "ReviewSurvivor"
        | SharedDecisionAction.NoInvestigation -> "NoInvestigation"
        | SharedDecisionAction.RepairBaseline -> "RepairBaseline"
        | SharedDecisionAction.RepairCandidate -> "RepairCandidate"
        | SharedDecisionAction.BudgetExhausted -> "BudgetExhausted"
        | SharedDecisionAction.ContextRequired -> "ContextRequired"

    let mutantOutcomeName = function
        | MutantOutcome.Killed -> "Killed"
        | MutantOutcome.Survived -> "Survived"
        | MutantOutcome.NoCoverage -> "NoCoverage"
        | MutantOutcome.InvalidSource -> "InvalidMutant"
        | MutantOutcome.TimedOut -> "TimedOut"
        | MutantOutcome.RunnerError -> "RunnerError"
        | MutantOutcome.Skipped -> "Skipped"
        | MutantOutcome.MissingReport -> "MissingReport"

    let describe (adapter: string) (language: string) (nativeVerifier: string) : SharedDescribeDocument =
        { SchemaVersion = DescribeSchemaVersion
          Adapter = adapter
          Language = language
          NativeVerifier = nativeVerifier
          SupportedRequestVersions = [ RequestSchemaVersion ]
          SupportedResponseVersions = [ ResponseSchemaVersion ]
          NativeVerdicts = [ Pass; Fail; Inconclusive; ToolFailure ]
          Actions =
              [ { Action = SharedDecisionAction.RunRegisteredProbe
                  ReasonCodes = [ "registered-probe-selected" ]
                  RequiredEvidence =
                      [ "sourceSnapshotSha256"
                        "verifiedNativeReceipt"
                        "baselineExecutionPassed"
                        "failedRequirementObservation"
                        "matchingRegisteredProbe"
                        "positiveProbeBudget" ] }
                { Action = SharedDecisionAction.ReviewSurvivor
                  ReasonCodes = [ "surviving-mutant-review-required" ]
                  RequiredEvidence =
                      [ "sourceSnapshotSha256"
                        "verifiedNativeReceipt"
                        "baselineExecutionPassed"
                        "completeMutationObservationWithSurvivor" ] }
                { Action = SharedDecisionAction.NoInvestigation
                  ReasonCodes = [ "validated-assertion-kill"; "all-required-evidence-passed" ]
                  RequiredEvidence =
                      [ "sourceSnapshotSha256"
                        "verifiedNativeReceipt"
                        "baselineExecutionPassed" ] }
                { Action = SharedDecisionAction.RepairBaseline
                  ReasonCodes = [ "baseline-failed"; "baseline-invalid" ]
                  RequiredEvidence =
                      [ "sourceSnapshotSha256"
                        "verifiedNativeReceipt"
                        "baselineExecutionObservation" ] }
                { Action = SharedDecisionAction.RepairCandidate
                  ReasonCodes = [ "native-verification-failed"; "candidate-compile-invalid" ]
                  RequiredEvidence =
                      [ "sourceSnapshotSha256"
                        "verifiedNativeReceipt"
                        "baselineExecutionPassed" ] }
                { Action = SharedDecisionAction.BudgetExhausted
                  ReasonCodes = [ "probe-budget-exhausted" ]
                  RequiredEvidence =
                      [ "sourceSnapshotSha256"
                        "verifiedNativeReceipt"
                        "baselineExecutionPassed"
                        "zeroRemainingProbeBudget" ] }
                { Action = SharedDecisionAction.ContextRequired
                  ReasonCodes =
                      [ "missing-required-evidence"
                        "stale-source-snapshot"
                        "receipt-digest-mismatch"
                        "receipt-source-identity-mismatch"
                        "receipt-producer-identity-mismatch"
                        "receipt-policy-identity-mismatch"
                        "native-receipt-non-authoritative"
                        "native-receipt-inconclusive"
                        "native-receipt-tool-failure"
                        "inconsistent-test-or-mutation-evidence"
                        "unregistered-probe-or-requirement" ]
                  RequiredEvidence =
                      [ "freshSourceSnapshotSha256"
                        "matchingNativeReceiptDigestAndIdentities"
                        "completeBaselineAndCandidateTestCounts" ] } ]
          Authority = AuthorityStatement }

    let private build snapshot action code reason probe receipt kills survivors retained =
        { SchemaVersion = ResponseSchemaVersion
          SourceSnapshotSha256 = snapshot
          Action = action
          ReasonCode = code
          Reason = reason
          SelectedProbe = probe
          NativeReceipt = receipt
          ObservedAssertionKills = kills
          SurvivingMutantCount = survivors
          RetainedMutants = retained
          Authority = AuthorityStatement }

    let private context snapshot code reason receipt retained =
        build snapshot SharedDecisionAction.ContextRequired code reason None receipt 0 0 retained

    let decide
        (binding: ExpectedReceiptBinding)
        (receiptInput: ReceiptInput)
        (baseline: BaselineObservation)
        (remainingProbeBudget: int)
        (failedRequirementId: string option)
        (registeredProbes: SharedRegisteredProbe list)
        (mutants: SharedMutantObservation list)
        : SharedDecisionEvaluation =
        if not (isSha256 binding.SourceSnapshotSha256) then
            context binding.SourceSnapshotSha256 "missing-required-evidence" "Source snapshot SHA-256 identity is missing or malformed." None []
        elif not (isSha256 binding.EvidenceSnapshotSha256) then
            context binding.SourceSnapshotSha256 "missing-required-evidence" "Evidence snapshot SHA-256 identity is missing or malformed." None []
        elif binding.EvidenceSnapshotSha256 <> binding.SourceSnapshotSha256 then
            context binding.SourceSnapshotSha256 "stale-source-snapshot" "Evidence snapshot SHA-256 does not match the current source snapshot." None []
        elif String.IsNullOrWhiteSpace binding.ExpectedSourceIdentity
             || String.IsNullOrWhiteSpace binding.ExpectedProducerIdentity
             || not (isSha256 binding.ExpectedPolicySha256)
             || not (isSha256 binding.ExpectedReceiptSha256) then
            context binding.SourceSnapshotSha256 "missing-required-evidence" "Expected receipt digest, source, producer, and policy identities are required." None []
        else
            match receiptInput with
            | MissingReceipt ->
                context binding.SourceSnapshotSha256 "missing-required-evidence" "Native verification receipt is missing or unreadable." None []
            | IncompleteReceipt ->
                context binding.SourceSnapshotSha256 "missing-required-evidence" "Native verification receipt is incomplete or missing required fields." None []
            | ObservedReceipt obs ->
                if not (String.Equals(obs.ActualSha256, binding.ExpectedReceiptSha256, StringComparison.OrdinalIgnoreCase)) then
                    context binding.SourceSnapshotSha256 "receipt-digest-mismatch" "Native receipt SHA-256 digest does not match expected receipt digest." None []
                elif obs.Dirty || not (String.Equals(obs.SourceIdentity, binding.ExpectedSourceIdentity, StringComparison.Ordinal)) then
                    context binding.SourceSnapshotSha256 "receipt-source-identity-mismatch" "Native receipt source identity does not match expected clean source identity." None []
                elif not (String.Equals(obs.ProducerIdentity, binding.ExpectedProducerIdentity, StringComparison.Ordinal)) then
                    context binding.SourceSnapshotSha256 "receipt-producer-identity-mismatch" "Native receipt producer identity does not match expected producer." None []
                elif not (String.Equals(obs.PolicySha256, binding.ExpectedPolicySha256, StringComparison.OrdinalIgnoreCase)) then
                    context binding.SourceSnapshotSha256 "receipt-policy-identity-mismatch" "Native receipt policy SHA-256 does not match expected policy identity." None []
                else
                    let carried =
                        Some
                            { Verifier = obs.Verifier
                              Verdict = obs.Verdict
                              Authoritative = obs.Authoritative
                              ReceiptSha256 = obs.ActualSha256
                              SourceIdentity = obs.SourceIdentity
                              ProducerIdentity = obs.ProducerIdentity
                              PolicySha256 = obs.PolicySha256 }
                    match obs.Verdict, obs.Authoritative with
                    | ToolFailure, _ ->
                        context binding.SourceSnapshotSha256 "native-receipt-tool-failure" "Native verifier reported ToolFailure; repair tool execution before inference." carried []
                    | Inconclusive, _ ->
                        context binding.SourceSnapshotSha256 "native-receipt-inconclusive" "Native verifier reported Inconclusive; supply missing verification evidence." carried []
                    | Fail, true ->
                        build binding.SourceSnapshotSha256 SharedDecisionAction.RepairCandidate "native-verification-failed" "Authoritative native verifier reported Fail; repair blocking findings." None carried 0 0 []
                    | Fail, false ->
                        context binding.SourceSnapshotSha256 "native-receipt-non-authoritative" "Native verifier reported Fail with non-authoritative evidence; resolve missing observations and blockers." carried []
                    | Pass, false ->
                        context binding.SourceSnapshotSha256 "native-receipt-non-authoritative" "Provisional non-authoritative Pass cannot ground decision inference." carried []
                    | Pass, true ->
                        match baseline with
                        | BaselineMissing ->
                            context binding.SourceSnapshotSha256 "missing-required-evidence" "Baseline test execution observation is missing." carried []
                        | BaselineFailed ->
                            let adv = Decision.decide { Baseline = Failed 1; Candidate = None; SnapshotMatches = true; RemainingBudget = remainingProbeBudget; Probe = None }
                            let _, msg = Decision.describe adv
                            build binding.SourceSnapshotSha256 SharedDecisionAction.RepairBaseline "baseline-failed" msg None carried 0 0 []
                        | BaselineInvalid ->
                            let adv = Decision.decide { Baseline = Invalid "baseline did not compile"; Candidate = None; SnapshotMatches = true; RemainingBudget = remainingProbeBudget; Probe = None }
                            let _, msg = Decision.describe adv
                            build binding.SourceSnapshotSha256 SharedDecisionAction.RepairBaseline "baseline-invalid" msg None carried 0 0 []
                        | BaselinePassed baselineCount when baselineCount <= 0 ->
                            context binding.SourceSnapshotSha256 "missing-required-evidence" "Baseline passed test count must be positive." carried []
                        | BaselinePassed baselineCount ->
                            let evaluatedMutants =
                                mutants
                                |> List.map (fun m ->
                                    let exec = Mutants.toTestExecution baselineCount m.Passed m.Failed m.Outcome
                                    let adv =
                                        Decision.decide
                                            { Baseline = Passed baselineCount
                                              Candidate = Some exec
                                              SnapshotMatches = true
                                              RemainingBudget = remainingProbeBudget
                                              Probe = None }
                                    let isKill = Mutants.providesAssertionKillEvidence adv
                                    adv,
                                    { Id = m.Id
                                      RequirementId = m.RequirementId
                                      Outcome = m.Outcome
                                      Passed = m.Passed
                                      Failed = m.Failed
                                      ValidatedAssertionKill = isKill })
                            let retained = evaluatedMutants |> List.map snd
                            let validatedKills = retained |> List.filter (fun r -> r.ValidatedAssertionKill) |> List.length
                            let survivors =
                                retained
                                |> List.filter (fun r -> r.Outcome = MutantOutcome.Survived && r.Passed = baselineCount && r.Failed = 0)
                                |> List.length
                            let hasInconsistent =
                                evaluatedMutants |> List.exists (fun (adv, _) -> match adv with Advice.ContextRequired _ -> true | _ -> false)
                            let hasCompileInvalid =
                                evaluatedMutants |> List.exists (fun (adv, _) -> match adv with Advice.RepairCandidate _ -> true | _ -> false)

                            if hasInconsistent then
                                build binding.SourceSnapshotSha256 SharedDecisionAction.ContextRequired "inconsistent-test-or-mutation-evidence" "Mutant status and executed test counts are inconsistent, incomplete, or timed out." None carried validatedKills survivors retained
                            elif hasCompileInvalid then
                                build binding.SourceSnapshotSha256 SharedDecisionAction.RepairCandidate "candidate-compile-invalid" "Candidate mutation did not compile." None carried validatedKills survivors retained
                            else
                                match failedRequirementId with
                                | Some reqId when not (String.IsNullOrWhiteSpace reqId) ->
                                    let matching =
                                        registeredProbes
                                        |> List.filter (fun p -> p.RequirementId = reqId && not (String.IsNullOrWhiteSpace p.Id) && not (String.IsNullOrWhiteSpace p.Module))
                                        |> List.sortBy (fun p -> p.Id)
                                    match matching with
                                    | [] ->
                                        build binding.SourceSnapshotSha256 SharedDecisionAction.ContextRequired "unregistered-probe-or-requirement" ("No registered probe matches failed requirement " + reqId + ".") None carried validatedKills survivors retained
                                    | firstProbe :: _ ->
                                        let domainProbe = { Id = firstProbe.Id; RequirementId = firstProbe.RequirementId }
                                        let adv =
                                            Decision.decide
                                                { Baseline = Passed baselineCount
                                                  Candidate = Some (Passed baselineCount)
                                                  SnapshotMatches = true
                                                  RemainingBudget = remainingProbeBudget
                                                  Probe = Some domainProbe }
                                        match adv with
                                        | Advice.ProbeRequested chosen ->
                                            build binding.SourceSnapshotSha256 SharedDecisionAction.RunRegisteredProbe "registered-probe-selected" ("Investigate the observed failure in " + firstProbe.Module) (Some chosen) carried validatedKills survivors retained
                                        | Advice.BudgetExhausted ->
                                            build binding.SourceSnapshotSha256 SharedDecisionAction.BudgetExhausted "probe-budget-exhausted" "Registered investigation probe budget exhausted." None carried validatedKills survivors retained
                                        | _ ->
                                            context binding.SourceSnapshotSha256 "missing-required-evidence" "Unable to resolve registered probe." carried retained
                                | _ ->
                                    if survivors > 0 then
                                        let adv =
                                            Decision.decide
                                                { Baseline = Passed baselineCount
                                                  Candidate = Some (Passed baselineCount)
                                                  SnapshotMatches = true
                                                  RemainingBudget = remainingProbeBudget
                                                  Probe = None }
                                        let _, msg = Decision.describe adv
                                        build binding.SourceSnapshotSha256 SharedDecisionAction.ReviewSurvivor "surviving-mutant-review-required" msg None carried validatedKills survivors retained
                                    elif validatedKills > 0 then
                                        build binding.SourceSnapshotSha256 SharedDecisionAction.NoInvestigation "validated-assertion-kill" "Validated assertion failure distinguished the candidate against the matching baseline." None carried validatedKills survivors retained
                                    else
                                        build binding.SourceSnapshotSha256 SharedDecisionAction.NoInvestigation "all-required-evidence-passed" "All required authoritative and behavioral observations passed." None carried validatedKills survivors retained
