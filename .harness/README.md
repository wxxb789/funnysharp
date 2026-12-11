# .harness/ — F# development harness

Development-only tooling for FunnySharp. Root `build.fsx` stays at the repository root as the
single entrypoint; it `#load`s these modules and dispatches every pipeline:

```bash
dotnet fsi build.fsx -- -p <pipeline> [args]
dotnet fsi build.fsx -- --help
```

Nothing here ships: `.harness/FunnySharp.Harness.fsproj` is a non-packable library
(`IsPackable=false`, explicit `<Compile Include="..." />`, no default compile globs).

## Layout

| Path | Role |
| --- | --- |
| `*.fs` | One tool per module (`CheckTooling.fs`, `CiGate.fs`, `Performance.fs`, ...) |
| `FunnySharp.Harness.fsproj` | Compiled library used by `tests/FunnySharp.Harness.Tests/` |
| `packages.lock.json` | Locked restore for the harness project |
| `release-protocol.json` | Release step order and modes read by `ReleaseProtocol.fs` |
| `waivers/large-tracked-files.allowlist` | Exact legacy paths exempt from the 1 MiB guard |
| `Directory.Build.props` | Imports the repository props and pins `FSharpCore` |

`eng/` keeps `evaluation/`, `api-baseline/`, `performance/` and `next-stage-inventory/` because
frozen studies, baselines and manifests stay at their historical paths.

## Commands

```bash
dotnet fsi build.fsx -- -p check-tooling       # CI tooling job: harness build, docs snippets, action pins, file sizes
dotnet fsi build.fsx -- -p verify-tooling      # contributor pre-check (restore/build/test/examples/format/docs)
dotnet fsi build.fsx -- -p check-ci-results    # classify the matrix and product job results
dotnet fsi build.fsx -- -p verify-api-baseline
dotnet fsi build.fsx -- -p verify-docs-snippets
dotnet fsi build.fsx -- -p verify-performance -ReceiptDirectory <dir>
dotnet fsi build.fsx -- -p release -AttemptId <id> [-SkipBenchmarks]
dotnet test tests/FunnySharp.Harness.Tests/FunnySharp.Harness.Tests.fsproj
```

Pipelines locate the repository root from the harness/assembly location or the current directory;
run inside a checkout. `--repository-root` (or `-RepositoryRoot`) overrides detection on pipelines
that accept it.

## Statuses and waivers

- `check-tooling` stops at the first failing check, prints `PASS <id>` / `FAIL <id>` lines and
  exits `0` (pass), `1` (check failure) or `2` (usage/environment failure).
- Missing prerequisites fail with an error and a non-zero exit; checks never silently skip.
- Waivers are committed exceptions only: `waivers/large-tracked-files.allowlist` lists exact legacy
  paths above the 1 MiB guard. Review the list when a listed file is deleted.

## CI wiring

- `.github/workflows/tooling.yml` calls `-p check-tooling` on the OS matrix and
  `-p check-ci-results` in the aggregate `tooling-gate`; it never restates individual checks.
- `.github/workflows/release.yml` is manual dispatch only and calls `-p release`.
- Harness self-tests run in the `product` job's solution test run.

## Platform limits

- Windows captured builds pass `-nr:false` and `-p:UseSharedCompilation=false`; children run as
  argv arrays (never a shell) and executables resolve through `PATHEXT`.
- Timing is directional until a fixed-hardware runner exists; allocation budgets still block.
- Historical evidence under `docs/evidence/`, `docs/goals/archive/`, `docs/plans/` and
  `eng/evaluation/` is read-only and may mention the retired `eng/harness/` path.
