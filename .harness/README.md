# .harness/ — F# development harness

Development-only tooling for FunnySharp. Root `build.fsx` (<= 30 LOC) stays at the
repository root as the thin dispatcher into the compiled harness executable:

```bash
dotnet fsi build.fsx -- -p <pipeline> [args]
dotnet fsi build.fsx -- --help
```

Nothing here ships: `.harness/FunnySharp.Harness.fsproj` sets `IsPackable=false` with
explicit `<Compile Include="..." />`, and `CompatibilitySpec.validatePackage` plus
`InvocationTests` prove zero `.harness/` entries exist in packed `.nupkg` artifacts.

## Layout

| Path | Role |
| --- | --- |
| `Cli.fs`, `Program.fs` | Pipeline registry, argument parsing, and CLI entrypoint |
| `Proc.fs`, `MsBuild.fs`, `Repo.fs`, `Output.fs` | Shared subprocess tree-kill, MSBuild guards, 8.3 long-path root resolution |
| `CheckTooling.fs`, `ActionPins.fs`, `FileSizes.fs`, `LocGuard.fs`, `LineEndings.fs`, `LockfileHygiene.fs`, `Secrets.fs` | Lightweight CI tooling gate and repository-wide guards |
| `Evaluation{,Common,PrepFeed,Verify,Aggregate}.fs` | Coding-evaluation subcommands split along natural seams |
| `FunnySharp.Harness.fsproj` + `packages.lock.json` | Compiled non-packable harness binary and locked restore |
| `release-protocol.json` | Release step order and modes read by `ReleaseProtocol.fs` |
| `waivers/large-tracked-files.allowlist` | Exact legacy paths exempt from the 1 MiB guard (stale entries fail closed) |

## Commands

```bash
dotnet fsi build.fsx -- -p check-tooling [--list] [--json]  # CI tooling gate
dotnet fsi build.fsx -- -p product                          # CI product gate: Release build + unit tests
dotnet fsi build.fsx -- -p verify-tooling [--json]          # contributor pre-check
dotnet fsi build.fsx -- -p check-ci-results                 # classify matrix & product jobs
dotnet fsi build.fsx -- -p check-action-pins                # YamlDotNet SHA-pin guard
dotnet fsi build.fsx -- -p check-file-sizes                 # 1 MiB + stale-waiver guard
dotnet fsi build.fsx -- -p check-loc                        # 1,000 LOC hand-written source guard
dotnet fsi build.fsx -- -p check-line-endings               # LF / EOL hygiene guard
dotnet fsi build.fsx -- -p check-lockfiles                  # corporate-feed & sha1- guard
dotnet fsi build.fsx -- -p check-secrets                    # gitleaks (.gitleaks.toml) scan
dotnet fsi build.fsx -- -p verify-docs-snippets
dotnet fsi build.fsx -- -p verify-api-baseline
dotnet fsi build.fsx -- -p release -AttemptId <id> [-SkipBenchmarks]
dotnet test --project tests/FunnySharp.Harness.Tests/FunnySharp.Harness.Tests.fsproj
```

Root resolution starts from `__SOURCE_DIRECTORY__` / harness location with Windows 8.3
short-path expansion (`GetLongPathNameW`), so pipelines work from root, subdirs, or `$TEMP`.

## Statuses and waivers

- `check-tooling` runs all checks in declared order, prints slowest-first timings, supports
  `--list` and `--json` (`schema_version: 1`), and ends with `GATE: PASS`,
  `GATE: PASS (partial: ...)` or `GATE: FAIL`. Exit codes: `0` pass, `1` failure, `2` usage/setup.
- `check-secrets` requires committed `.gitleaks.toml` (fail closed if missing), returns
  `SKIP` locally when `gitleaks` is absent from `PATH`, and `FAIL` when `CI=true`.
- `waivers/large-tracked-files.allowlist` fails closed on both unlisted oversized files and
  stale entries that no longer match an oversized tracked file.

## CI wiring

- `.github/workflows/tooling.yml` calls `-p check-tooling` on the OS matrix and
  `-p product` in `product`; `tooling-gate` calls `-p check-ci-results`;
  `ToolingWorkflowParityTests` validates both
  `tooling.yml` and `release.yml` via `YamlDotNet` (incl. 100% SHA-pinned `uses:`).
- `.github/workflows/release.yml` is `workflow_dispatch` only and calls `-p release` and
  `-p compatibility`. Harness self-tests run in the `product` job's solution test run.

## Platform limits

- Captured and streaming `dotnet` builds pass MSBuild node-reuse guards (`-nr:false` on
  build/publish/pack, `-p:UseSharedCompilation=false`, `MSBUILDDISABLENODEREUSE=1`),
  `CreateNoWindow = true`, and bounded timeouts with process-tree `Kill(true)`.
- Timing is directional until a fixed-hardware runner exists; allocation budgets still block.
- Historical evidence under `docs/{audits,reviews,release-evidence,performance-evidence,next-stage}/`
  and `eng/evaluation/{results,studies}/` is frozen read-only provenance.
