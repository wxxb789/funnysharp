# CI Workflows

- `tooling.yml`: push/PR automatic checks — incremental harness build,
  documentation snippets, Git action pins and the 1 MiB tracked-file guard on the
  matrix, plus one `product` job that calls `-p product` to build the solution and
  run every unit-test project. Its aggregate `tooling-gate` is the required check
  for ordinary PR merges.
  Pull requests run ubuntu and windows; macOS also runs on pushes to main and manual
  dispatch. The gate requires ubuntu and windows success, and treats a macOS leg
  cancelled before any runner picked it up as runner unavailability rather than a
  failure; a macOS leg that ran and failed still blocks the merge.
- `release.yml`: **manual workflow_dispatch only** — canonical package build,
  full tests, platform consumers, trimming and AOT. Benchmarks are not run in CI.

Heavy tests and benchmarks require explicit human selection. Agents do not trigger
these workflows or full checks as part of routine development iterations.

Remote actions retain full Git commit references. Commands execute through
`dotnet fsi build.fsx -- -p <pipeline>`; FSI loads modules without a bootstrap build.
Keep log upload for troubleshooting; no custom hash verification.

Default-branch merge rules require only `tooling-gate`, bound to GitHub Actions,
with strict up-to-date checks and zero bypass actors. Verify the remote ruleset;
local YAML edits do not change branch protection.

Manual release contexts `release / win-x64`, `release / linux-x64`, and
`release / osx-arm64` must pass for release acceptance. They are not required
checks for ordinary PR merges.
