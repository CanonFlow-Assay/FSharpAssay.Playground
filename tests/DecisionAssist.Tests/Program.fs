module Playground.DecisionAssist.Tests

open Expecto
open FsAssay.Playground.DecisionAssist

let probe = { Id = "quantity-boundary"; RequirementId = "QTY" }
let valid = { Baseline = Passed 6; Candidate = Some (Passed 6); SnapshotMatches = true; RemainingBudget = 3; Probe = Some probe }

let loc file sym line =
    { Project = "Wallet.Domain"
      File = file
      Symbol = sym
      StartLine = line
      EndLine = line + 5 }

let sampleClone kind sim tokens =
    { AlgorithmVersion = "fs-fcs-norm/1.0"
      Kind = kind
      Left = loc "Domain.fs" "fnA" 10
      Right = loc "Domain.fs" "fnB" 30
      Similarity = sim
      NormalizedSha256 = String.replicate 64 "a"
      DistinguishingTokens = tokens }

let validEdge =
    { FromProject = "Shell/Shell.fsproj"
      FromRole = Shell
      ToProject = "Core/Core.fsproj"
      ToRole = Core
      Configuration = "Release"
      TargetFramework = "net11.0"
      DefiningFile = "Shell/Shell.fsproj"
      Origin = DirectProjectFile }

let cases = [
    "survivor requests only registered probe", Decision.decide valid = Advice.ProbeRequested probe
    "killed mutation needs no investigation", Decision.decide { valid with Candidate = Some (Failed 1) } = Advice.NoInvestigation
    "failed baseline cannot request probe", match Decision.decide { valid with Baseline = Failed 1 } with Advice.RepairBaseline _ -> true | _ -> false
    "invalid baseline cannot request probe", match Decision.decide { valid with Baseline = Invalid "compile" } with Advice.RepairBaseline _ -> true | _ -> false
    "missing baseline needs context", match Decision.decide { valid with Baseline = Unavailable "missing" } with Advice.ContextRequired _ -> true | _ -> false
    "empty baseline needs context", match Decision.decide { valid with Baseline = Passed 0 } with Advice.ContextRequired _ -> true | _ -> false
    "zero failed count is invalid", match Decision.decide { valid with Candidate = Some (Failed 0) } with Advice.ContextRequired _ -> true | _ -> false
    "negative failed count is invalid", match Decision.decide { valid with Candidate = Some (Failed -1) } with Advice.ContextRequired _ -> true | _ -> false
    "missing candidate needs context", match Decision.decide { valid with Candidate = None } with Advice.ContextRequired _ -> true | _ -> false
    "interrupted candidate needs context", match Decision.decide { valid with Candidate = Some (Unavailable "timeout") } with Advice.ContextRequired _ -> true | _ -> false
    "invalid candidate is not killed", match Decision.decide { valid with Candidate = Some (Invalid "compile") } with Advice.RepairCandidate _ -> true | _ -> false
    "empty candidate needs context", match Decision.decide { valid with Candidate = Some (Passed 0) } with Advice.ContextRequired _ -> true | _ -> false
    "survival is not equivalence", Decision.decide { valid with Probe = None } = Advice.SurvivorReview
    "budget exhaustion stops probe", Decision.decide { valid with RemainingBudget = 0 } = Advice.BudgetExhausted
    "negative budget stops probe", Decision.decide { valid with RemainingBudget = -1 } = Advice.BudgetExhausted
    "stale snapshot stops probe", match Decision.decide { valid with SnapshotMatches = false } with Advice.ContextRequired _ -> true | _ -> false
    "stale killed result still needs context", match Decision.decide { valid with SnapshotMatches = false; Candidate = Some (Failed 1) } with Advice.ContextRequired _ -> true | _ -> false
    "CRAP CC=4 at 0% branch coverage equals 20.00", Crap.compute 4 (Reconciled ({ Covered = 4; Valid = 4 }, { Covered = 0; Valid = 4 })) = MeasuredCrap (20.00m, Crap.BranchBasis)
    "CRAP CC=4 at 50% branch coverage equals 6.00", Crap.compute 4 (Reconciled ({ Covered = 4; Valid = 4 }, { Covered = 2; Valid = 4 })) = MeasuredCrap (6.00m, Crap.BranchBasis)
    "CRAP CC=4 at 100% branch coverage equals 4.00", Crap.compute 4 (Reconciled ({ Covered = 4; Valid = 4 }, { Covered = 4; Valid = 4 })) = MeasuredCrap (4.00m, Crap.BranchBasis)
    "CRAP leaves zero-branch symbol unavailable", Crap.compute 3 (ZeroBranches { Covered = 5; Valid = 5 }) = UnavailableCrap "zero-branch-opportunities"
    "CRAP leaves unknown coverage unavailable with reason", Crap.compute 3 (UnknownCoverage "ce-lowering") = UnavailableCrap "coverage-unknown:ce-lowering"
    "CRAP rejects invalid complexity or coverage bounds",
        (Crap.compute 0 (Reconciled ({ Covered = 1; Valid = 1 }, { Covered = 1; Valid = 1 })) = UnavailableCrap "invalid-cyclomatic-complexity")
        && (Crap.compute 2 (Reconciled ({ Covered = 1; Valid = 1 }, { Covered = 3; Valid = 2 })) = UnavailableCrap "invalid-coverage-bounds")
    "Clones rank exact normalized matches ahead of near-misses",
        match Clones.rank [ sampleClone StructuralNearMiss 0.94m [ ">=" ]; sampleClone ExactNormalized 1.00m [] ] with
        | Ok [ first; second ] -> first.Kind = ExactNormalized && second.Kind = StructuralNearMiss
        | _ -> false
    "Clones reject out-of-range similarity or blank file",
        (Clones.rank [ sampleClone ExactNormalized 1.05m [] ] = Error "invalid-clone-candidate")
        && (Clones.rank [ { sampleClone ExactNormalized 1.00m [] with Left = loc "" "fn" 1 } ] = Error "invalid-clone-candidate")
    "Only validated NoInvestigation advice provides assertion-kill evidence",
        (let validKillAdvice = Decision.decide { valid with Candidate = Some (Mutants.toTestExecution 6 5 1 MutantOutcome.Killed) }
         let zeroFailureKillAdvice = Decision.decide { valid with Baseline = Passed 106; Candidate = Some (Mutants.toTestExecution 106 106 0 MutantOutcome.Killed) }
         let partialKillAdvice = Decision.decide { valid with Baseline = Passed 106; Candidate = Some (Mutants.toTestExecution 106 10 1 MutantOutcome.Killed) }
         let staleKillAdvice = Decision.decide { valid with SnapshotMatches = false; Candidate = Some (Mutants.toTestExecution 6 5 1 MutantOutcome.Killed) }
         let timeoutAdvice = Decision.decide { valid with Candidate = Some (Mutants.toTestExecution 6 0 0 MutantOutcome.TimedOut) }
         let noCovAdvice = Decision.decide { valid with Candidate = Some (Mutants.toTestExecution 6 6 0 MutantOutcome.NoCoverage) }
         validKillAdvice = Advice.NoInvestigation
         && Mutants.providesAssertionKillEvidence validKillAdvice
         && (match zeroFailureKillAdvice with Advice.ContextRequired _ -> true | _ -> false)
         && not (Mutants.providesAssertionKillEvidence zeroFailureKillAdvice)
         && (match partialKillAdvice with Advice.ContextRequired _ -> true | _ -> false)
         && not (Mutants.providesAssertionKillEvidence partialKillAdvice)
         && (match staleKillAdvice with Advice.ContextRequired _ -> true | _ -> false)
         && not (Mutants.providesAssertionKillEvidence staleKillAdvice)
         && not (Mutants.providesAssertionKillEvidence timeoutAdvice)
         && not (Mutants.providesAssertionKillEvidence noCovAdvice))
    "TimedOut and NoCoverage mutants route to ContextRequired rather than NoInvestigation",
        (match Decision.decide { valid with Candidate = Some (Mutants.toTestExecution 6 6 0 MutantOutcome.TimedOut) } with Advice.ContextRequired _ -> true | _ -> false)
        && (match Decision.decide { valid with Candidate = Some (Mutants.toTestExecution 6 6 0 MutantOutcome.NoCoverage) } with Advice.ContextRequired _ -> true | _ -> false)
    "Boundaries allow Shell to Core edges",
        Boundaries.evaluate [ "Core/Core.fsproj" ] [ "Shell/Shell.fsproj" ] [ validEdge ] = Ok []
    "Boundaries flag imported Core to Shell and Core to Unclassified edges",
        (let importedCoreToShell =
            { FromProject = "Core/Core.fsproj"
              FromRole = Core
              ToProject = "Shell/Shell.fsproj"
              ToRole = Shell
              Configuration = "Release"
              TargetFramework = "net11.0"
              DefiningFile = "Core/Directory.Build.targets"
              Origin = ImportedBuildFile }
         let coreToUnclassified =
            { FromProject = "Core/Core.fsproj"
              FromRole = Core
              ToProject = "External/Tool.fsproj"
              ToRole = Unclassified
              Configuration = "Release"
              TargetFramework = "net11.0"
              DefiningFile = "Core/Core.fsproj"
              Origin = DirectProjectFile }
         match Boundaries.evaluate [ "Core/Core.fsproj" ] [ "Shell/Shell.fsproj" ] [ importedCoreToShell; coreToUnclassified ] with
         | Ok [ v1; v2 ] ->
            v1.Rule = Boundaries.CoreToShellRule && v1.Origin = ImportedBuildFile && v2.Rule = Boundaries.CoreToUnclassifiedRule
         | _ -> false)
    "Boundaries reject overlapping core and shell declarations",
        Boundaries.evaluate [ "Shared.fsproj" ] [ "Shared.fsproj" ] [] = Error "invalid-boundary-graph"
    "Boundaries reject mismatched role annotations on edges",
        Boundaries.evaluate [ "Core/Core.fsproj" ] [ "Shell/Shell.fsproj" ] [ { validEdge with FromRole = Core } ] = Error "invalid-boundary-graph"
    "SharedDecision.describe declares versioned schemas, 4 native verdicts, and 7 actions",
        (let doc = SharedDecision.describe "DecisionAssist.Cli" "fsharp" "FSharpAssay"
         doc.SchemaVersion = "assay-decision-describe/1.0"
         && doc.SupportedRequestVersions = [ "assay-decision-request/1.0" ]
         && doc.SupportedResponseVersions = [ "assay-decision-response/1.0" ]
         && doc.NativeVerdicts.Length = 4
         && doc.Actions.Length = 7)
    "SharedDecision.decide selects registered probe with probeId, requirementId, and carried receipt",
        (let snap = String.replicate 64 "a"
         let recSha = String.replicate 64 "b"
         let polSha = String.replicate 64 "c"
         let binding =
            { SourceSnapshotSha256 = snap
              EvidenceSnapshotSha256 = snap
              ExpectedReceiptSha256 = recSha
              ExpectedSourceIdentity = "1cae447bc81b8bb9ee3fa503a1ff1337d4c308a4"
              ExpectedProducerIdentity = "FsAssay/1.0.4:43.13.404.0"
              ExpectedPolicySha256 = polSha }
         let receipt =
            ObservedReceipt
                { Verifier = "FSharpAssay"
                  Verdict = Pass
                  Authoritative = true
                  Dirty = false
                  ActualSha256 = recSha
                  SourceIdentity = "1cae447bc81b8bb9ee3fa503a1ff1337d4c308a4"
                  ProducerIdentity = "FsAssay/1.0.4:43.13.404.0"
                  PolicySha256 = polSha }
         let res =
            SharedDecision.decide
                binding
                receipt
                (BaselinePassed 106)
                2
                (Some "WALLET-LIMIT-001")
                [ { SharedRegisteredProbe.Id = "wallet-limit-boundary-probe"; RequirementId = "WALLET-LIMIT-001"; Module = "ParityAssay" } ]
                []
         res.Action = SharedDecisionAction.RunRegisteredProbe
         && res.ReasonCode = "registered-probe-selected"
         && res.SelectedProbe = Some { Id = "wallet-limit-boundary-probe"; RequirementId = "WALLET-LIMIT-001" }
         && res.NativeReceipt.IsSome)
    "SharedDecision.decide withholds nativeReceipt on digest, source, producer, policy, or dirty mismatch and resolves on fresh revisit",
        (let snap = String.replicate 64 "a"
         let recSha = String.replicate 64 "b"
         let polSha = String.replicate 64 "c"
         let binding =
            { SourceSnapshotSha256 = snap
              EvidenceSnapshotSha256 = snap
              ExpectedReceiptSha256 = recSha
              ExpectedSourceIdentity = "clean-commit"
              ExpectedProducerIdentity = "FsAssay/1.0.4:43.13.404.0"
              ExpectedPolicySha256 = polSha }
         let cleanObs =
            { Verifier = "FSharpAssay"
              Verdict = Pass
              Authoritative = true
              Dirty = false
              ActualSha256 = recSha
              SourceIdentity = "clean-commit"
              ProducerIdentity = "FsAssay/1.0.4:43.13.404.0"
              PolicySha256 = polSha }
         let badDigest = SharedDecision.decide binding (ObservedReceipt { cleanObs with ActualSha256 = String.replicate 64 "9" }) (BaselinePassed 106) 1 None [] []
         let badSource = SharedDecision.decide binding (ObservedReceipt { cleanObs with SourceIdentity = "stale-commit" }) (BaselinePassed 106) 1 None [] []
         let dirtySource = SharedDecision.decide binding (ObservedReceipt { cleanObs with Dirty = true }) (BaselinePassed 106) 1 None [] []
         let badProducer = SharedDecision.decide binding (ObservedReceipt { cleanObs with ProducerIdentity = "FsAssay/0.0.0:bad" }) (BaselinePassed 106) 1 None [] []
         let badPolicy = SharedDecision.decide binding (ObservedReceipt { cleanObs with PolicySha256 = String.replicate 64 "8" }) (BaselinePassed 106) 1 None [] []
         let missing = SharedDecision.decide binding MissingReceipt (BaselinePassed 106) 1 None [] []
         let incomplete = SharedDecision.decide binding IncompleteReceipt (BaselinePassed 106) 1 None [] []
         let revisited = SharedDecision.decide binding (ObservedReceipt cleanObs) (BaselinePassed 106) 1 None [] []
         badDigest.ReasonCode = "receipt-digest-mismatch" && badDigest.NativeReceipt.IsNone
         && badSource.ReasonCode = "receipt-source-identity-mismatch" && badSource.NativeReceipt.IsNone
         && dirtySource.ReasonCode = "receipt-source-identity-mismatch" && dirtySource.NativeReceipt.IsNone
         && badProducer.ReasonCode = "receipt-producer-identity-mismatch" && badProducer.NativeReceipt.IsNone
         && badPolicy.ReasonCode = "receipt-policy-identity-mismatch" && badPolicy.NativeReceipt.IsNone
         && missing.ReasonCode = "missing-required-evidence" && missing.NativeReceipt.IsNone
         && incomplete.Action = SharedDecisionAction.ContextRequired && incomplete.ReasonCode = "missing-required-evidence" && incomplete.NativeReceipt.IsNone
         && revisited.Action = SharedDecisionAction.NoInvestigation && revisited.NativeReceipt.IsSome)
    "SharedDecision.decide enforces non-authoritative Pass/Fail, Inconclusive, and ToolFailure precedence",
        (let snap = String.replicate 64 "a"
         let recSha = String.replicate 64 "b"
         let polSha = String.replicate 64 "c"
         let binding =
            { SourceSnapshotSha256 = snap
              EvidenceSnapshotSha256 = snap
              ExpectedReceiptSha256 = recSha
              ExpectedSourceIdentity = "clean-commit"
              ExpectedProducerIdentity = "FsAssay/1.0.4:43.13.404.0"
              ExpectedPolicySha256 = polSha }
         let mk v auth =
            ObservedReceipt
                { Verifier = "FSharpAssay"
                  Verdict = v
                  Authoritative = auth
                  Dirty = false
                  ActualSha256 = recSha
                  SourceIdentity = "clean-commit"
                  ProducerIdentity = "FsAssay/1.0.4:43.13.404.0"
                  PolicySha256 = polSha }
         let provPass = SharedDecision.decide binding (mk Pass false) (BaselinePassed 106) 1 None [] []
         let authFail = SharedDecision.decide binding (mk Fail true) (BaselinePassed 106) 1 None [] []
         let inc = SharedDecision.decide binding (mk Inconclusive false) (BaselinePassed 106) 1 None [] []
         let tf = SharedDecision.decide binding (mk ToolFailure false) (BaselinePassed 106) 1 None [] []
         provPass.Action = SharedDecisionAction.ContextRequired && provPass.ReasonCode = "native-receipt-non-authoritative"
         && authFail.Action = SharedDecisionAction.RepairCandidate && authFail.ReasonCode = "native-verification-failed"
         && inc.Action = SharedDecisionAction.ContextRequired && inc.ReasonCode = "native-receipt-inconclusive"
         && tf.Action = SharedDecisionAction.ContextRequired && tf.ReasonCode = "native-receipt-tool-failure")
    "SharedDecision.decide rejects zero-failure and partial kills with 0 observedAssertionKills and counts valid kills",
        (let snap = String.replicate 64 "a"
         let recSha = String.replicate 64 "b"
         let polSha = String.replicate 64 "c"
         let binding =
            { SourceSnapshotSha256 = snap
              EvidenceSnapshotSha256 = snap
              ExpectedReceiptSha256 = recSha
              ExpectedSourceIdentity = "clean-commit"
              ExpectedProducerIdentity = "FsAssay/1.0.4:43.13.404.0"
              ExpectedPolicySha256 = polSha }
         let receipt =
            ObservedReceipt
                { Verifier = "FSharpAssay"
                  Verdict = Pass
                  Authoritative = true
                  Dirty = false
                  ActualSha256 = recSha
                  SourceIdentity = "clean-commit"
                  ProducerIdentity = "FsAssay/1.0.4:43.13.404.0"
                  PolicySha256 = polSha }
         let z = SharedDecision.decide binding receipt (BaselinePassed 106) 1 None [] [ { Id = "m0"; RequirementId = "WALLET-LIMIT-001"; Outcome = MutantOutcome.Killed; Passed = 106; Failed = 0 } ]
         let p = SharedDecision.decide binding receipt (BaselinePassed 106) 1 None [] [ { Id = "mp"; RequirementId = "WALLET-LIMIT-001"; Outcome = MutantOutcome.Killed; Passed = 10; Failed = 1 } ]
         let k = SharedDecision.decide binding receipt (BaselinePassed 106) 1 None [] [ { Id = "mk"; RequirementId = "WALLET-LIMIT-001"; Outcome = MutantOutcome.Killed; Passed = 105; Failed = 1 } ]
         z.Action = SharedDecisionAction.ContextRequired && z.ObservedAssertionKills = 0
         && p.Action = SharedDecisionAction.ContextRequired && p.ObservedAssertionKills = 0
         && k.Action = SharedDecisionAction.NoInvestigation && k.ReasonCode = "validated-assertion-kill" && k.ObservedAssertionKills = 1)
    "SharedDecision.decide routes WALLET-MAX-CAP-004 survivor to ReviewSurvivor with retained observation",
        (let snap = String.replicate 64 "a"
         let recSha = String.replicate 64 "b"
         let polSha = String.replicate 64 "c"
         let binding =
            { SourceSnapshotSha256 = snap
              EvidenceSnapshotSha256 = snap
              ExpectedReceiptSha256 = recSha
              ExpectedSourceIdentity = "clean-commit"
              ExpectedProducerIdentity = "FsAssay/1.0.4:43.13.404.0"
              ExpectedPolicySha256 = polSha }
         let receipt =
            ObservedReceipt
                { Verifier = "FSharpAssay"
                  Verdict = Pass
                  Authoritative = true
                  Dirty = false
                  ActualSha256 = recSha
                  SourceIdentity = "clean-commit"
                  ProducerIdentity = "FsAssay/1.0.4:43.13.404.0"
                  PolicySha256 = polSha }
         let s = SharedDecision.decide binding receipt (BaselinePassed 106) 1 None [] [ { Id = "wallet-max-cap-survivor"; RequirementId = "WALLET-MAX-CAP-004"; Outcome = MutantOutcome.Survived; Passed = 106; Failed = 0 } ]
         s.Action = SharedDecisionAction.ReviewSurvivor
         && s.ReasonCode = "surviving-mutant-review-required"
         && s.SurvivingMutantCount = 1
         && s.RetainedMutants.Head.RequirementId = "WALLET-MAX-CAP-004")
]

[<Tests>]
let tests =
    cases
    |> List.map (fun (name, passed) -> testCase name (fun _ -> Expect.isTrue passed name))
    |> testList "Decision Assist routing"
