module FunnySharp.Harness.Tests.LocGuardTests

open System
open System.IO
open Xunit
open FunnySharp.Harness
open FunnySharp.Harness.Proc
open FunnySharp.Harness.Tests.Support

let private runMain (argv: string list) : int * string * string =
    use stdout = new StringWriter()
    use stderr = new StringWriter()
    let exitCode = LocGuard.mainWith stdout stderr argv
    exitCode, stdout.ToString(), stderr.ToString()

let private runGit (root: string) (arguments: string list) =
    let result =
        runCaptureBounded (Some root) (InheritWith []) (TimeSpan.FromSeconds 30.0) "git" arguments

    if result.ExitCode <> 0 then
        failwithf "git %s failed: %s%s" (String.concat " " arguments) result.Stdout result.Stderr

let private writeLines (path: string) (count: int) =
    match Path.GetDirectoryName path with
    | null -> ()
    | dir -> Directory.CreateDirectory dir |> ignore

    let lines = Array.init count (fun i -> sprintf "// line %d" (i + 1))
    File.WriteAllText(path, String.concat "\n" lines + "\n")

type LocGuardTests() =

    [<Fact>]
    member _.ClassifiesHandWrittenSourcesIncludingCiDockerAndCompose() =
        Assert.True(LocGuard.isHandWrittenSource "src/FunnySharp/Option.cs")
        Assert.True(LocGuard.isHandWrittenSource ".harness/LocGuard.fs")
        Assert.True(LocGuard.isHandWrittenSource "build.fsx")
        Assert.True(LocGuard.isHandWrittenSource ".github/workflows/tooling.yml")
        Assert.True(LocGuard.isHandWrittenSource "docker-compose.yml")
        Assert.True(LocGuard.isHandWrittenSource "compose.yaml")
        Assert.True(LocGuard.isHandWrittenSource "Dockerfile")
        Assert.True(LocGuard.isHandWrittenSource "deploy/Dockerfile.ci")
        Assert.True(LocGuard.isHandWrittenSource "Containerfile")
        Assert.True(LocGuard.isHandWrittenSource ".gitleaks.toml")
        Assert.True(LocGuard.isHandWrittenSource "global.json")

    [<Fact>]
    member _.ExcludesGeneratedLockfilesFixturesAndFrozenArchives() =
        Assert.False(LocGuard.isHandWrittenSource "obj/Debug/net10.0/Generated.cs")
        Assert.False(LocGuard.isHandWrittenSource "src/Foo/bin/Release/Foo.cs")
        Assert.False(LocGuard.isHandWrittenSource "src/Foo/Bar.g.cs")
        Assert.False(LocGuard.isHandWrittenSource "src/Foo/Bar.generated.fs")
        Assert.False(LocGuard.isHandWrittenSource ".harness/packages.lock.json")
        Assert.False(LocGuard.isHandWrittenSource "tests/FunnySharp.Harness.Tests/fixtures/ci-gate/code-failure.json")
        Assert.False(LocGuard.isHandWrittenSource "eng/evaluation/results/study-1/Evaluation.fs")
        Assert.False(LocGuard.isHandWrittenSource "eng/evaluation/studies/study-1/Evaluation.fs")
        Assert.False(LocGuard.isHandWrittenSource "docs/audits/goal-24-resolution/findings.json")

    [<Fact>]
    member _.FileAtHardCapPassesAndFileOverHardCapFails() =
        use temp = new TempDirectory()
        runGit temp.Path [ "init"; "-q" ]
        writeLines (Path.Combine(temp.Path, "src", "AtCap.cs")) LocGuard.HardCap

        let passCode, passOut, _ = runMain [ "--repository-root"; temp.Path ]
        Assert.Equal(0, passCode)
        Assert.Contains("OK:", passOut)

        writeLines (Path.Combine(temp.Path, "src", "OverCap.cs")) (LocGuard.HardCap + 1)

        let failCode, _, failErr = runMain [ "--repository-root"; temp.Path ]
        Assert.Equal(1, failCode)
        Assert.Contains("src/OverCap.cs: 1001 lines (cap 1000)", failErr)
        Assert.Contains("FAIL:", failErr)

    [<Fact>]
    member _.CiWorkflowDockerAndComposeOverHardCapFail() =
        use temp = new TempDirectory()
        runGit temp.Path [ "init"; "-q" ]
        writeLines (Path.Combine(temp.Path, ".github", "workflows", "ci.yml")) (LocGuard.HardCap + 1)
        writeLines (Path.Combine(temp.Path, "Dockerfile")) (LocGuard.HardCap + 2)
        writeLines (Path.Combine(temp.Path, "docker-compose.yml")) (LocGuard.HardCap + 3)

        let code, _, stderr = runMain [ "--repository-root"; temp.Path ]
        Assert.Equal(1, code)
        Assert.Contains(".github/workflows/ci.yml: 1001 lines (cap 1000)", stderr)
        Assert.Contains("Dockerfile: 1002 lines (cap 1000)", stderr)
        Assert.Contains("docker-compose.yml: 1003 lines (cap 1000)", stderr)

    [<Fact>]
    member _.FrozenArchiveOverHardCapIsExemptWhileMaintainedSourceStillScanned() =
        use temp = new TempDirectory()
        runGit temp.Path [ "init"; "-q" ]
        writeLines (Path.Combine(temp.Path, "src", "Small.fs")) 10
        writeLines (Path.Combine(temp.Path, "eng", "evaluation", "results", "snap", "Evaluation.fs")) 1109
        writeLines (Path.Combine(temp.Path, "eng", "evaluation", "studies", "snap", "Evaluation.fs")) 1105

        let code, stdout, stderr = runMain [ "--repository-root"; temp.Path ]
        Assert.Equal(0, code)
        Assert.Contains("OK: 1 hand-written source file(s) checked", stdout)
        Assert.Equal("", stderr)

    [<Fact>]
    member _.RepositoryPassesLocGuard() =
        match LocGuard.checkRepository (repositoryRoot ()) with
        | Error message -> Assert.Fail message
        | Ok(scanned, findings) ->
            Assert.True(scanned > 50, sprintf "expected > 50 scanned hand-written source files, got %d" scanned)
            Assert.Equal<string list>([], findings |> List.map LocGuard.formatFinding)
