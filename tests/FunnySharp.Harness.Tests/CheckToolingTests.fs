module FunnySharp.Harness.Tests.CheckToolingTests

open System
open System.IO
open System.Text.Json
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
        [ "harness-build"
          "verify-docs-snippets"
          "check-action-pins"
          "check-file-sizes"
          "check-loc"
          "check-line-endings"
          "check-lockfiles"
          "check-secrets" ]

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
              ".harness/FunnySharp.Harness.fsproj"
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
            [ "verify-docs-snippets"; "check-action-pins"; "check-file-sizes"; "check-loc"; "check-line-endings"; "check-lockfiles"; "check-secrets" ],
            verifierNames
        )

type PipelineTests() =
    let expectedCalls =
        [ "harness-build"
          "verify-docs-snippets"
          "check-action-pins"
          "check-file-sizes"
          "check-loc"
          "check-line-endings"
          "check-lockfiles"
          "check-secrets" ]

    [<Fact>]
    member _.AllChecksPassExitsZero() =
        use fixture = new Fixture()
        let code, stdout, _ = fixture.Run([], fun _ -> 0)
        Assert.Equal(0, code)
        Assert.Equal<string list>(expectedCalls, fixture.Calls)

        for name in fixture.Calls do
            Assert.Contains("PASS  " + name, stdout)

        Assert.Contains("Timing (slowest first):", stdout)
        Assert.Contains("GATE: PASS", stdout)

    [<Fact>]
    member _.FailureRunsRemainingChecksInDeclaredOrderAndPrintsTail() =
        use fixture = new Fixture()

        let code, stdout, stderr =
            fixture.Run([], fun name -> if name = "verify-docs-snippets" then 3 else 0)

        Assert.Equal(1, code)
        Assert.Equal<string list>(expectedCalls, fixture.Calls)
        Assert.Contains("FAIL  verify-docs-snippets (exit code 3", stdout)
        Assert.Contains("GATE: FAIL", stdout)
        Assert.Contains("--- verify-docs-snippets output (last 20 lines) ---", stderr)
        Assert.Contains("output from verify-docs-snippets", stderr)

    [<Fact>]
    member _.ListPrintsDeclaredCheckIdsWithoutRunningChecks() =
        use fixture = new Fixture()
        let code, stdout, _ = fixture.Run([ "--list" ], fun _ -> 0)
        Assert.Equal(0, code)
        Assert.Empty(fixture.Calls)

        for name in expectedCalls do
            Assert.Contains(name, stdout)

    [<Fact>]
    member _.JsonEmitsSchemaVersionOneAndPartialOptionalSkips() =
        use fixture = new Fixture()

        let code, stdout, _ =
            fixture.Run([ "--json" ], fun name -> if name = "check-secrets" then FunnySharp.Harness.Secrets.SkipExitCode else 0)

        Assert.Equal(0, code)
        use document = JsonDocument.Parse stdout
        let root = document.RootElement
        Assert.Equal(1, root.GetProperty("schema_version").GetInt32())
        Assert.True(root.GetProperty("ok").GetBoolean())
        let partial =
            root.GetProperty("partial").EnumerateArray()
            |> Seq.map (fun e -> Option.ofObj (e.GetString()) |> Option.defaultValue "")
            |> Seq.toList
        Assert.Equal<string list>([ "check-secrets" ], partial)
        Assert.Equal(expectedCalls.Length, root.GetProperty("checks").GetArrayLength())

    [<Fact>]
    member _.OptionalSkipEmitsPartialGateFooter() =
        use fixture = new Fixture()

        let code, stdout, _ =
            fixture.Run([], fun name -> if name = "check-secrets" then FunnySharp.Harness.Secrets.SkipExitCode else 0)

        Assert.Equal(0, code)
        Assert.Contains("SKIP  check-secrets", stdout)
        Assert.Contains("GATE: PASS (partial: check-secrets)", stdout)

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

        Assert.Contains("GATE: PASS", stdout.ToString())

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
