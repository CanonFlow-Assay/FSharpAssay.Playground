namespace Playground.Wallet

open System

type Debit = private { Reference: string; Amount: decimal }
type Rejection = InvalidReference | InvalidAmount | Precision | LimitExceeded
module Debit =
    let create limit reference amount =
        if String.IsNullOrWhiteSpace reference || reference.Trim().Length>64 then Error InvalidReference
        elif amount<=0m || amount>999999999999.99m then Error InvalidAmount
        elif Decimal.Round(amount,2)<>amount then Error Precision
        elif amount>limit then Error LimitExceeded
        else Ok {Reference=reference.Trim();Amount=amount}
    let reference debit = debit.Reference
    let amount debit = debit.Amount

type Outcome = Accepted of reference: string * balance: decimal | InsufficientFunds of reference: string | Conflict of reference: string

type DebitRecord = { Wallet: string; Amount: decimal; Outcome: Outcome }

type WalletState =
    { Balances: Map<string, decimal>
      Operations: Map<string, DebitRecord> }

module Wallet =
    let start wallet openingBalance =
        { Balances = Map.ofList [ wallet, openingBalance ]
          Operations = Map.empty }

    let balanceOf wallet state =
        state.Balances |> Map.tryFind wallet |> Option.defaultValue 0m

    let acceptedCount state =
        state.Operations
        |> Map.fold (fun total _ record ->
            match record.Outcome with
            | Accepted _ -> total + 1
            | InsufficientFunds _ | Conflict _ -> total) 0

    let apply state wallet (debit: Debit) =
        let id = Debit.reference debit
        let requested = Debit.amount debit
        match Map.tryFind id state.Operations with
        | Some previous when previous.Wallet = wallet && previous.Amount = requested ->
            state, previous.Outcome
        | Some _ ->
            state, Conflict id
        | None ->
            match Map.tryFind wallet state.Balances with
            | Some available when available >= requested ->
                let remaining = available - requested
                let outcome = Accepted(id, remaining)
                let updated =
                    { Balances = Map.add wallet remaining state.Balances
                      Operations = Map.add id { Wallet = wallet; Amount = requested; Outcome = outcome } state.Operations }
                updated, outcome
            | _ ->
                let outcome = InsufficientFunds id
                let updated =
                    { state with Operations = Map.add id { Wallet = wallet; Amount = requested; Outcome = outcome } state.Operations }
                updated, outcome
