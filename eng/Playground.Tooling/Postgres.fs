module Playground.Tooling.Postgres

open System
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Threading
open Playground.Tooling.ProcessRunner

let private image =
    "docker.io/library/postgres:18.7@sha256:2ea8630df176ad090ec92136dee850397c5af8781e4bcf2e4162593691c61bbc"

let private podman arguments = "podman" :: "--remote=false" :: arguments

type Fixture =
    { Container: string
      Host: Context
      Tests: Context }

let withFixture host outputDirectory work =
    let rootless = output host (podman [ "info"; "--format"; "{{.Host.Security.Rootless}}" ])
    if rootless <> "true" then invalidOp "The PostgreSQL fixture requires local rootless Podman."
    let podmanVersion = output host (podman [ "version"; "--format"; "{{.Client.Version}}" ])
    let password = RandomNumberGenerator.GetHexString(48, lowercase = true)
    let token = Guid.NewGuid().ToString("N")
    let name = "fsplayground-" + token
    let database = "fsplayground_" + token
    let temporary = Directory.CreateTempSubdirectory("fsplayground-")
    let cidfile = Path.Combine(temporary.FullName, "container-id")
    let launch = { host with Secrets = password :: host.Secrets } |> withVariable "POSTGRES_PASSWORD" (Some password)
    let mutable failed = false

    try
        try
            runOk launch (Path.Combine(outputDirectory, "fixture-create.log"))
                (podman [ "create"; "--rm"; "--cidfile"; cidfile; "--name"; name
                          "--label"; "org.canonflow.fixture=fsharp-playground"
                          "--publish"; "127.0.0.1::5432"; "--env"; "POSTGRES_PASSWORD"
                          "--env"; "POSTGRES_DB=" + database; "--pull=missing"; image ])
            let container = File.ReadAllText(cidfile).Trim()
            runOk host (Path.Combine(outputDirectory, "fixture-start.log")) (podman [ "start"; container ])

            // TCP excludes the temporary, socket-only server used for image initialization.
            let watch = Stopwatch.StartNew()
            let probe = podman [ "exec"; container; "pg_isready"; "-h"; "127.0.0.1"; "-U"; "postgres"; "-d"; database ]
            let mutable ready = false
            while not ready && watch.Elapsed < TimeSpan.FromSeconds(60.) do
                let result = capture host 5 None probe
                ready <- result.ExitCode = 0 && not result.TimedOut
                if not ready then Thread.Sleep(250)
            if not ready then invalidOp "The PostgreSQL fixture did not accept connections within 60 seconds."

            let binding = output host (podman [ "port"; container; "5432/tcp" ])
            let prefix = "127.0.0.1:"
            if not (binding.StartsWith(prefix, StringComparison.Ordinal)) then
                invalidOp ("Unexpected PostgreSQL port mapping: " + binding)
            let port =
                match Int32.TryParse(binding.AsSpan(prefix.Length)) with
                | true, port when port > 0 && port <= 65535 -> port
                | _ -> invalidOp ("Unexpected PostgreSQL port mapping: " + binding)
            let connection =
                $"Host=127.0.0.1;Port={port};Database={database};Username=postgres;Password={password};Timeout=5;Command Timeout=5"
            let tests =
                { host with Secrets = connection :: password :: host.Secrets }
                |> withVariable "FSPLAYGROUND_POSTGRES" (Some connection)

            writeJson (Path.Combine(outputDirectory, "fixture.json"))
                {| runtime = "Podman"; version = podmanVersion; rootless = true; image = image; binding = binding |}
            work { Container = container; Host = host; Tests = tests }
        with _ ->
            failed <- true
            reraise ()
    finally
        try
            if File.Exists(cidfile) then
                run host (Path.Combine(outputDirectory, "fixture-remove.log")) [ 0 ] 30
                    (podman [ "rm"; "--ignore"; "--force"; "--volumes"; "--cidfile"; cidfile ])
                |> ignore
        with error when failed ->
            eprintfn "Fixture cleanup also failed. %s" error.Message
        temporary.Delete(recursive = true)

let replaySchemas fixture outputDirectory =
    let root = fixture.Host.Directory
    let enterprise = Path.Combine(root, "samples/10-enterprise")
    let paths =
        Array.append
            (Workspace.filesUnder "01-schema.sql" enterprise |> Seq.sort |> Seq.toArray)
            [| Path.Combine(enterprise, "schema.sql") |]

    let executeSql database text =
        capture fixture.Host 300 (Some text)
            (podman [ "exec"; "-i"; fixture.Container; "psql"; "-X"; "-v"; "ON_ERROR_STOP=1"
                      "-U"; "postgres"; "-d"; database ])

    let writeSqlLog filename result =
        let path = Path.Combine(outputDirectory, filename)
        File.WriteAllText(path, result.Output + result.Error)
        sha256 path

    let schemas =
        paths |> Array.mapi (fun index path ->
            let database = $"fsplayground_schema_{index}"
            output fixture.Host (podman [ "exec"; fixture.Container; "createdb"; "-U"; "postgres"; database ]) |> ignore
            let result = executeSql database (File.ReadAllText(path))
            {| path = Workspace.relativeFrom root path
               sha256 = sha256 path
               exitCode = result.ExitCode
               timedOut = result.TimedOut
               logSha256 = writeSqlLog $"schema-{index}.log" result |})

    writeJson (Path.Combine(outputDirectory, "schemas.json")) {| image = image; schemas = schemas |}
    if schemas |> Array.exists (fun item -> item.timedOut || item.exitCode <> 0) then
        invalidOp "One or more schema replays failed. Inspect schemas.json."

    match schemas |> Array.tryFindIndex (fun item -> item.path.StartsWith("samples/10-enterprise/webuy-core/", StringComparison.Ordinal)) with
    | None -> invalidOp "The Webuy schema is required for its constraint probes."
    | Some index ->
        let assertions = Path.Combine(root, "eng/webuy-constraints.sql")
        let checkedSql = executeSql $"fsplayground_schema_{index}" (File.ReadAllText(assertions))
        writeJson (Path.Combine(outputDirectory, "webuy-constraints.json"))
            {| assertionsSha256 = sha256 assertions
               exitCode = checkedSql.ExitCode
               timedOut = checkedSql.TimedOut
               logSha256 = writeSqlLog "webuy-constraints.log" checkedSql
               scope = "10 rejection probes and valid inventory/order/rating writes" |}
        if checkedSql.TimedOut || checkedSql.ExitCode <> 0 then invalidOp "Webuy SQL behavior probes failed."
