module Playground.Parity.Tests.SagaCases

open System.Text.Json
open Playground.Parity.Domain.PaymentSaga
open Playground.Parity.Tests.Fixtures

let private transferId = "parity-transfer"
let private key operation = transferId + ":" + operation
let private reply operation reference : PartnerReply = { Key = key operation; Reference = reference }
let private parse step =
    let message =
        match step with
        | "quote" ->
            ReceivedQuote(transferId, { Id = "q1"; From = "USD"; Destination = "EUR"
                                        Rate = 0.9m; ExpiresAt = now.AddSeconds 40. })
        | "screen" -> ScreeningCleared (reply "screen" "screened")
        | "hold" -> ScreeningHeld (reply "screen" "sanctions-case")
        | "late-clear" ->
            SanctionsCleared { Key = key "screen"; CaseReference = "sanctions-case"; DecisionReference = "approved" }
        | "debit" -> DebitPosted (reply "debit" "debit-ref")
        | "escrow" -> EscrowHeld (reply "escrow" "escrow-ref")
        | "no-escrow" -> EscrowDeclined (reply "escrow" "not-held")
        | "timeout" -> TimedOut
        | "unknown" -> CreditUnknown (key "payout")
        | "credit" -> CreditConfirmed (reply "payout" "bank-ref")
        | "nonpayment" -> CreditRejected (reply "payout" "definitive-no-credit")
        | "foreign-nonpayment" -> CreditRejected { Key = "unrelated:payout"; Reference = "definitive-no-credit" }
        | "release-settled" -> EscrowReleased (key "release-settled")
        | "release-unwind" -> EscrowReleased (key "release-unwind")
        | "release-failed" -> EscrowReleaseFailed (reply "release-unwind" "release-rejected")
        | "refund-posted" -> DebitRefunded (reply "refund" "refund-ref")
        | unknown -> invalid unknown
    let seconds =
        match step with
        | "timeout" -> 30.
        | "unknown" -> 32.
        | "credit" -> 35.
        | "late-clear" -> 41.
        | _ -> 0.
    message, now.AddSeconds seconds

let private action = function
    | NoAction -> "none"
    | RequestQuote id when id = transferId -> "quote"
    | Screen(id, _) when id = key "screen" -> "screen"
    | SubmitDebit(id, _) when id = key "debit" -> "debit"
    | HoldEscrow(id, "debit-ref", _) when id = key "escrow" -> "hold-escrow"
    | SubmitCredit(id, funds) when id = key "payout" && funds.EscrowReference = "escrow-ref" -> "submit-credit"
    | Reconcile(Credit, id) when id = key "payout" -> "reconcile-credit"
    | Reconcile(Debit, id) when id = key "debit" -> "reconcile-debit"
    | Reconcile(EscrowHold, id) when id = key "escrow" -> "reconcile-escrow"
    | Reconcile(EscrowRelease, id) when id = key "release-unwind" -> "reconcile-release"
    | Reconcile(Refund, id) when id = key "refund" -> "reconcile-refund"
    | ReleaseEscrow(id, "escrow-ref") when id = key "release-settled" -> "release-settled"
    | ReleaseEscrow(id, "escrow-ref") when id = key "release-unwind" -> "release-unwind"
    | SubmitRefund(id, "debit-ref", 100m) when id = key "refund" -> "refund"
    | Review _ -> "review"
    | unexpected -> failwithf "Unexpected payment action %A." unexpected

let private finalState = function
    | AwaitingEscrow _ -> "awaiting-escrow"
    | PayoutPending _ -> "pending"
    | Settled _ -> "settled"
    | Refunded _ -> "refunded"
    | Rejected _ -> "rejected"
    | Disputed _ -> "disputed"
    | PartnerReview _ -> "partner-review"
    | unexpected -> failwithf "Unexpected final payment state %A." unexpected

let run (steps: JsonElement) =
    let initial = start { Id = transferId; Usd = 100m }
    let advance (decision, previousTime) step =
        let message, eventTime = parse (text step)
        let observedAt = max previousTime eventTime
        apply decision.State message observedAt, observedAt
    let decisions = steps.EnumerateArray() |> Seq.scan advance (initial, now) |> Seq.map fst |> Seq.toList
    let actions = decisions |> List.map (fun decision -> action decision.Action) |> String.concat ","
    actions + "|" + finalState (List.last decisions).State
