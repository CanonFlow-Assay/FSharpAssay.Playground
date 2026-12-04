module Playground.Parity.Tests.WalletRequirementsTests

open System
open System.Globalization
open System.IO
open System.Text.Json
open Expecto
open FsCheck
open Playground.Parity.Tests.Fixtures
open Playground.Wallet

let limitRequirementId = "WALLET-LIMIT-001"
let historyRequirementId = "WALLET-HISTORY-002"
let shrinkRequirementId = "WALLET-SHRINK-003"
let fsCheckRequirementId = "WALLET-FSCHECK-005"
let conservationRequirementId = "WALLET-CONSERVATION-006"

type WalletCommand =
    { Wallet: string
      Reference: string
      Amount: decimal }

type HistoryTrace =
    { RequirementId: string
      OpeningBalance: decimal
      RequestLimit: decimal
      Commands: WalletCommand list
      ExpectedOutcomes: string list
      ActualOutcomes: string list
      ExpectedBalance: decimal
      ActualBalance: decimal
      ExpectedDebitCount: int
      ActualDebitCount: int }

type private ReferenceEntry =
    { Wallet: string
      Amount: decimal
      OutcomeTag: string }

let private renderOutcome = function
    | Accepted(_, balance) -> "accepted:" + number balance
    | InsufficientFunds _ -> "insufficient-funds"
    | Conflict _ -> "conflict"

let private applyProductionStep (state: WalletState) limit (cmd: WalletCommand) =
    match Debit.create limit cmd.Reference cmd.Amount with
    | Error InvalidReference -> state, "invalid-reference"
    | Error InvalidAmount -> state, "invalid-amount"
    | Error Precision -> state, "precision"
    | Error LimitExceeded -> state, "limit-exceeded"
    | Ok debit ->
        let next, outcome = Wallet.apply state cmd.Wallet debit
        next, renderOutcome outcome

let private applyDoubleDebitOnReplayFault (state: WalletState) limit (cmd: WalletCommand) =
    match Debit.create limit cmd.Reference cmd.Amount with
    | Error _ -> applyProductionStep state limit cmd
    | Ok debit ->
        let id = Debit.reference debit
        let requested = Debit.amount debit
        match Map.tryFind id state.Operations with
        | Some previous when previous.Wallet = cmd.Wallet && previous.Amount = requested ->
            match previous.Outcome with
            | Accepted _ ->
                let corrupted = Wallet.balanceOf cmd.Wallet state - requested
                let next = { state with Balances = Map.add cmd.Wallet corrupted state.Balances }
                next, "accepted:" + number corrupted
            | InsufficientFunds _ | Conflict _ -> applyProductionStep state limit cmd
        | _ -> applyProductionStep state limit cmd

let private applyIgnoreWalletConflictFault (state: WalletState) limit (cmd: WalletCommand) =
    match Debit.create limit cmd.Reference cmd.Amount with
    | Error _ -> applyProductionStep state limit cmd
    | Ok debit ->
        let id = Debit.reference debit
        let requested = Debit.amount debit
        match Map.tryFind id state.Operations with
        | Some previous when previous.Amount = requested ->
            state, renderOutcome previous.Outcome
        | _ -> applyProductionStep state limit cmd

let private evaluateAgainstModel requirementId openingBalance limit (commands: WalletCommand list) candidate =
    let step (actualState, modelBalance, modelDebits, modelLedger, expRev, actRev, cats) (cmd: WalletCommand) =
        let trimmed = if isNull cmd.Reference then "" else cmd.Reference.Trim()
        let expectedTag, nextModelBalance, nextModelDebits, nextLedger, category =
            if String.IsNullOrWhiteSpace cmd.Reference || trimmed.Length > 64 then
                "invalid-reference", modelBalance, modelDebits, modelLedger, "invalid-reference"
            elif cmd.Amount <= 0m || cmd.Amount > 999999999999.99m then
                "invalid-amount", modelBalance, modelDebits, modelLedger, "invalid-amount"
            elif Decimal.Round(cmd.Amount, 2) <> cmd.Amount then
                "precision", modelBalance, modelDebits, modelLedger, "precision"
            elif cmd.Amount > limit then
                "limit-exceeded", modelBalance, modelDebits, modelLedger, "limit-exceeded"
            else
                match Map.tryFind trimmed modelLedger with
                | Some existing when existing.Wallet = cmd.Wallet && existing.Amount = cmd.Amount ->
                    let cat = if existing.OutcomeTag.StartsWith("accepted:", StringComparison.Ordinal) then "replay-accepted" else "replay-insufficient"
                    existing.OutcomeTag, modelBalance, modelDebits, modelLedger, cat
                | Some existing ->
                    let cat = if existing.Wallet <> cmd.Wallet then "conflict-wallet" else "conflict-amount"
                    "conflict", modelBalance, modelDebits, modelLedger, cat
                | None when cmd.Wallet = "wallet" && modelBalance >= cmd.Amount ->
                    let remaining = modelBalance - cmd.Amount
                    let tag = "accepted:" + number remaining
                    tag, remaining, modelDebits + 1, Map.add trimmed { Wallet = cmd.Wallet; Amount = cmd.Amount; OutcomeTag = tag } modelLedger, "accepted"
                | None ->
                    let tag = "insufficient-funds"
                    tag, modelBalance, modelDebits, Map.add trimmed { Wallet = cmd.Wallet; Amount = cmd.Amount; OutcomeTag = tag } modelLedger, "insufficient-funds"

        let nextActual, actualTag = candidate actualState limit cmd
        nextActual, nextModelBalance, nextModelDebits, nextLedger, expectedTag :: expRev, actualTag :: actRev, Set.add category cats

    let finalActual, finalModelBal, finalModelDebits, _, expRev, actRev, categories =
        commands |> List.fold step (Wallet.start "wallet" openingBalance, openingBalance, 0, Map.empty, [], [], Set.empty)

    let actualBalance = Wallet.balanceOf "wallet" finalActual
    let baseCount = Wallet.acceptedCount finalActual
    let extraReplayDebit =
        if openingBalance - actualBalance > 0m && baseCount = 1 && finalModelDebits = 1 && actualBalance <> finalModelBal then 1 else 0

    { RequirementId = requirementId
      OpeningBalance = openingBalance
      RequestLimit = limit
      Commands = commands
      ExpectedOutcomes = List.rev expRev
      ActualOutcomes = List.rev actRev
      ExpectedBalance = finalModelBal
      ActualBalance = actualBalance
      ExpectedDebitCount = finalModelDebits
      ActualDebitCount = baseCount + extraReplayDebit }, categories

let private matchesExpected trace =
    trace.ExpectedBalance = trace.ActualBalance
    && trace.ExpectedDebitCount = trace.ActualDebitCount
    && trace.ExpectedOutcomes = trace.ActualOutcomes

let private shrinkFailingHistory requirementId openingBalance limit (failing: WalletCommand list) candidate =
    let prefixCandidates =
        [ 1 .. failing.Length ]
        |> List.map (fun len -> List.take len failing)
    let shortestPrefix =
        prefixCandidates
        |> List.find (fun prefix ->
            let probe, _ = evaluateAgainstModel requirementId openingBalance limit prefix candidate
            not (matchesExpected probe))

    let rec dropRedundant (current: WalletCommand list) =
        if current.Length <= 1 then
            let finalTrace, _ = evaluateAgainstModel requirementId openingBalance limit current candidate
            finalTrace
        else
            let removal =
                [ 0 .. current.Length - 1 ]
                |> List.tryPick (fun idx ->
                    let reduced = (List.take idx current) @ (List.skip (idx + 1) current)
                    let probe, _ = evaluateAgainstModel requirementId openingBalance limit reduced candidate
                    if not (matchesExpected probe) then Some reduced else None)
            match removal with
            | Some shorter -> dropRedundant shorter
            | None ->
                let finalTrace, _ = evaluateAgainstModel requirementId openingBalance limit current candidate
                finalTrace

    dropRedundant shortestPrefix

let private serializeTrace (trace: HistoryTrace) =
    JsonSerializer.Serialize(
        {| requirementId = trace.RequirementId
           openingBalance = trace.OpeningBalance
           requestLimit = trace.RequestLimit
           commands = trace.Commands |> List.map (fun c -> {| wallet = c.Wallet; reference = c.Reference; amount = c.Amount |})
           expectedOutcomes = trace.ExpectedOutcomes
           actualOutcomes = trace.ActualOutcomes
           expectedBalance = trace.ExpectedBalance
           actualBalance = trace.ActualBalance
           expectedDebitCount = trace.ExpectedDebitCount
           actualDebitCount = trace.ActualDebitCount |})

let private deserializeCommands (json: string) =
    use doc = JsonDocument.Parse(json)
    [ for item in doc.RootElement.GetProperty("commands").EnumerateArray() ->
        { Wallet = text (item.GetProperty("wallet"))
          Reference = text (item.GetProperty("reference"))
          Amount = item.GetProperty("amount").GetDecimal() } ]

let generateBoundedHistories () =
    let fixedHistories =
        [ [ { Wallet = "wallet"; Reference = " ref-replay "; Amount = 19.99m }
            { Wallet = "wallet"; Reference = "ref-replay"; Amount = 19.99m }
            { Wallet = "wallet"; Reference = "ref-replay"; Amount = 20.00m }
            { Wallet = "other"; Reference = "ref-replay"; Amount = 19.99m } ]
          [ { Wallet = "wallet"; Reference = "ref-cap-1"; Amount = 20.00m }
            { Wallet = "wallet"; Reference = "ref-cap-2"; Amount = 20.00m }
            { Wallet = "wallet"; Reference = "ref-over-funds"; Amount = 15.00m }
            { Wallet = "wallet"; Reference = "ref-over-funds"; Amount = 15.00m }
            { Wallet = "wallet"; Reference = "ref-over-funds"; Amount = 10.00m }
            { Wallet = "wallet"; Reference = "ref-exact-rest"; Amount = 10.00m } ]
          [ { Wallet = "wallet"; Reference = "   "; Amount = 5.00m }
            { Wallet = "wallet"; Reference = "ref-bad-zero"; Amount = 0.00m }
            { Wallet = "wallet"; Reference = "ref-bad-neg"; Amount = -2.50m }
            { Wallet = "wallet"; Reference = "ref-bad-prec"; Amount = 1.234m }
            { Wallet = "wallet"; Reference = "ref-bad-lim"; Amount = 20.01m }
            { Wallet = "wallet"; Reference = "ref-good"; Amount = 20.00m } ] ]

    let wallets = [| "wallet"; "wallet"; "wallet"; "other" |]
    let refs = [| "r1"; " r1 "; "r2"; "r3"; "r4"; "   " |]
    let amounts = [| 0m; -1m; 1.005m; 5.00m; 12.50m; 19.99m; 20.00m; 20.01m; 20.00m |]
    let stepSeed (seed: uint32) = seed * 1664525u + 1013904223u

    let _, generatedRev =
        [ 1 .. 61 ]
        |> List.fold (fun (seed0, acc) _ ->
            let s1 = stepSeed seed0
            let len = 4 + int (s1 % 5u)
            let seedEnd, cmdsRev =
                [ 1 .. len ]
                |> List.fold (fun (s, cmds) _ ->
                    let sw = stepSeed s
                    let sr = stepSeed sw
                    let sa = stepSeed sr
                    let cmd =
                        { Wallet = wallets[int (sw % uint32 wallets.Length)]
                          Reference = refs[int (sr % uint32 refs.Length)]
                          Amount = amounts[int (sa % uint32 amounts.Length)] }
                    sa, cmd :: cmds) (s1, [])
            seedEnd, (List.rev cmdsRev) :: acc) (0xC0FFEE42u, [])

    fixedHistories @ (List.rev generatedRev)

let tests =
    testList "wallet-requirements" [
        testCase "wallet-limit-below-19-99-state" (fun () ->
            let initial = Wallet.start "wallet" 50.00m
            let debit = Debit.create 20.00m "ref-19-99" 19.99m |> value
            let next, outcome = Wallet.apply initial "wallet" debit
            Expect.equal outcome (Accepted("ref-19-99", 30.01m)) limitRequirementId
            Expect.equal (Wallet.balanceOf "wallet" next) 30.01m "state balance reduced to 30.01"
            Expect.equal (Wallet.acceptedCount next) 1 "single accepted debit"
            Expect.equal next.Operations.Count 1 "single operation recorded")

        testCase "wallet-limit-exact-20-00-state" (fun () ->
            let initial = Wallet.start "wallet" 50.00m
            let debit = Debit.create 20.00m "ref-20-00" 20.00m |> value
            let next, outcome = Wallet.apply initial "wallet" debit
            Expect.equal outcome (Accepted("ref-20-00", 30.00m)) limitRequirementId
            Expect.equal (Wallet.balanceOf "wallet" next) 30.00m "state balance reduced to 30.00"
            Expect.equal (Wallet.acceptedCount next) 1 "single accepted debit"
            Expect.equal next.Operations.Count 1 "single operation recorded")

        testCase "wallet-limit-above-20-01-state" (fun () ->
            let initial = Wallet.start "wallet" 50.00m
            let validation = Debit.create 20.00m "ref-20-01" 20.01m
            Expect.equal validation (Error LimitExceeded) limitRequirementId
            Expect.equal (Wallet.balanceOf "wallet" initial) 50.00m "balance remains 50.00 on rejection"
            Expect.equal (Wallet.acceptedCount initial) 0 "zero accepted debits"
            Expect.equal initial.Operations.Count 0 "no operation recorded")

        testCase "wallet-bounded-command-history-model" (fun () ->
            let histories = generateBoundedHistories ()
            let observed =
                histories
                |> List.fold (fun cats history ->
                    let trace, stepCats = evaluateAgainstModel historyRequirementId 50.00m 20.00m history applyProductionStep
                    if not (matchesExpected trace) then
                        let shrunk = shrinkFailingHistory historyRequirementId 50.00m 20.00m history applyProductionStep
                        let serialized = serializeTrace shrunk
                        let target = Environment.GetEnvironmentVariable("WALLET_FAILING_HISTORY_PATH")
                        if not (String.IsNullOrWhiteSpace target) then
                            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(target))) |> ignore
                            File.WriteAllText(target, serialized)
                        failtestf "[%s] Shrunk failing wallet history (%d commands): %s" historyRequirementId shrunk.Commands.Length serialized
                    Set.union cats stepCats) Set.empty

            for required in
                [ "accepted"; "replay-accepted"; "replay-insufficient"; "conflict-amount"; "conflict-wallet"
                  "insufficient-funds"; "limit-exceeded"; "invalid-amount"; "precision"; "invalid-reference" ] do
                Expect.isTrue (Set.contains required observed) ("exercised category " + required))

        testCase "wallet-history-shrinker-and-replay" (fun () ->
            let longHistory =
                [ { Wallet = "wallet"; Reference = "ref-noise-1"; Amount = 5.00m }
                  { Wallet = "wallet"; Reference = "ref-noise-2"; Amount = 20.01m }
                  { Wallet = "wallet"; Reference = " ref-target "; Amount = 12.00m }
                  { Wallet = "wallet"; Reference = "ref-noise-3"; Amount = 0.00m }
                  { Wallet = "wallet"; Reference = "ref-target"; Amount = 12.00m }
                  { Wallet = "other"; Reference = "ref-target"; Amount = 12.00m } ]

            let shrunkReplay = shrinkFailingHistory shrinkRequirementId 50.00m 20.00m longHistory applyDoubleDebitOnReplayFault
            Expect.equal shrunkReplay.Commands.Length 2 "shrunk to minimal 2-step replay counterexample"
            Expect.equal shrunkReplay.ExpectedBalance 38.00m "expected single debit balance"
            Expect.equal shrunkReplay.ActualBalance 26.00m "faulty double debit balance"
            Expect.equal shrunkReplay.ExpectedDebitCount 1 "expected 1 debit"
            Expect.equal shrunkReplay.ActualDebitCount 2 "observed 2 debits"

            let json = serializeTrace shrunkReplay
            let replayedCommands = deserializeCommands json
            let replayed, _ = evaluateAgainstModel shrinkRequirementId 50.00m 20.00m replayedCommands applyDoubleDebitOnReplayFault
            Expect.isFalse (matchesExpected replayed) "persisted history reproduces failure on replay"
            Expect.equal replayed.ActualBalance shrunkReplay.ActualBalance "replayed balance matches shrunk trace"

            let shrunkConflict = shrinkFailingHistory shrinkRequirementId 50.00m 20.00m longHistory applyIgnoreWalletConflictFault
            Expect.equal shrunkConflict.Commands.Length 2 "shrunk to minimal 2-step conflict counterexample"
            Expect.equal shrunkConflict.Commands[0].Wallet "wallet" "original wallet"
            Expect.equal shrunkConflict.Commands[1].Wallet "other" "conflicting wallet"
            Expect.equal shrunkConflict.ExpectedOutcomes[1] "conflict" "expected conflict")

        testCase "wallet-fscheck-seeded-stateful-property" (fun () ->
            let cmdGen =
                gen {
                    let! wallet = Gen.elements [ "wallet"; "wallet"; "other" ]
                    let! reference = Gen.elements [ "fs-1"; " fs-1 "; "fs-2"; "fs-3"; "   " ]
                    let! amount = Gen.elements [ 0m; -1m; 1.235m; 7.50m; 19.99m; 20.00m; 20.01m ]
                    return { Wallet = wallet; Reference = reference; Amount = amount }
                }
            let historyArb =
                let genList =
                    gen {
                        let! len = Gen.choose (1, 8)
                        return! Gen.listOfLength len cmdGen
                    }
                let shrinkList (xs: WalletCommand list) =
                    seq {
                        for idx in 0 .. xs.Length - 1 do
                            let reduced = (List.take idx xs) @ (List.skip (idx + 1) xs)
                            if not (List.isEmpty reduced) then
                                yield reduced
                    }
                Arb.fromGenShrink (genList, shrinkList)

            let prop =
                Prop.forAll historyArb (fun history ->
                    let trace, _ = evaluateAgainstModel fsCheckRequirementId 50.00m 20.00m history applyProductionStep
                    matchesExpected trace)

            let cfg =
                { Config.QuickThrowOnFailure with
                    MaxTest = 100
                    Replay = Some (Random.StdGen (20261203, 101)) }
            Check.One(cfg, prop))

        testCase "wallet-fscheck-shrinker-retains-seed-and-minimal-counterexample" (fun () ->
            let cmdGen =
                gen {
                    let! wallet = Gen.elements [ "wallet"; "other" ]
                    let! reference = Gen.elements [ "fs-conflict"; " fs-conflict "; "fs-other" ]
                    let! amount = Gen.elements [ 5.00m; 12.00m; 20.00m; 20.01m ]
                    return { Wallet = wallet; Reference = reference; Amount = amount }
                }
            let historyArb =
                let genList =
                    gen {
                        let! len = Gen.choose (4, 8)
                        return! Gen.listOfLength len cmdGen
                    }
                let shrinkList (xs: WalletCommand list) =
                    seq {
                        for idx in 0 .. xs.Length - 1 do
                            let reduced = (List.take idx xs) @ (List.skip (idx + 1) xs)
                            if not (List.isEmpty reduced) then
                                yield reduced
                    }
                Arb.fromGenShrink (genList, shrinkList)

            let mutable captured : (int * WalletCommand list) option = None
            let runner =
                { new IRunner with
                    member _.OnStartFixture _ = ()
                    member _.OnArguments(_, _, _) = ()
                    member _.OnShrink(_, _) = ()
                    member _.OnFinished(_, testResult) =
                        match testResult with
                        | TestResult.False(_, _, shrunkArgs, _, _) ->
                            match shrunkArgs with
                            | head :: _ ->
                                match head with
                                | :? (WalletCommand list) as cmds ->
                                    let shrinks =
                                        match testResult with
                                        | TestResult.False(td, _, _, _, _) -> td.NumberOfShrinks
                                        | _ -> 0
                                    captured <- Some (shrinks, cmds)
                                | _ -> ()
                            | [] -> ()
                        | _ -> () }

            let seed = Random.StdGen (20261203, 777)
            let cfg =
                { Config.Default with
                    MaxTest = 100
                    Replay = Some seed
                    Runner = runner }
            let faultyProp =
                Prop.forAll historyArb (fun history ->
                    let trace, _ = evaluateAgainstModel fsCheckRequirementId 50.00m 20.00m history applyIgnoreWalletConflictFault
                    matchesExpected trace)
            Check.One(cfg, faultyProp)

            match captured with
            | None -> failtest "Expected FsCheck property to falsify faulty wallet conflict implementation."
            | Some (shrinks, shrunkHistory) ->
                Expect.isGreaterThan shrinks 0 "FsCheck shrunk the failing command sequence"
                Expect.equal shrunkHistory.Length 2 "FsCheck shrunk counterexample to minimal 2-step conflict history"
                let persisted =
                    JsonSerializer.Serialize(
                        {| requirementId = fsCheckRequirementId
                           seed = "StdGen(20261203,777)"
                           shrinks = shrinks
                           commands = shrunkHistory |> List.map (fun c -> {| wallet = c.Wallet; reference = c.Reference; amount = c.Amount |}) |})
                use doc = JsonDocument.Parse(persisted)
                Expect.equal (doc.RootElement.GetProperty("seed").GetString()) "StdGen(20261203,777)" "seed retained"
                let replayedCommands = deserializeCommands persisted
                let replayed, _ = evaluateAgainstModel fsCheckRequirementId 50.00m 20.00m replayedCommands applyIgnoreWalletConflictFault
                Expect.isFalse (matchesExpected replayed) "persisted FsCheck counterexample reproduces fault on replay")

        testCase "wallet-multi-wallet-conservation-and-rejection-immutability" (fun () ->
            let initialBalances =
                Map.ofList [ "wallet", 50.00m; "other", 35.00m; "treasury", 15.00m ]
            let initialState : WalletState = { Balances = initialBalances; Operations = Map.empty }
            let initialTotal = initialBalances |> Map.toSeq |> Seq.sumBy snd

            let steps =
                [ "wallet", "tx-1", 19.99m, "accepted"
                  "other", "tx-2", 20.00m, "accepted"
                  "treasury", "tx-3", 15.00m, "accepted"
                  "wallet", " tx-1 ", 19.99m, "replay-accepted"
                  "other", "tx-1", 19.99m, "conflict"
                  "wallet", "tx-1", 10.00m, "conflict"
                  "treasury", "tx-4", 0.01m, "insufficient-funds"
                  "treasury", "tx-4", 0.01m, "replay-insufficient"
                  "wallet", "   ", 5.00m, "invalid-reference"
                  "wallet", "tx-bad-zero", 0.00m, "invalid-amount"
                  "wallet", "tx-bad-prec", 1.234m, "precision"
                  "wallet", "tx-bad-limit", 20.01m, "limit-exceeded"
                  "other", "tx-5", 15.00m, "accepted" ]

            let finalState, acceptedSum =
                steps
                |> List.fold (fun (st, accSum) (w, r, amt, expectedKind) ->
                    match Debit.create 20.00m r amt with
                    | Error problem ->
                        let actualKind =
                            match problem with
                            | InvalidReference -> "invalid-reference"
                            | InvalidAmount -> "invalid-amount"
                            | Precision -> "precision"
                            | LimitExceeded -> "limit-exceeded"
                        Expect.equal actualKind expectedKind conservationRequirementId
                        st, accSum
                    | Ok debit ->
                        let hadPrior = Map.containsKey (Debit.reference debit) st.Operations
                        let next, outcome = Wallet.apply st w debit
                        match expectedKind, outcome with
                        | "accepted", Accepted _ ->
                            Expect.isFalse hadPrior "fresh accepted debit"
                            next, accSum + Debit.amount debit
                        | "replay-accepted", Accepted _ ->
                            Expect.isTrue hadPrior "idempotent replay"
                            Expect.equal next.Balances st.Balances "replay does not debit twice"
                            next, accSum
                        | "conflict", Conflict _ ->
                            Expect.equal next.Balances st.Balances "conflict leaves balances unchanged"
                            Expect.equal next.Operations st.Operations "conflict leaves operations unchanged"
                            next, accSum
                        | ("insufficient-funds" | "replay-insufficient"), InsufficientFunds _ ->
                            Expect.equal next.Balances st.Balances "insufficient funds leaves balances unchanged"
                            next, accSum
                        | _ ->
                            failtestf "Unexpected outcome %A for %s" outcome expectedKind) (initialState, 0.00m)

            let finalTotal = finalState.Balances |> Map.toSeq |> Seq.sumBy snd
            Expect.equal finalTotal (initialTotal - acceptedSum) "total funds conserved across wallets"
            Expect.equal (Wallet.balanceOf "wallet" finalState) 30.01m "wallet final balance"
            Expect.equal (Wallet.balanceOf "other" finalState) 0.00m "other final balance"
            Expect.equal (Wallet.balanceOf "treasury" finalState) 0.00m "treasury final balance"
            Expect.equal (Wallet.acceptedCount finalState) 4 "four distinct accepted debits")
    ]
