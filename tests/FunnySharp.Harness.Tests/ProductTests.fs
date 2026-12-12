module FunnySharp.Harness.Tests.ProductTests

// The product gate must reject any log whose summaries report skipped or zero
// tests, while accepting the per-project summaries a solution test run prints.

open Xunit
open FunnySharp.Harness.Product

let private summary (total: int) (skipped: int) : string =
    String.concat
        "\n"
        [ "Test run summary: Passed!"
          sprintf "  total: %d" total
          "  failed: 0"
          sprintf "  succeeded: %d" (total - skipped)
          sprintf "  skipped: %d" skipped
          "" ]

type SummaryTests() =
    [<Fact>]
    member _.AcceptsEveryProjectSummaryInOneLog() =
        let log = summary 10 0 + summary 20 0
        Assert.Equal<(int * int) list>([ (10, 0); (20, 0) ], testSummaries log)
        Assert.Equal<string option>(None, summaryFailure log)

    [<Fact>]
    member _.RejectsASkippedTestInAnyProjectSummary() =
        let log = summary 10 0 + summary 5 1
        Assert.Equal<string option>(Some TestRunFailureMessage, summaryFailure log)

    [<Fact>]
    member _.RejectsAZeroTotalSummary() =
        Assert.Equal<string option>(Some TestRunFailureMessage, summaryFailure (summary 0 0))

    [<Fact>]
    member _.RejectsALogWithoutATestSummary() =
        Assert.Equal<(int * int) list>([], testSummaries "Build succeeded.\n")
        Assert.Equal<string option>(Some TestRunFailureMessage, summaryFailure "Build succeeded.\n")

    [<Fact>]
    member _.AcceptsSummariesColouredByTheTestPlatform() =
        let log =
            "\u001b[32mTest run summary: Passed!\u001b[0m\n"
            + "\u001b[32m  total: 3\u001b[0m\n"
            + "\u001b[32m  failed: 0\u001b[0m\n"
            + "\u001b[32m  succeeded: 3\u001b[0m\n"
            + "\u001b[32m  skipped: 0\u001b[0m\n"

        Assert.Equal<(int * int) list>([ (3, 0) ], testSummaries log)
        Assert.Equal<string option>(None, summaryFailure log)

    [<Fact>]
    member _.IgnoresCountersOutsideASummaryBlock() =
        let log = "  total: 999\n  skipped: 7\n" + summary 10 0
        Assert.Equal<(int * int) list>([ (10, 0) ], testSummaries log)
        Assert.Equal<string option>(None, summaryFailure log)

    [<Fact>]
    member _.RejectsASummaryBlockWithoutSkipped() =
        let log = "Test run summary: Passed!\n  total: 5\n  failed: 0\n  succeeded: 5\n"
        Assert.Equal<(int * int) list>([], testSummaries log)
        Assert.Equal<string option>(Some TestRunFailureMessage, summaryFailure log)

    [<Fact>]
    member _.RejectsAnIncompleteBlockAfterACompleteOne() =
        let log = summary 10 0 + "Test run summary: Passed!\n  skipped: 0\n"
        Assert.Equal<(int * int) list>([ (10, 0) ], testSummaries log)
        Assert.Equal<string option>(Some TestRunFailureMessage, summaryFailure log)
