# FSharpAssay.Playground

A practical F# corpus for agents to inspect, change and verify: enterprise domain
models lifted from [Canonflow.Samples](https://github.com/ArunNotFound/Canonflow.Samples),
functional patterns, bounded concurrency, and a real PostgreSQL/HTTP wallet.
It consumes an independently packaged, pinned
[FsAssay](https://github.com/CanonFlow-Assay/FSharpAssay) tool.

The import retains **560 authored sample files and all 24 original F# projects**.
Thirteen added sample and test projects and one F# tooling project bring the
checked solution to **38 projects**, all targeting
`net11.0`. The previous
Foundation playground's 32 files remain under `historical/legacy-playground`.
Dependency and build payloads were omitted; both upstream checkouts were preserved.

## Start here

The [native sample catalogue](cross-playground/README.md) has 28 paired sample
groups and 98 shared behavior cases (106 total parity tests per repository with
paired `WALLET-LIMIT-001` boundary, bounded and `FsCheck`-seeded command-history
model, multi-wallet conservation, and shrinker tests). Each playground runs those
cases through its own domain code. The catalogue also links to the pinned source archives.

| Location | What an agent can learn or exercise |
|---|---|
| `samples/10-enterprise` | Airline, banking, hospital, trading, gatepass, clubs, messaging, commerce and wallet domains; SQL constraints, transitions, generated validators and adversarial inputs. |
| `samples/20-functional-patterns` | Smart constructors, DUs, validation accumulation, function capabilities, audit data, units of measure, recursive data, event folds, active patterns and bounded task orchestration. |
| `samples/40-wallet` | Typed debit validation, pure immutable wallet state replay/rejection transitions, parameterized PostgreSQL transactions, concurrent balance protection, replay intent checks, transactional outbox and bounded loopback HTTP. |
| `samples/50-decision-assist` | Typed offline advice, shared `describe` (`assay-decision-describe/1.0`) and versioned `decide` (`assay-decision-request/1.0` -> `assay-decision-response/1.0`) with native receipt binding, and `gauntlet` CRAP/clone/boundary/mutant evaluation driven by executed real-wallet and parity-wallet mutations. |
| `samples/native-parity` | Native F# counterparts for the C# sample scenarios, including the payout state machine. |
| `tests` | 106 native parity cases, 38 enterprise and boundary regressions, 14 pattern cases, 26 real wallet cases and 37 decision-routing, shared-contract, and gauntlet cases. All 14 imported .NET suites remain runnable. |
| `eng/Playground.Tooling` | F# commands for import checks, isolated package consumption, database qualification, FCS complexity/CRAP/clone analysis, MSBuild `Release` boundary fixtures, wallet mutation probes, cross-boundary `ContractAssay` OpenAPI 3.1 wire verification, and the unified 7-stage `dogfood` workflow. |
| `docs/evidence` | Actual red TRX, initial build/schema failures, the FsAssay alias ToolFailure, and disclosed mutation outcomes. |

Read [the scrutiny and implemented brainstorm](docs/scrutiny.md) for findings,
repairs, a CSharpAssay.Playground crosswalk and remaining gaps. Read
[qualification instructions](docs/qualification.md) for exact prerequisites,
commands, evidence scope and CI behavior.

## Run

Use exact .NET SDK **11.0.100** for the playground and its packaged FsAssay
producer. Qualification also uses Git for source identity and local rootless
Podman for PostgreSQL. `Playground.Tooling` pins `FSharp.Compiler.Service`
`43.13.404` for symbol complexity and normalized clone analysis, while
`Parity.Tests` and `Wallet.Tests` pin `coverlet.MTP` `10.1.0` for Cobertura
line and branch coverage.
The engine checkout must match `workflows/assay.json`.

```sh
dotnet run --project eng/Playground.Tooling -c Release -- provenance
dotnet run --project eng/Playground.Tooling -c Release -- prepare --engine ../FSharpAssay
dotnet run --project eng/Playground.Tooling -c Release -- qualify --output artifacts/qualification
dotnet run --project eng/Playground.Tooling -c Release -- mutations --output artifacts/mutations
dotnet run --project eng/Playground.Tooling -c Release -- dogfood --output artifacts/dogfood --paired-csharp ../CSharpAssay.Playground
```

Use a clean committed checkout for authority. While editing, add
`--development` to `qualify` to run the build, database and test checks on the
working tree. Each output directory must be new.

The database harness uses a disposable PostgreSQL 18.7 container with an ephemeral
password and a random loopback port. It removes the container by its exact ID.
The wallet is an educational API fixture. The FsAssay package is installed locally
from the pinned producer checkout.

## What the evidence means

The new acceptance cases test specific boundaries and effects. Imported suites
also contain dummy properties and generator checks; their passing counts do not
establish complete behavior. Generated reports and old “CERTIFIED” labels remain
historical material. The imported TypeScript clients and their former Jest
suite are preserved as provenance. Client execution, the original frontend,
generator execution, drift/migration SQL and historical ColdProof are outside
active qualification.

FsAssay currently admits **zero blocking and zero advisory rules**. `verify`
executes the registered acceptance suites and emits a four-state receipt, native
assessment, SARIF, Markdown and HTML. `check` leaves required tests unexecuted and
must remain Inconclusive. Experimental findings are observations, not a purity,
security or business certificate.

Qualification also records a separate standalone scan and a disposition for each
tracked F# file in `source-coverage.json`. Loose files that require missing project
context and scripts the producer cannot analyze appear as gaps in that inventory.

Exact original revisions and file hashes are in [the import manifest](docs/import-manifest.json).
Reviewed adaptations are in [the migration ledger](docs/migration-changes.json).
See [the retrospective](docs/retrospective.md) for the lessons and follow-up limits.

Apache-2.0; source attribution is retained in `NOTICE`.

## Estate evidence

Prepare the locally packaged producer at the revision in
`workflows/assay.json`. The estate reads the package-bound `verify` receipt
from the existing `qualify` lane. Use `source-coverage.json` for the
dispositions of tracked files outside the loaded project scope and the
separate `mutations` lane for wallet controls.
