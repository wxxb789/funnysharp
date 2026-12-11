module FunnySharp.Harness.Tests.CheckToolingTests

open System
open System.IO
open Xunit
open FunnySharp.Harness.Proc
open FunnySharp.Harness.Repo
open FunnySharp.Harness.CheckTooling
open FunnySharp.Harness.Tests.Support

let private samePath (expected: string) (actual: string) : bool =
    String.Equals(Path.GetFullPath expected, Path.GetFullPath actual, System.StringComparison.OrdinalIgnoreCase)

/// One fake runner that records the check names and serves configured exit codes.
type private Fixture() =
    let temp = new TempDirectory()
    let calls = ResizeArray<string>()
    do File.WriteAllText(Path.Combine(temp.Path, "FunnySharp.slnx"), "<Solution />")

    member _.Root = temp.Path

    member _.Calls = List.ofSeq calls

    member _.Run(argv: string list, outcome: string -> int) =
        use stdout = new StringWriter()
        use stderr = new StringWriter()

        let runner root name _command =
            calls.Add name
            Assert.True(samePath (repositoryRoot ()) root, sprintf "expected the harness checkout root, got '%s'" root)
            { ExitCode = outcome name
              Stdout = "output from " + name
              Stderr = "" }

        let code = mainWith stdout stderr temp.Path argv runner
        code, stdout.ToString(), stderr.ToString()

    interface System.IDisposable with
        member _.Dispose() = (temp :> System.IDisposable).Dispose()

type CommandShapeTests() =
    let expectedNames =
        [ "harness-build"; "verify-docs-snippets"; "check-action-pins"; "check-file-sizes" ]

    [<Fact>]
    member _.PipelineRunsTheToolingJobScopeInOrder() =
        let names =
            commands (repositoryRoot ())
            |> List.map fst

        Assert.Equal<string list>(expectedNames, names)

    [<Fact>]
    member _.HarnessBuildCarriesTheLockedRestoreAndPipeGuards() =
        let exe, args =
            commands (repositoryRoot ())
            |> List.find (fun (name, _) -> name = "harness-build")
            |> snd
            |> function
                | ChildProcess(exe, args) -> exe, args
                | Verifier _ -> failwith "harness-build must be a captured child process"

        Assert.Equal("dotnet", exe)

        Assert.Equal<string list>(
            [ "build"
              "-nr:false"
              "-p:UseSharedCompilation=false"
              "eng/harness/FunnySharp.Harness.fsproj"
              "-p:RestoreLockedMode=true" ],
            args
        )

    [<Fact>]
    member _.VerifierArgumentsMatchTheDirectCommands() =
        let root = repositoryRoot ()

        Assert.Equal<string list>(
            [ "--verbose"; "--repository-root"; root ],
            verifierArguments "check-action-pins" root
        )

        Assert.Equal<string list>(
            [ "--repository-root"; root ],
            verifierArguments "verify-docs-snippets" root
        )

        Assert.Equal<string list>(
            [ "--repository-root"; root ],
            verifierArguments "check-file-sizes" root
        )

    [<Fact>]
    member _.RepositoryGuardsAreInProcessVerifiers() =
        let verifierNames =
            commands (repositoryRoot ())
            |> List.choose (fun (name, command) ->
                match command with
                | Verifier _ -> Some name
                | ChildProcess _ -> None)

        Assert.Equal<string list>(
            [ "verify-docs-snippets"; "check-action-pins"; "check-file-sizes" ],
            verifierNames
        )

type PipelineTests() =
    [<Fact>]
    member _.AllChecksPassExitsZero() =
        use fixture = new Fixture()
        let code, stdout, _ = fixture.Run([], fun _ -> 0)
        Assert.Equal(0, code)
        Assert.Equal<string list>(
            [ "harness-build"; "verify-docs-snippets"; "check-action-pins"; "check-file-sizes" ],
            fixture.Calls
        )

        for name in fixture.Calls do
            Assert.Contains("PASS " + name, stdout)

        Assert.Contains("check-tooling passed.", stdout)

    [<Fact>]
    member _.FirstFailureStopsThePipelineAndPrintsItsTail() =
        use fixture = new Fixture()

        let code, stdout, stderr =
            fixture.Run([], fun name -> if name = "verify-docs-snippets" then 3 else 0)

        Assert.Equal(1, code)
        Assert.Equal<string list>([ "harness-build"; "verify-docs-snippets" ], fixture.Calls)
        Assert.Contains("FAIL verify-docs-snippets (exit code 3)", stdout)
        Assert.Contains("check-tooling failed at 'verify-docs-snippets'.", stdout)
        Assert.Contains("--- verify-docs-snippets output (last 20 lines) ---", stderr)
        Assert.Contains("output from verify-docs-snippets", stderr)

    [<Fact>]
    member _.UnknownArgumentIsUsageFailure() =
        use fixture = new Fixture()
        let code, _, stderr = fixture.Run([ "--unknown" ], fun _ -> 0)
        Assert.Equal(2, code)
        Assert.Contains("check-tooling: error: unrecognized argument: --unknown", stderr)
        Assert.Empty(fixture.Calls)

    [<Fact>]
    member _.ResolvesTheCheckoutFromAForeignWorkingDirectory() =
        use orphan = new TempDirectory()
        use stdout = new StringWriter()
        use stderr = new StringWriter()
        let mutable seen = None

        let code =
            mainWith stdout stderr orphan.Path [] (fun root _ _ ->
                seen <- Some root
                { ExitCode = 0; Stdout = ""; Stderr = "" })

        Assert.Equal(0, code)
        Assert.True(Path.GetFullPath orphan.Path <> Path.GetFullPath(repositoryRoot ()))

        match seen with
        | Some root -> Assert.True(samePath (repositoryRoot ()) root)
        | None -> Assert.Fail "the pipeline did not resolve a repository root"

        Assert.Contains("check-tooling passed.", stdout.ToString())

    [<Fact>]
    member _.HarnessLocationResolvesTheCheckout() =
        match tryFindRootFromHarnessLocation () with
        | Some root -> Assert.True(samePath (repositoryRoot ()) root)
        | None -> Assert.Fail "the harness location did not resolve a repository root"

    [<Fact>]
    member _.ProductionRunnerCapturesInProcessVerifierOutput() =
        let runner = runCommand Map.empty

        let result =
            runner (repositoryRoot ()) "probe" (Verifier(fun _ stderr ->
                stderr.WriteLine "verifier detail"
                2))

        Assert.Equal(2, result.ExitCode)
        Assert.Contains("verifier detail", result.Stderr)

    [<Fact>]
    member _.ProductionRunnerTurnsVerifierExceptionsIntoFailures() =
        let runner = runCommand Map.empty

        let result =
            runner (repositoryRoot ()) "probe" (Verifier(fun _ _ -> failwith "boom"))

        Assert.Equal(1, result.ExitCode)
        Assert.Contains("boom", result.Stderr)
