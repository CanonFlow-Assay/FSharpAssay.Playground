# Reproducing qualification

Use Git and exact .NET SDK **11.0.100**. `global.json` disables SDK roll-forward.
The database and mutation runs require local rootless Podman. Dependency restore
and pulling the pinned PostgreSQL image require network access on a fresh host.
The tooling installs FsAssay from a locally built package into the playground.

```sh
git clone https://github.com/CanonFlow-Assay/FSharpAssay.git ../FSharpAssay
revision="$(dotnet run --project eng/Playground.Tooling -c Release -- producer-revision)"
git -C ../FSharpAssay fetch origin "$revision"
git -C ../FSharpAssay checkout --detach "$revision"
dotnet run --project eng/Playground.Tooling -c Release -- check-catalogue
dotnet run --project eng/Playground.Tooling -c Release -- provenance
dotnet run --project eng/Playground.Tooling -c Release -- prepare --engine ../FSharpAssay
dotnet run --project eng/Playground.Tooling -c Release -- qualify --output artifacts/qualification
dotnet run --project eng/Playground.Tooling -c Release -- mutations --output artifacts/mutations
dotnet run --project eng/Playground.Tooling -c Release -- dogfood --output artifacts/dogfood --paired-csharp ../CSharpAssay.Playground
```

Run from a clean committed playground checkout. Each output directory must be new.
`.producer`, `.packages`, `.tools`, artifacts, dependency installs and build outputs
are ignored. Add `--development` to `qualify` while editing to execute build,
legacy, schema, dependency and acceptance checks on the working tree.

`prepare` checks the producer SDK in the engine checkout. It rejects a dirty or
mismatched engine checkout, restores locked packages,
packs the CLI, installs through an isolated local feed and cache, and records
producer, archive and executable identities in `.packages/producer.json`.
The revision and archive hash distinguish the package from others labeled 1.0.4.
CI reads the same revision from `workflows/assay.json`.

`qualify` checks solution completeness, performs locked restore/build, runs all
14 imported .NET test projects, starts a disposable PostgreSQL 18.7 container,
replays 13 initial schemas in separate databases and executes SQL behavior probes.
It queries current NuGet advisories for all direct/transitive .NET dependencies and
rejects incomplete results or affected package entries. This is dated advisory
evidence; JavaScript dependency auditing and general application security are outside
that claim. It executes 37 enterprise and boundary, 14 pattern, 26 wallet, 31 decision-routing and
106 native parity cases. It then runs the packaged FsAssay `verify` and `check` against the root solution.

The root solution checks all 38 active projects for `net11.0`. The playground
and the packaged producer use SDK `11.0.100`. The FsAssay receipt must report
the .NET 11 runtime without a host roll-forward override.

The dogfood metrics include an advisory `fileReview` section. Start with the
named symbols that have unexercised branches. Use measured CRAP and cyclomatic
complexity to prioritize review. Unknown coverage remains visible. Review
matching mutation receipts and ask why the functions in each file change
together. The native verdict follows the locked authority policy.

`standalone.json` retains a separate `check --files` receipt for tracked F# files
outside the project scan. The standalone invocation has no project context or
required test execution. It can analyze self-contained `.fs` files. The current
producer skips `.fsx` and `.fsi`, and files needing unavailable context remain
compiler-incomplete. `source-coverage.json` accounts for every tracked source and
records which lane produced its disposition. The active project verdict is separate.

The fixture confirms that local Podman is rootless before creating a container.
It publishes a random loopback port and passes an ephemeral password through the
child environment. A `finally` block removes the exact container it created.
`fixture.json` and the process receipts record the runtime, image and exits.

`verify` must exit 0; `check` must exit 2 because required tests have not run in that
mode. The authority policy has **zero blocking and zero advisory admissions**.
Experimental findings remain observations; a passing receipt is bounded execution
and policy evidence, not a business or security certificate.

The 13 imported TypeScript clients and their 33 Jest cases remain in the import
ledger as historical inputs. Current qualification executes the native .NET
suites. It reports client execution outside its scope.

`mutations` builds isolated copies and runs unchanged tests against seven real-wallet
mutations plus five parity-wallet mutations. Its weak before-suite contains one
normalization test; the expanded suite contains all 26 wallet cases. Five behavioral
and HTTP-wire mutations should survive the weak suite and be killed by the expanded
suite. A wording mutation survives because the exact validation wording is outside
the registered contract. A syntax mutation is invalid when the build reports an F#
compiler error. `decision-input.json` records executed counts and the current source
check. The F# Decision Assist executable uses that input to write offline advice to
`decision.json`. Logs, TRX and source hashes remain in the output directory. See [Decision Assist status](decision-assist.md).

CI uploads raw receipts, reports, TRX and logs for its exact checkout. Local evidence
under `artifacts/` is intentionally untracked. Historical red evidence is retained
in `docs/evidence/`; its candidate identities refer to the local import baseline,
not a claim about the final published candidate.
