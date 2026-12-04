module Playground.Tooling.Program

open System
open System.IO
open Playground.Tooling.ProcessRunner

let private usage =
    """Usage: dotnet run --project eng/Playground.Tooling -c Release -- <command>
  provenance [--record]
  check-catalogue [paired-playground]
  producer-revision
  prepare --engine <checkout>
  qualify --output <new-directory> [--development]
  mutations --output <new-directory>
  dogfood --output <new-directory> [--paired-csharp <checkout>] [--development]
  check-source"""

[<EntryPoint>]
let main arguments =
    let root = Directory.GetCurrentDirectory()
    let context = context root
    try
        match Array.toList arguments with
        | [ "--help" ] -> printfn "%s" usage; 0
        | [ "provenance" ] -> Workspace.provenance root false; 0
        | [ "provenance"; "--record" ] -> Workspace.provenance root true; 0
        | [ "check-catalogue" ] -> Workspace.checkCatalogue root None; 0
        | [ "check-catalogue"; paired ] -> Workspace.checkCatalogue root (Some paired); 0
        | [ "producer-revision" ] ->
            let revision = readJson (Path.Combine(root, "workflows/assay.json")) |> stringProperty "revision"
            printfn "%s" revision
            0
        | [ "prepare"; "--engine"; engine ] ->
            Package.prepare context engine
            0
        | [ "qualify"; "--output"; path ] ->
            Qualification.runAll context path false
            0
        | [ "qualify"; "--output"; path; "--development" ]
        | [ "qualify"; "--development"; "--output"; path ] ->
            Qualification.runAll context path true
            0
        | [ "mutations"; "--output"; path ] ->
            Mutations.runAll context path
            0
        | [ "dogfood"; "--output"; path ] ->
            Dogfood.runAll context path None false
            0
        | [ "dogfood"; "--output"; path; "--development" ]
        | [ "dogfood"; "--development"; "--output"; path ] ->
            Dogfood.runAll context path None true
            0
        | [ "dogfood"; "--output"; path; "--paired-csharp"; cs ] ->
            Dogfood.runAll context path (Some cs) false
            0
        | [ "dogfood"; "--output"; path; "--paired-csharp"; cs; "--development" ]
        | [ "dogfood"; "--output"; path; "--development"; "--paired-csharp"; cs ] ->
            Dogfood.runAll context path (Some cs) true
            0
        | [ "check-source" ] ->
            Workspace.provenance root false
            Workspace.requireClean context
            0
        | _ ->
            eprintfn "%s" usage
            64
    with error ->
        eprintfn "%s" error.Message
        1
