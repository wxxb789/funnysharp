module FunnySharp.Harness.Tests.CiGateTests

open System.IO
open Xunit
open FunnySharp.Harness.CiGate
open FunnySharp.Harness.Tests.Support

let private fixture (name: string) : string =
    Path.Combine(repositoryRoot (), "tests", "FunnySharp.Harness.Tests", "fixtures", "ci-gate", name)

let private readFixture (name: string) : string = File.ReadAllText(fixture name)

let private classifyFixture (name: string) : GateReport =
    classifyResults "success" "failure" (readFixture name)

let private lines (report: GateReport) : string = System.String.Join("\n", report.Lines)

type ClassifierTests() =
    [<Fact>]
    member _.SuccessfulMatrixPasses() =
        let report = classifyFixture "success-with-infra-cancel.json"
        Assert.Equal(0, report.ExitCode)
        Assert.Contains("tooling (macos-15) was cancelled by the runner (0 step(s): none)", lines report)
        Assert.Contains("tooling matrix passed with 1 infrastructure-cancelled leg(s).", lines report)

    [<Fact>]
    member _.CodeFailureFails() =
        let report = classifyFixture "code-failure.json"
        Assert.Equal(1, report.ExitCode)
        Assert.Contains("::error::tooling (windows-2025) concluded 'failure' (5 step(s): success,success,success,failure,success).", lines report)
        Assert.DoesNotContain("tooling matrix succeeded.", lines report)

    [<Fact>]
    member _.InfrastructureCancellationsPass() =
        let report = classifyFixture "infra-cancelled.json"
        Assert.Equal(0, report.ExitCode)
        Assert.Contains("tooling (windows-2025) was cancelled by the runner (4 step(s): success,success,success,success)", lines report)
        Assert.Contains("tooling (macos-15) was cancelled by the runner (0 step(s): none)", lines report)
        Assert.Contains("tooling matrix passed with 2 infrastructure-cancelled leg(s).", lines report)

    [<Fact>]
    member _.MixedFailureAndCancellationFails() =
        let report = classifyFixture "mixed-failure-and-cancel.json"
        Assert.Equal(1, report.ExitCode)
        Assert.Contains("::error::tooling (ubuntu-latest) concluded 'cancelled' (0 step(s): none).", lines report)
        Assert.Contains("::error::tooling (windows-2025) concluded 'failure'", lines report)
        Assert.Contains("::warning::tooling (macos-15) was cancelled by the runner", lines report)

    [<Fact>]
    member _.EmptyJobsPayloadFails() =
        let report = classifyFixture "empty-jobs.json"
        Assert.Equal(1, report.ExitCode)
        Assert.Contains("::error::could not read any tooling matrix job results.", lines report)

    [<Fact>]
    member _.MalformedJobsPayloadFails() =
        let report = classifyFixture "malformed-jobs.json"
        Assert.Equal(1, report.ExitCode)
        Assert.Contains("::error::the Actions jobs response is not valid JSON", lines report)

    [<Fact>]
    member _.ProductFailureFailsWithoutReadingJobs() =
        let report = classifyResults "failure" "success" ""
        Assert.Equal(1, report.ExitCode)
        Assert.Contains("::error::the product build/test job concluded 'failure'.", lines report)
        Assert.DoesNotContain("tooling matrix succeeded.", lines report)

    [<Fact>]
    member _.ProductSuccessAndToolingSuccessPass() =
        let report = classifyResults "success" "success" ""
        Assert.Equal(0, report.ExitCode)
        Assert.Equal<string list>([ "tooling matrix and product job succeeded." ], report.Lines)

    [<Fact>]
    member _.MissingRequiredOperatingSystemFails() =
        let json =
            """
            {
              "total_count": 2,
              "jobs": [
                { "name": "tooling (ubuntu-latest)", "conclusion": "success", "steps": [] },
                { "name": "tooling (macos-15)", "conclusion": "cancelled", "steps": [] }
              ]
            }
            """

        let report = classifyResults "success" "failure" json
        Assert.Equal(1, report.ExitCode)
        Assert.Contains("::error::the required operating systems did not both report a result.", lines report)

    [<Fact>]
    member _.UnexpectedToolingJobFails() =
        let json =
            """
            {
              "total_count": 3,
              "jobs": [
                { "name": "tooling (ubuntu-latest)", "conclusion": "success", "steps": [] },
                { "name": "tooling (windows-2025)", "conclusion": "success", "steps": [] },
                { "name": "tooling (self-hosted)", "conclusion": "success", "steps": [] }
              ]
            }
            """

        let report = classifyResults "success" "failure" json
        Assert.Equal(1, report.ExitCode)
        Assert.Contains("::error::unexpected tooling matrix job 'tooling (self-hosted)'.", lines report)

    [<Fact>]
    member _.RequiredLegCancelledBeforeStartingAnyStepFails() =
        let json =
            """
            {
              "total_count": 2,
              "jobs": [
                { "name": "tooling (ubuntu-latest)", "conclusion": "cancelled", "steps": [] },
                { "name": "tooling (windows-2025)", "conclusion": "success", "steps": [] }
              ]
            }
            """

        let report = classifyResults "success" "failure" json
        Assert.Equal(1, report.ExitCode)
        Assert.Contains("::error::tooling (ubuntu-latest) concluded 'cancelled' (0 step(s): none).", lines report)

    [<Fact>]
    member _.RequiredLegCancelledAfterEveryStepSucceededIsInfrastructure() =
        let json =
            """
            {
              "total_count": 2,
              "jobs": [
                { "name": "tooling (ubuntu-latest)", "conclusion": "success", "steps": [] },
                { "name": "tooling (windows-2025)", "conclusion": "cancelled", "steps": [
                  { "name": "Checkout", "conclusion": "success" },
                  { "name": "Run the tooling checks", "conclusion": "success" }
                ] }
              ]
            }
            """

        let report = classifyResults "success" "failure" json
        Assert.Equal(0, report.ExitCode)
        Assert.Contains("tooling matrix passed with 1 infrastructure-cancelled leg(s).", lines report)

    [<Fact>]
    member _.NonToolingJobsAreIgnored() =
        let json =
            """
            {
              "total_count": 3,
              "jobs": [
                { "name": "tooling (ubuntu-latest)", "conclusion": "success", "steps": [] },
                { "name": "tooling (windows-2025)", "conclusion": "success", "steps": [] },
                { "name": "product (ubuntu-latest)", "conclusion": "failure", "steps": [] }
              ]
            }
            """

        let report = classifyResults "success" "failure" json
        Assert.Equal(0, report.ExitCode)
        Assert.Contains("tooling matrix succeeded.", lines report)

    [<Fact>]
    member _.MissingJobsArrayFails() =
        let report = classifyResults "success" "failure" """{"total_count": 1}"""
        Assert.Equal(1, report.ExitCode)
        Assert.Contains("::error::the Actions jobs response has no 'jobs' array.", lines report)

    [<Fact>]
    member _.NullStepsCountAsNoSteps() =
        let json =
            """
            {
              "total_count": 3,
              "jobs": [
                { "name": "tooling (ubuntu-latest)", "conclusion": "success", "steps": null },
                { "name": "tooling (windows-2025)", "conclusion": "success", "steps": null },
                { "name": "tooling (macos-15)", "conclusion": "cancelled", "steps": null }
              ]
            }
            """

        let report = classifyResults "success" "failure" json
        Assert.Equal(0, report.ExitCode)
        Assert.Contains("tooling matrix passed with 1 infrastructure-cancelled leg(s).", lines report)

type CliTests() =
    [<Fact>]
    member _.RecordedPayloadDrivesTheGate() =
        use stdout = new StringWriter()
        use stderr = new StringWriter()

        let code =
            mainWith stdout stderr (fun _ _ -> failwith "must not call gh") [
                "-ProductResult"; "success"
                "-ToolingResult"; "failure"
                "-JobsFile"; fixture "code-failure.json"
            ]

        Assert.Equal(1, code)
        Assert.Contains("::error::tooling (windows-2025) concluded 'failure'", stdout.ToString())
        Assert.Empty(stderr.ToString())

    [<Fact>]
    member _.MissingArgumentsAreUsageFailures() =
        use stdout = new StringWriter()
        use stderr = new StringWriter()
        let code = mainWith stdout stderr (fun _ _ -> failwith "must not call gh") [ "-ProductResult"; "success" ]
        Assert.Equal(2, code)
        Assert.Contains("check-ci-results: error: argument -ToolingResult is required", stderr.ToString())

    [<Fact>]
    member _.UnreadablePayloadFailsTheGate() =
        use stdout = new StringWriter()
        use stderr = new StringWriter()
        let code = mainWith stdout stderr (fun _ _ -> Error "gh exited 4") [
            "-ProductResult"; "success"
            "-ToolingResult"; "failure"
            "-Repository"; "wxxb789/funnysharp"
            "-RunId"; "16420873402"
        ]

        Assert.Equal(1, code)
        Assert.Contains("::error::gh exited 4", stdout.ToString())
