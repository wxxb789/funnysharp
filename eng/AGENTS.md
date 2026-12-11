# eng/ — Development Tools

Shipping code is C#; the F# harness is development-only. The harness sources now live in
`.harness/`; this directory keeps the inputs it reads that must stay at their historical paths.

## Ownership

- Root `build.fsx` owns FSI orchestration and loads `.harness/*.fs` directly.
- `.harness/FunnySharp.Harness.fsproj` is a testable library, not an executable.
- `.harness/Cli.fs` owns argument transforms; `.harness/release-protocol.json` owns release order.
- `.harness/ReleaseRun.fs` executes commands. Git owns source revision/change identity.
- `.harness/Compatibility.fs` owns package-only consumer checks.
- `.harness/ApiBaseline.fs` owns public API reflection and baseline comparison; `api-baseline/`
  holds the committed baselines.
- `.harness/Performance.fs` checks allocation budgets; `.harness/PerformanceDocs.fs` renders
  tables; `performance/` holds the policy and observation manifests.
- `.harness/Evaluation.fs` runs task oracles; `evaluation/` holds tasks and historical studies.
- `.harness/CheckTooling.fs` owns the `check-tooling` pipeline; `.harness/CiGate.fs` owns
  `check-ci-results` and classifies runner cancellation apart from code failures.
- `.harness/MsBuild.fs` owns the captured-build pipe guards (`-nr:false`,
  `-p:UseSharedCompilation=false`, `MSBUILDDISABLENODEREUSE=1`).
- Harness tests live in `../tests/FunnySharp.Harness.Tests/`.

See `../.harness/README.md` for layout, commands and waivers, `../docs/harness.md` for the
available pipelines and `../docs/release-readiness.md`
for release requirements. There is no independent release audit, provenance
transport, frozen replay, XML identity-binding or offline packet-verification layer.

## Rules

- Use Git for revisions and tracked change detection. Do not calculate or verify
  SHA file fingerprints, receipt/log hashes, or package/binary checksums.
- Preserve locked NuGet restore, compiler diagnostics, allocation budgets, semantic
  tests and package trust-boundary checks. They test behavior, not identity ceremony.
- Heavy checks (package/platform/AOT, the full pre-check/release, platform consumers and benchmarks) are manual only; never auto-trigger them in Agent iterations. The automatic PR gate runs only the solution build and unit tests.
- Run focused checks for changed behavior. Add controlled failing cases where they
  prove the checker rejects a real failure, not a changed receipt literal.
- `tooling-gate` gates ordinary PR merges; only manual `release.yml` contexts gate release acceptance.
- Benchmarks run locally; CI uses `release -SkipBenchmarks`.
- Historical evidence and frozen studies are read-only records, not current gates.
- Performance policy is editorially owned; the verifier never changes budgets.
- F# warnings fail builds. `dotnet format` covers C# only.

## Commands

```bash
dotnet fsi build.fsx -- -p verify-tooling
dotnet fsi build.fsx -- -p check-tooling
dotnet fsi build.fsx -- -p check-ci-results -ProductResult <result> -ToolingResult <result> -Repository <owner/repo> -RunId <id>
dotnet fsi build.fsx -- -p verify-api-baseline
dotnet fsi build.fsx -- -p verify-docs-snippets
dotnet fsi build.fsx -- -p verify-performance -ReceiptDirectory <results>
dotnet fsi build.fsx -- -p release -AttemptId <id> -SkipBenchmarks
```
