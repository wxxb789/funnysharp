module FunnySharp.Harness.Tests.FileSizesTests

open System
open System.IO
open Xunit
open FunnySharp.Harness.FileSizes
open FunnySharp.Harness.Proc
open FunnySharp.Harness.Tests.Support

let private runMain (argv: string list) : int * string * string =
    use stdout = new StringWriter()
    use stderr = new StringWriter()
    let exitCode = mainWith stdout stderr argv
    exitCode, stdout.ToString(), stderr.ToString()

let private runGit (root: string) (arguments: string list) =
    let result = runCaptureIn (Some root) "git" arguments |> Async.RunSynchronously

    if result.ExitCode <> 0 then
        failwithf "git %s failed: %s%s" (String.concat " " arguments) result.Stdout result.Stderr

let private writeAllowlist (root: string) (lines: string list) =
    let path = Path.Combine(root, AllowlistRelativePath)
    match Path.GetDirectoryName path with
    | null -> ()
    | directory -> Directory.CreateDirectory directory |> ignore
    File.WriteAllText(path, String.concat "\n" lines + "\n")

let private initializeRepository (root: string) =
    runGit root [ "init"; "-q" ]
    writeAllowlist root [ "# no legacy files in this fixture" ]

let private commitFixture (root: string) =
    runGit
        root
        [ "-c"; "user.name=Fixture"; "-c"; "user.email=fixture@example.invalid"; "commit"; "-q"; "-m"; "fixture" ]

type FileSizeRuleTests() =

    [<Fact>]
    member _.ParseAllowlistIgnoresCommentsAndBlankLines() =
        let allowlist = parseAllowlist "# comment\n\nlegacy/one.bin\r\n# second comment\nlegacy\\two.bin\n"
        Assert.Equal<Set<string>>(Set.ofList [ "legacy/one.bin"; "legacy/two.bin" ], allowlist)

    [<Fact>]
    member _.FileAtTheLimitIsAccepted() =
        let files: TrackedFile list = [ { Path = "docs/exact.bin"; Size = MaxTrackedBytes } ]
        Assert.Empty(findViolations Set.empty files)

    [<Fact>]
    member _.NewFileAboveTheLimitFails() =
        let files: TrackedFile list = [ { Path = "docs/new-evidence.bin"; Size = MaxTrackedBytes + 1L } ]
        let findings = findViolations Set.empty files
        Assert.Equal(1, findings.Length)
        Assert.Equal("docs/new-evidence.bin", findings.[0].Path)
        Assert.Contains("above the", violationMessage findings.[0])

    [<Fact>]
    member _.AllowlistedLegacyFilePasses() =
        let files: TrackedFile list = [ { Path = "docs/legacy/evidence.bin"; Size = MaxTrackedBytes * 2L } ]
        Assert.Empty(findViolations (Set.ofList [ "docs/legacy/evidence.bin" ]) files)

    [<Fact>]
    member _.RepositoryWithANewOversizedFileFails() =
        use repository = new TempDirectory()
        initializeRepository repository.Path
        File.WriteAllText(Path.Combine(repository.Path, "small.txt"), "small")

        File.WriteAllBytes(
            Path.Combine(repository.Path, "new-evidence.bin"),
            Array.zeroCreate (int MaxTrackedBytes + 1)
        )

        runGit repository.Path [ "add"; "--all" ]
        commitFixture repository.Path

        let exitCode, _, stderr = runMain [ "--repository-root"; repository.Path ]
        Assert.Equal(1, exitCode)
        Assert.Contains("new-evidence.bin", stderr)
        Assert.Contains("FAIL:", stderr)

    [<Fact>]
    member _.RepositoryWithinTheLimitPasses() =
        use repository = new TempDirectory()
        initializeRepository repository.Path
        File.WriteAllText(Path.Combine(repository.Path, "small.txt"), "small")
        runGit repository.Path [ "add"; "--all" ]
        commitFixture repository.Path

        let exitCode, stdout, _ = runMain [ "--repository-root"; repository.Path ]
        Assert.Equal(0, exitCode)
        Assert.Contains("OK:", stdout)

    [<Fact>]
    member _.MissingAllowlistIsAnEnvironmentFailure() =
        use repository = new TempDirectory()
        runGit repository.Path [ "init"; "-q" ]

        let exitCode, _, stderr = runMain [ "--repository-root"; repository.Path ]
        Assert.Equal(2, exitCode)
        Assert.Contains(AllowlistRelativePath, stderr)

    [<Fact>]
    member _.UnbornHeadIsAnEnvironmentFailure() =
        use repository = new TempDirectory()
        initializeRepository repository.Path

        let exitCode, _, stderr = runMain [ "--repository-root"; repository.Path ]
        Assert.Equal(2, exitCode)
        Assert.Contains("HEAD", stderr)

    [<Fact>]
    member _.NonAsciiOversizedPathFails() =
        use repository = new TempDirectory()
        initializeRepository repository.Path
        let name = "new-évidence.bin"
        File.WriteAllBytes(Path.Combine(repository.Path, name), Array.zeroCreate (int MaxTrackedBytes + 1))
        runGit repository.Path [ "add"; "--all" ]
        commitFixture repository.Path

        let exitCode, _, stderr = runMain [ "--repository-root"; repository.Path ]
        Assert.Equal(1, exitCode)
        Assert.Contains(name, stderr)

    [<Fact>]
    member _.StaleAllowlistEntriesAreDetectedForMissingOrShrunkFiles() =
        let allowlist = Set.ofList [ "docs/still-large.bin"; "docs/shrunk.bin"; "docs/deleted.bin" ]
        let files: TrackedFile list =
            [ { Path = "docs/still-large.bin"; Size = MaxTrackedBytes + 1L }
              { Path = "docs/shrunk.bin"; Size = MaxTrackedBytes } ]

        Assert.Equal<string list>([ "docs/deleted.bin"; "docs/shrunk.bin" ], findStaleAllowlistEntries allowlist files)

    [<Fact>]
    member _.RepositoryWithStaleAllowlistEntryFailsClosed() =
        use repository = new TempDirectory()
        initializeRepository repository.Path
        writeAllowlist repository.Path [ "deleted-legacy.bin"; "shrunk-legacy.bin" ]
        File.WriteAllText(Path.Combine(repository.Path, "shrunk-legacy.bin"), "now tiny")
        runGit repository.Path [ "add"; "--all" ]
        commitFixture repository.Path

        let exitCode, _, stderr = runMain [ "--repository-root"; repository.Path ]
        Assert.Equal(1, exitCode)
        Assert.Contains("deleted-legacy.bin", stderr)
        Assert.Contains("shrunk-legacy.bin", stderr)
        Assert.Contains("stale waiver", stderr)
