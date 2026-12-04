module Playground.Parity.Tests.Program

open System
open System.Globalization
open System.IO
open System.Text.Json
open Expecto
open Playground.Parity.Domain
open Playground.Parity.Tests.Fixtures

module D = FsAssay.Playground.DecisionAssist

let private updateInventory (args: JsonElement) =
    let kind =
        match text args[0] with
        | "ordinary" -> GildedRose.Ordinary
        | "brie" -> GildedRose.AgedBrie
        | "pass" -> GildedRose.BackstagePass
        | "legendary" -> GildedRose.Sulfuras
        | unknown -> invalid unknown
    let updated = GildedRose.update { Kind = kind; SellIn = args[1].GetInt32(); Quality = args[2].GetInt32() }
    $"{updated.SellIn}:{updated.Quality}"

let private shipping (args: JsonElement) =
    let shipment =
        match text args[0] with
        | "parcel" -> Shipping.Parcel (LanguagePrimitives.DecimalWithMeasure<Shipping.kg> (args[1].GetDecimal()))
        | "freight" -> Shipping.Freight (args[1].GetInt32())
        | unknown -> invalid unknown
    Shipping.standard shipment |> number

let private submitOrder (lines: JsonElement) =
    let inputs = [ for item in lines.EnumerateArray() -> "SKU", item.GetInt32() ]
    match Orders.accept (Guid "d32ca23a-b9f5-46a9-83bd-21d0c09a8ef9") inputs with
    | Ok _ -> "accepted"
    | Error Orders.Empty -> "empty"
    | Error Orders.TooManyLines -> "too-many"
    | Error Orders.InvalidQuantity -> "invalid-quantity"
    | Error issue -> failwithf "Unexpected order outcome %A." issue

let private execution input =
    match text input with
    | "passed" -> D.Passed 1
    | "failed" -> D.Failed 1
    | "invalid" -> D.Invalid "invalid fixture"
    | unknown -> invalid unknown

let private advise (args: JsonElement) =
    let observation : D.Observation =
        { Baseline = execution args[1]; Candidate = Some(execution args[2]); SnapshotMatches = args[0].GetBoolean()
          RemainingBudget = args[4].GetInt32()
          Probe = if args[3].GetBoolean() then Some { Id = "boundary"; RequirementId = "REQ-1" } else None }
    D.Decision.decide observation |> D.Decision.describe |> fst

let private fetch token =
    let reply =
        match token with
        | "success" -> Resilience.Success "fixture"
        | "permanent" -> Resilience.Permanent
        | "transient" -> Resilience.Transient
        | unknown -> invalid unknown
    let status =
        match Resilience.convert reply with
        | Resilience.Fetched _ -> "success"
        | Resilience.Rejected -> "permanent"
        | Resilience.Exhausted -> "exhausted"
    status + (if Resilience.shouldRetry reply then ":retry" else ":no-retry")

let private reserve (args: JsonElement) =
    let request : Inventory.Request = { Id = "req"; Sku = "SKU"; Quantity = args[0].GetInt32() }
    let prior : Inventory.Receipt option =
        if args[2].ValueKind = JsonValueKind.Null then None
        else Some { Request = { request with Quantity = args[2].GetInt32() }; Remaining = 2; Version = 7L }
    match Inventory.decide request { Available = args[1].GetInt32(); Version = 7L } prior with
    | Inventory.Commit receipt -> $"commit:{receipt.Remaining}:{receipt.Version}"
    | Inventory.Replay receipt -> $"replay:{receipt.Remaining}:{receipt.Version}"
    | Inventory.Invalid -> "invalid"
    | Inventory.Insufficient available -> $"insufficient:{available}"
    | Inventory.Conflict -> "conflict"

let private assessExpense (args: JsonElement) =
    let policy : Expense.Policy = { ReceiptThreshold = 25m; ManagerThreshold = 200m; FinanceThreshold = 1000m }
    let receipt =
        if not (args[1].GetBoolean()) then Expense.Missing
        elif args[2].GetBoolean() then Expense.Verified
        else Expense.Asserted
    match Expense.decide policy (args[0].GetDecimal()) receipt with
    | Expense.Approve -> "Approve"
    | Expense.MoreInfo -> "MoreInfo"
    | Expense.Manager -> "Manager"
    | Expense.ManagerThenFinance -> "ManagerThenFinance"

let private registerPatient existing =
    let dob = DateTime(2000, 1, 1)
    let state : HospitalCore.Domain.Patient option =
        if existing then
            Some { Id = HospitalCore.Domain.PatientId Guid.Empty; FirstName = "A"; LastName = "B"
                   Dob = HospitalCore.Domain.DateOfBirth.create dob |> value; Gender = HospitalCore.Domain.Other; Status = HospitalCore.Domain.Registered }
        else None
    match HospitalCore.Domain.PatientBehavior.execute (HospitalCore.Domain.PatientBehavior.Register("A", "B", dob, HospitalCore.Domain.Other)) state with
    | Ok _ -> "registered"
    | Error _ -> "invalid"

let private completeBooking elapsed =
    let booking : UrbanclubCore.Domain.DomainModel.Booking =
        { Id = UrbanclubCore.Domain.DomainModel.BookingId Guid.Empty; CustomerId = UrbanclubCore.Domain.DomainModel.UserId Guid.Empty
          ProfessionalId = Some(UrbanclubCore.Domain.DomainModel.UserId Guid.Empty); ServiceId = UrbanclubCore.Domain.DomainModel.ServiceId Guid.Empty
          ScheduledTime = now; TotalAmount = UrbanclubCore.Domain.ValueObjects.MoneyAmount.create 40m |> value
          Status = UrbanclubCore.Domain.DomainModel.Accepted; CompletedAt = None }
    match UrbanclubCore.Domain.BookingBehavior.complete booking (now.AddSeconds elapsed) with
    | Ok completed when completed.Status = UrbanclubCore.Domain.DomainModel.Completed -> "completed"
    | Error _ -> "invalid"
    | Ok unexpected -> failwithf "Unexpected booking outcome %A." unexpected

let private deliver latitude =
    match WebuyCore.Domain.ValueObjects.GeoCoord.create 0. 0., WebuyCore.Domain.ValueObjects.GeoCoord.create latitude 0. with
    | Ok origin, Ok partner when WebuyCore.Domain.DistanceUtil.calculate origin partner <= 0.1 -> "deliver"
    | _ -> "invalid"

let private readMessage elapsed =
    let message : WecarCore.Domain.DomainModel.Message =
        { Id = WecarCore.Domain.DomainModel.MessageId Guid.Empty; SenderId = WecarCore.Domain.DomainModel.UserId Guid.Empty
          Target = WecarCore.Domain.DomainModel.DirectMessage (WecarCore.Domain.DomainModel.UserId Guid.Empty)
          Content = WecarCore.Domain.ValueObjects.MessageContent.create "hello" |> value
          Type = WecarCore.Domain.DomainModel.Text; SentAt = now; ReadAt = None }
    match WecarCore.Domain.ChatBehavior.markRead message (now.AddSeconds elapsed) with
    | Ok read when read.ReadAt = Some(now.AddSeconds elapsed) -> "read"
    | Error _ -> "invalid"
    | Ok unexpected -> failwithf "Unexpected message outcome %A." unexpected

let private patternPrice (args: JsonElement) =
    match Playground.Patterns.Workflow.execute (fun quantity -> 2m * decimal (Playground.Patterns.Quantity.value quantity))
              (text args[0]) (args[1].GetInt32()) with
    | Ok (price, _) -> "priced:" + number price
    | Error errors ->
        errors |> List.map (function Playground.Patterns.EmptyCustomer -> "EmptyCustomer" | Playground.Patterns.InvalidQuantity -> "InvalidQuantity")
        |> String.concat ","

let private wallet (args: JsonElement) =
    let opening = args[0].GetDecimal()
    let limit = args[1].GetDecimal()
    let render = function
        | Playground.Wallet.Accepted(_, balance) -> "accepted:" + number balance
        | Playground.Wallet.InsufficientFunds _ -> "insufficient-funds"
        | Playground.Wallet.Conflict _ -> "conflict"

    let apply (state: Playground.Wallet.WalletState, expectedBalance, expectedOps: Map<string, string * decimal * string>, outputs) (operation: JsonElement) =
        let walletId = text operation[0]
        let rawReference = text operation[1]
        let amount = operation[2].GetDecimal()
        let appendUnchanged response =
            Expect.equal (Playground.Wallet.Wallet.balanceOf "wallet" state) expectedBalance "rejected debit leaves balance unchanged"
            Expect.equal state.Operations.Count expectedOps.Count "rejected debit records no operation"
            state, expectedBalance, expectedOps, response :: outputs

        match Playground.Wallet.Debit.create limit rawReference amount with
        | Error Playground.Wallet.InvalidReference -> appendUnchanged "invalid-reference"
        | Error Playground.Wallet.InvalidAmount -> appendUnchanged "invalid-amount"
        | Error Playground.Wallet.Precision -> appendUnchanged "precision"
        | Error Playground.Wallet.LimitExceeded -> appendUnchanged "limit-exceeded"
        | Ok debit ->
            let normalizedId = rawReference.Trim()
            let nextState, outcome = Playground.Wallet.Wallet.apply state walletId debit
            let rendered = render outcome
            let nextExpectedBalance, nextExpectedOps =
                match Map.tryFind normalizedId expectedOps with
                | None ->
                    let bal = if walletId = "wallet" && expectedBalance >= amount then expectedBalance - amount else expectedBalance
                    bal, Map.add normalizedId (walletId, amount, rendered) expectedOps
                | Some (priorWallet, priorAmount, priorRendered) when priorWallet = walletId && priorAmount = amount ->
                    Expect.equal rendered priorRendered "idempotent replay outcome"
                    expectedBalance, expectedOps
                | Some _ ->
                    Expect.equal rendered "conflict" "conflicting replay intent"
                    expectedBalance, expectedOps
            Expect.equal (Playground.Wallet.Wallet.balanceOf "wallet" nextState) nextExpectedBalance "state balance matches independent expectation"
            Expect.equal nextState.Operations.Count nextExpectedOps.Count "operation count matches independent expectation"
            nextState, nextExpectedBalance, nextExpectedOps, rendered :: outputs

    let _, _, _, results = args[2].EnumerateArray() |> Seq.fold apply (Playground.Wallet.Wallet.start "wallet" opening, opening, Map.empty, [])
    results |> List.rev |> String.concat ","

let private evaluate sample (args: JsonElement) =
    match sample with
    | "rule-matrix" -> optionalText args[0] |> Option.map ((+) "present:") |> Option.defaultValue "missing"
    | "gilded-rose" -> updateInventory args
    | "gof-crosswalk" -> shipping args
    | "functional-shape" -> submitOrder args[0]
    | "decision-assist" -> advise args
    | "csvhelper" ->
        match CsvFields.amount (CultureInfo.GetCultureInfo(text args[1])) (optionalText args[0]) with
        | Ok amount -> number amount
        | Error CsvFields.Missing -> "missing"
        | Error CsvFields.Invalid -> "invalid"
    | "polly-resilience" -> fetch (text args[0])
    | "inventory-reservation" -> reserve args
    | "ef-boundaries" ->
        match PersistedOrder.fromRow (args[0].GetInt32()) (args[1].GetInt32()) (optionalText args[2]) with
        | Ok order -> "stored:" + (PersistedOrder.memo order |> Option.defaultValue "none")
        | Error PersistedOrder.InvalidId -> "invalid-id"
        | Error PersistedOrder.InvalidQuantity -> "invalid-quantity"
    | "expenseguard" -> assessExpense args
    | "payment-saga" -> SagaCases.run args
    | "airline" ->
        match AirlineCore.Domain.AirportCode.create (args[0].GetString()) with
        | Ok code -> AirlineCore.Domain.AirportCode.value code
        | Error _ -> "invalid"
    | "arangetram" -> SchemaRules.arangetramAmount (args[0].GetDecimal()) |> valid
    | "banking" -> BankingCore.Domain.ValueObjects.PositiveAmount.create (args[0].GetDecimal()) |> Result.isOk |> valid
    | "gatepass" -> GatepassCore.Domain.ValueObjects.PassDuration.create (args[0].GetDouble()) |> Result.isOk |> valid
    | "hospital" -> registerPatient (args[0].GetBoolean())
    | "kutcheri" -> SchemaRules.ticketAllocation (args[0].GetInt32()) (args[1].GetInt32()) |> valid
    | "layam" -> SchemaRules.examMarks (args[0].GetInt32()) (args[1].GetInt32()) |> valid
    | "migration" ->
        let schema =
            match text args[0] with
            | "v1" -> SchemaRules.Original
            | "v2" -> SchemaRules.Relaxed
            | unknown -> invalid unknown
        SchemaRules.orderTotal schema (args[1].GetDecimal()) |> valid
    | "mock-drill" -> SchemaRules.drillCustomer (args[0].GetInt32()) |> valid
    | "sangam" -> SchemaRules.creditMember (args[0].GetInt32()) (args[1].GetBoolean()) |> valid
    | "trading" ->
        let account : TradingCore.Domain.Account = { Id = TradingCore.Domain.AccountId Guid.Empty; CashBalance = 0m; TotalAccountValue = args[0].GetDecimal() }
        if TradingCore.Domain.MarketRules.violatesPdtRule account (args[1].GetInt32()) then "restricted" else "valid"
    | "urbanclub" -> completeBooking (args[0].GetDouble())
    | "webuy" -> deliver (args[0].GetDouble())
    | "wecar" -> readMessage (args[0].GetDouble())
    | "fintech-wallet" ->
        let balance : FintechWallet.Domain.WalletBalance =
            { WalletId = Guid.Empty; AvailableBalance = args[0].GetDecimal(); LockedBalance = 0m; UpdatedAt = now }
        FintechWallet.Domain.WalletRules.canDebit balance (args[1].GetDecimal()) |> valid
    | "functional-patterns" -> patternPrice args
    | "wallet" -> wallet args
    | unknown -> invalid unknown

[<Tests>]
let tests =
    use document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "native-cases.json")))
    testList "Native parity" [
        for sample in document.RootElement.GetProperty("samples").EnumerateArray() do
            let name = text (sample.GetProperty "id")
            testList name [
                for specimen in sample.GetProperty("cases").EnumerateArray() do
                    let id = text (specimen.GetProperty "id")
                    let input = specimen.GetProperty("input").Clone()
                    let expected = text (specimen.GetProperty "expected")
                    testCase id (fun () -> Expect.equal (evaluate name input) expected (name + "/" + id))
            ]
        WalletRequirementsTests.tests
    ]
