namespace Playground.Parity.Domain

open System
open System.Globalization

// Gilded Rose behavior adapted from Emily Bache’s kata. See ../GILDED_ROSE_LICENSE.txt.
module GildedRose =
    type Kind = Ordinary | AgedBrie | BackstagePass | Sulfuras
    type Item = { Kind: Kind; SellIn: int; Quality: int }

    let update item =
        let gain amount = min 50 (item.Quality + amount)
        let expiredRate = if item.SellIn <= 0 then 2 else 1
        let next quality = { item with SellIn = item.SellIn - 1; Quality = quality }
        match item.Kind with
        | Sulfuras -> item
        | AgedBrie -> next (gain expiredRate)
        | Ordinary -> next (max 0 (item.Quality - expiredRate))
        | BackstagePass when item.SellIn <= 0 -> next 0
        | BackstagePass ->
            let increase = if item.SellIn <= 5 then 3 elif item.SellIn <= 10 then 2 else 1
            next (gain increase)

module Shipping =
    [<Measure>] type kg
    type Shipment = Parcel of decimal<kg> | Freight of pallets: int
    let standard = function
        | Parcel weight -> 4m + decimal weight * 1.5m
        | Freight pallets -> decimal pallets * 35m

module Orders =
    type Line = private { Product: string; Quantity: int }
    type Order = private { Id: Guid; Lines: Line list }
    type Problem = InvalidId | Empty | TooManyLines | InvalidProduct | InvalidQuantity

    let accept id lines =
        let validateLine (product, quantity) =
            if String.IsNullOrWhiteSpace product then Error InvalidProduct
            elif quantity <= 0 then Error InvalidQuantity
            else Ok { Product = product.Trim(); Quantity = quantity }

        let rec validateLines = function
            | [] -> Ok []
            | first :: remaining ->
                validateLine first |> Result.bind (fun line ->
                    validateLines remaining |> Result.map (fun rest -> line :: rest))

        match lines with
        | _ when id = Guid.Empty -> Error InvalidId
        | [] -> Error Empty
        | _ when List.length lines > 5 -> Error TooManyLines
        | _ -> validateLines lines |> Result.map (fun validated -> { Id = id; Lines = validated })

module CsvFields =
    type Problem = Missing | Invalid
    let amount (culture: CultureInfo) (input: string option) =
        match input with
        | None -> Error Missing
        | Some text ->
            match Decimal.TryParse(text, NumberStyles.Number, culture) with
            | true, value -> Ok value
            | false, _ -> Error Invalid

module Resilience =
    type Reply = Success of string | Transient | Permanent
    type Outcome = Fetched of string | Exhausted | Rejected
    let shouldRetry = function Transient -> true | Success _ | Permanent -> false
    let convert = function
        | Success body -> Fetched body
        | Transient -> Exhausted
        | Permanent -> Rejected

module Inventory =
    type Request = { Id: string; Sku: string; Quantity: int }
    type Stock = { Available: int; Version: int64 }
    type Receipt = { Request: Request; Remaining: int; Version: int64 }
    type Decision = Commit of Receipt | Replay of Receipt | Invalid | Insufficient of int | Conflict

    let decide request stock prior =
        if String.IsNullOrWhiteSpace request.Id || request.Id.Length > 100
           || String.IsNullOrWhiteSpace request.Sku || request.Quantity <= 0 then Invalid
        else
            match prior with
            | Some receipt when receipt.Request.Sku = request.Sku && receipt.Request.Quantity = request.Quantity ->
                Replay receipt
            | Some _ -> Conflict
            | None when request.Quantity > 3 -> Invalid
            | None when request.Quantity > stock.Available -> Insufficient stock.Available
            | None ->
                Commit { Request = request; Remaining = stock.Available - request.Quantity
                         Version = Checked.(+) stock.Version 1L }

module PersistedOrder =
    type Order = private { Id: int; Quantity: int; Memo: string option }
    type Problem = InvalidId | InvalidQuantity
    let fromRow id quantity memo =
        if id <= 0 then Error InvalidId
        elif quantity <= 0 then Error InvalidQuantity
        else Ok { Id = id; Quantity = quantity; Memo = memo }
    let memo order = order.Memo

module Expense =
    type Receipt = Missing | Asserted | Verified
    type Policy = { ReceiptThreshold: decimal; ManagerThreshold: decimal; FinanceThreshold: decimal }
    type Decision = Approve | MoreInfo | Manager | ManagerThenFinance

    /// The base-currency, other-category slice of the expense policy.
    let decide policy amount receipt =
        match receipt with
        | Missing when amount > policy.ReceiptThreshold -> MoreInfo
        | Asserted -> MoreInfo
        | Missing | Verified ->
            if amount > policy.FinanceThreshold then ManagerThenFinance
            elif amount > policy.ManagerThreshold then Manager
            else Approve

module SchemaRules =
    let arangetramAmount amount = amount > 0m
    let ticketAllocation seats sold = seats >= 0 && sold >= 0 && sold <= seats
    let examMarks (theory: int) (practical: int) = int64 theory + int64 practical <= 100L
    type OrderSchema = Original | Relaxed
    let orderTotal schema amount =
        match schema with
        | Original -> amount > 0m
        | Relaxed -> amount >= 0m
    let drillCustomer age = age >= 18 && age < 120
    let creditMember age hasGuardian = age >= 21 || hasGuardian
