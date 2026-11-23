namespace Playground.Parity.Domain

open System

module PaymentSaga =
    type Transfer = { Id: string; Usd: decimal }
    type Quote = { Id: string; From: string; Destination: string; Rate: decimal; ExpiresAt: DateTimeOffset }
    type Price = { Transfer: Transfer; Quote: Quote; Eur: decimal }
    type Funding = { Price: Price; DebitReference: string; EscrowReference: string; PayoutKey: string }
    type RefundBasis =
        | EscrowNeverHeld of Price * debitReference: string * rejectionReference: string
        | EscrowReleasedAfterNonpayment of Funding * rejectionReference: string * releaseKey: string
    type Rejection =
        | InvalidTransfer | BeforeDebitTimeout | QuoteUnavailable | InvalidQuote | ZeroPayout
        | QuoteExpiredBeforeDebit | DebitRejected | SanctionsDenied
    type Operation = Debit | EscrowHold | Credit | EscrowRelease | Refund
    type Conflict = { Key: string; CreditReference: string; NonpaymentReference: string }
    type Failure = { Operation: Operation; Key: string; Reference: string }
    type State =
        | AwaitingQuote of Transfer
        | AwaitingScreening of Price
        | AwaitingDebit of Price * debitKey: string
        | AwaitingEscrow of Price * debitReference: string * escrowKey: string
        | PayoutPending of Funding
        | Settling of Funding * bankReference: string * releaseKey: string
        | Unwinding of Funding * rejectionReference: string * releaseKey: string
        | RefundPending of RefundBasis * refundKey: string
        | Settled of Funding * bankReference: string
        | Refunded of RefundBasis * refundReference: string
        | Rejected of Rejection
        | SanctionsHold of Price * screenKey: string * caseReference: string
        | Disputed of Conflict
        | PartnerReview of State * Failure
    type Action =
        | NoAction
        | RequestQuote of transferId: string
        | Screen of key: string * Price
        | SubmitDebit of key: string * Price
        | HoldEscrow of key: string * debitReference: string * usd: decimal
        | SubmitCredit of key: string * Funding
        | Reconcile of Operation * key: string
        | ReleaseEscrow of key: string * escrowReference: string
        | SubmitRefund of key: string * debitReference: string * usd: decimal
        | Review of reference: string
    type PartnerReply = { Key: string; Reference: string }
    type SanctionsReview = { Key: string; CaseReference: string; DecisionReference: string }
    type Event =
        | ReceivedQuote of transferId: string * Quote
        | UnavailableQuote of transferId: string
        | ScreeningCleared of PartnerReply
        | ScreeningHeld of PartnerReply
        | DebitPosted of PartnerReply
        | DebitDeclined of PartnerReply
        | EscrowHeld of PartnerReply
        | EscrowDeclined of PartnerReply
        | CreditConfirmed of PartnerReply
        | CreditRejected of PartnerReply
        | CreditUnknown of payoutKey: string
        | EscrowReleased of releaseKey: string
        | EscrowReleaseFailed of PartnerReply
        | DebitRefunded of PartnerReply
        | RefundRejected of PartnerReply
        | SanctionsCleared of SanctionsReview
        | SanctionsRejected of SanctionsReview
        | SanctionsEscalated of SanctionsReview
        | TimedOut
    type Progress =
        | QuoteRequested | QuoteAccepted | ScreenCleared | DebitConfirmed | PayoutIntentRecorded
        | CreditRecorded | DefinitiveNonpayment | PayoutStillUnknown | SettlementComplete
        | RefundRequired | RefundConfirmed | NoApplicableTransition
    type SanctionsStatus = Held | NeedsReview | Escalated
    type Evidence =
        | Progress of Progress
        | Rejection of Rejection * reference: string option
        | Reconciliation of Operation * key: string
        | Sanctions of SanctionsStatus * caseReference: string * reference: string
        | OperationFailure of Failure
        | Contradiction of Conflict
    type Decision = { State: State; Action: Action; Evidence: Evidence }

    let private key price operation = price.Transfer.Id + ":" + operation
    let private hasReference value = not (String.IsNullOrWhiteSpace value)
    let private matches expected (reply: PartnerReply) = reply.Key = expected && hasReference reply.Reference
    let private progress state action kind = { State = state; Action = action; Evidence = Progress kind }
    let private ignoreEvent state = progress state NoAction NoApplicableTransition
    let private reject reason reference = { State = Rejected reason; Action = NoAction; Evidence = Rejection(reason, reference) }
    let private reconcile state operation id =
        { State = state; Action = Reconcile(operation, id); Evidence = Reconciliation(operation, id) }
    let private sanctions state status caseRef reference =
        { State = state; Action = Review reference; Evidence = Sanctions(status, caseRef, reference) }
    let private freeze state operation (reply: PartnerReply) =
        let failure = { Operation = operation; Key = reply.Key; Reference = reply.Reference }
        { State = PartnerReview(state, failure); Action = Review reply.Reference; Evidence = OperationFailure failure }
    let private dispute id credit nonpayment reference =
        let conflict = { Key = id; CreditReference = credit; NonpaymentReference = nonpayment }
        { State = Disputed conflict; Action = Review reference; Evidence = Contradiction conflict }

    let start (transfer: Transfer) =
        if not (hasReference transfer.Id) || transfer.Usd <= 0m || transfer.Usd > 1_000_000m
           || Decimal.Round(transfer.Usd, 2) <> transfer.Usd then reject InvalidTransfer None
        else progress (AwaitingQuote transfer) (RequestQuote transfer.Id) QuoteRequested

    let private authorizeDebit observedAt price =
        if price.Quote.ExpiresAt <= observedAt then reject QuoteExpiredBeforeDebit None
        else
            let id = key price "debit"
            progress (AwaitingDebit(price, id)) (SubmitDebit(id, price)) ScreenCleared

    let private acceptQuote observedAt transfer quote =
        if not (hasReference quote.Id) || quote.From <> "USD" || quote.Destination <> "EUR"
           || quote.Rate <= 0m || quote.Rate > 100m || quote.ExpiresAt <= observedAt then reject InvalidQuote None
        else
            let eur = Decimal.Round(transfer.Usd * quote.Rate, 2)
            if eur <= 0m then reject ZeroPayout None
            else
                let price = { Transfer = transfer; Quote = quote; Eur = eur }
                progress (AwaitingScreening price) (Screen(key price "screen", price)) QuoteAccepted

    let private beginRefund basis price debitReference =
        let id = key price "refund"
        progress (RefundPending(basis, id)) (SubmitRefund(id, debitReference, price.Transfer.Usd)) RefundRequired

    type private RecordedPayout = Paid of key: string * reference: string | Unpaid of key: string * reference: string

    let rec private priorPayout = function
        | Settling(funds, reference, _) | Settled(funds, reference) -> Some(Paid(funds.PayoutKey, reference))
        | Unwinding(funds, reference, _) -> Some(Unpaid(funds.PayoutKey, reference))
        | RefundPending(EscrowReleasedAfterNonpayment(funds, reference, _), _)
        | Refunded(EscrowReleasedAfterNonpayment(funds, reference, _), _) -> Some(Unpaid(funds.PayoutKey, reference))
        | PartnerReview(previous, _) -> priorPayout previous
        | AwaitingQuote _ | AwaitingScreening _ | AwaitingDebit _ | AwaitingEscrow _ | PayoutPending _
        | RefundPending(EscrowNeverHeld _, _) | Refunded(EscrowNeverHeld _, _)
        | Rejected _ | SanctionsHold _ | Disputed _ -> None

    let private timeout state =
        match state with
        | AwaitingQuote _ | AwaitingScreening _ -> reject BeforeDebitTimeout None
        | AwaitingDebit(_, id) -> reconcile state Debit id
        | AwaitingEscrow(_, _, id) -> reconcile state EscrowHold id
        | PayoutPending funds -> reconcile state Credit funds.PayoutKey
        | Settling(_, _, id) | Unwinding(_, _, id) -> reconcile state EscrowRelease id
        | RefundPending(_, id) -> reconcile state Refund id
        | SanctionsHold(_, _, caseRef) -> sanctions state NeedsReview caseRef caseRef
        | Settled _ | Refunded _ | Rejected _ | Disputed _ | PartnerReview _ -> ignoreEvent state

    let private sameCase id caseRef (review: SanctionsReview) =
        review.Key = id && review.CaseReference = caseRef && hasReference review.DecisionReference

    let private transition state event observedAt =
        match state, event with
        | _, TimedOut -> timeout state
        | AwaitingQuote transfer, ReceivedQuote(id, quote) when id = transfer.Id -> acceptQuote observedAt transfer quote
        | AwaitingQuote transfer, UnavailableQuote id when id = transfer.Id -> reject QuoteUnavailable None
        | AwaitingScreening price, ScreeningCleared reply when matches (key price "screen") reply ->
            authorizeDebit observedAt price
        | AwaitingScreening price, ScreeningHeld reply when matches (key price "screen") reply ->
            sanctions (SanctionsHold(price, reply.Key, reply.Reference)) Held reply.Reference reply.Reference
        | SanctionsHold(price, id, caseRef), SanctionsCleared review when sameCase id caseRef review ->
            authorizeDebit observedAt price
        | SanctionsHold(_, id, caseRef), SanctionsRejected review when sameCase id caseRef review ->
            reject SanctionsDenied (Some review.DecisionReference)
        | SanctionsHold(_, id, caseRef), SanctionsEscalated review when sameCase id caseRef review ->
            sanctions state Escalated caseRef review.DecisionReference
        | AwaitingDebit(price, id), DebitPosted reply when matches id reply ->
            let escrowKey = key price "escrow"
            progress (AwaitingEscrow(price, reply.Reference, escrowKey))
                (HoldEscrow(escrowKey, reply.Reference, price.Transfer.Usd)) DebitConfirmed
        | AwaitingDebit(_, id), DebitDeclined reply when matches id reply ->
            reject DebitRejected (Some reply.Reference)
        | AwaitingEscrow(price, debitRef, id), EscrowHeld reply when matches id reply ->
            let payoutKey = key price "payout"
            let funds = { Price = price; DebitReference = debitRef; EscrowReference = reply.Reference; PayoutKey = payoutKey }
            progress (PayoutPending funds) (SubmitCredit(payoutKey, funds)) PayoutIntentRecorded
        | AwaitingEscrow(price, debitRef, id), EscrowDeclined reply when matches id reply ->
            beginRefund (EscrowNeverHeld(price, debitRef, reply.Reference)) price debitRef
        | PayoutPending funds, CreditConfirmed reply when matches funds.PayoutKey reply ->
            let releaseKey = key funds.Price "release-settled"
            progress (Settling(funds, reply.Reference, releaseKey)) (ReleaseEscrow(releaseKey, funds.EscrowReference)) CreditRecorded
        | PayoutPending funds, CreditRejected reply when matches funds.PayoutKey reply ->
            let releaseKey = key funds.Price "release-unwind"
            progress (Unwinding(funds, reply.Reference, releaseKey)) (ReleaseEscrow(releaseKey, funds.EscrowReference)) DefinitiveNonpayment
        | PayoutPending funds, CreditUnknown id when id = funds.PayoutKey ->
            progress state NoAction PayoutStillUnknown
        | Settling(funds, bankRef, expected), EscrowReleased id when id = expected ->
            progress (Settled(funds, bankRef)) NoAction SettlementComplete
        | Unwinding(funds, rejection, expected), EscrowReleased id when id = expected ->
            beginRefund (EscrowReleasedAfterNonpayment(funds, rejection, id)) funds.Price funds.DebitReference
        | (Settling(_, _, id) | Unwinding(_, _, id)), EscrowReleaseFailed reply when matches id reply ->
            freeze state EscrowRelease reply
        | RefundPending(basis, id), DebitRefunded reply when matches id reply ->
            progress (Refunded(basis, reply.Reference)) NoAction RefundConfirmed
        | RefundPending(_, id), RefundRejected reply when matches id reply ->
            freeze state Refund reply
        | _ -> ignoreEvent state

    let apply state event observedAt =
        match priorPayout state, event with
        | Some(Unpaid(id, rejected)), CreditConfirmed reply when matches id reply ->
            dispute id reply.Reference rejected reply.Reference
        | Some(Paid(id, credit)), CreditRejected reply when matches id reply ->
            dispute id credit reply.Reference reply.Reference
        | _ -> transition state event observedAt
