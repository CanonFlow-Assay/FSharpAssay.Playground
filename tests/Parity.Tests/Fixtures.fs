module Playground.Parity.Tests.Fixtures

open System
open System.Globalization
open System.Text.Json

let now = DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero)
let text (value: JsonElement) =
    match value.GetString() with
    | null -> raise (JsonException "Expected string.")
    | supplied -> supplied

let optionalText (value: JsonElement) =
    if value.ValueKind = JsonValueKind.Null then None else Some(text value)

let number (value: decimal) = value.ToString("G29", CultureInfo.InvariantCulture)
let value = function Ok result -> result | Error error -> failwithf "Invalid fixture: %A" error
let valid condition = if condition then "valid" else "invalid"
let invalid token = raise (JsonException $"Unknown fixture value {token}.")
