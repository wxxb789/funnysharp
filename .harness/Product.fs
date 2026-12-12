module FunnySharp.Harness.Product

// The automatic pull-request product gate: a Release solution build with locked
// restore, every unit-test project against that build, and the zero-skipped-test
// invariant parsed from the live Microsoft.Testing.Platform log.

open System
open System.Text.RegularExpressions
open FunnySharp.Harness
open FunnySharp.Harness.Output
open FunnySharp.Harness.Proc
open FunnySharp.Harness.Repo

[<Literal>]
let ToolName = "product"

[<Literal>]
let TestRunFailureMessage =
    "the product test run reported skipped tests, zero tests or no test summary."

let private summaryHeaderPattern = Regex(@"^\s*Test run summary:", RegexOptions.CultureInvariant)

let private totalPattern =
    Regex(@"^\s*total:\s*(?<value>\d+)\s*$", RegexOptions.CultureInvariant)

let private skippedPattern =
    Regex(@"^\s*skipped:\s*(?<value>\d+)\s*$", RegexOptions.CultureInvariant)

let private stripAnsi (text: string) : string =
    Regex.Replace(text, "\u001b\\[[0-?]*[ -/]*[@-~]", "")

/// The Release build the product job runs; locked restore proves the committed
/// lock files still match the packages the build resolves.
let buildArguments: string list =
    [ "build"; SolutionFileName; "--configuration"; "Release"; "-p:RestoreLockedMode=true" ]

/// Every unit-test project runs against the build above.
let testArguments: string list =
    [ "test"; SolutionFileName; "--configuration"; "Release"; "--no-build" ]

/// Complete (total, skipped) pairs from each `Test run summary:` block, in order.
/// A block counts only when both counters follow its header.
let testSummaries (text: string) : (int * int) list =
    let summaries = ResizeArray<int * int>()
    let mutable total: int option = None
    let mutable skipped: int option = None

    let flush () =
        match total, skipped with
        | Some totalCount, Some skippedCount -> summaries.Add(totalCount, skippedCount)
        | _ -> ()

        total <- None
        skipped <- None

    for rawLine in splitLines (stripAnsi text) do
        let line = rawLine.Trim()

        if summaryHeaderPattern.IsMatch line then
            flush ()
        else
            match totalPattern.Match line with
            | matched when matched.Success -> total <- Some(Int32.Parse matched.Groups.["value"].Value)
            | _ ->
                match skippedPattern.Match line with
                | matched when matched.Success -> skipped <- Some(Int32.Parse matched.Groups.["value"].Value)
                | _ -> ()

    flush ()
    List.ofSeq summaries

/// The failure message for a product test log, or None when every summary
/// reports a positive total and zero skipped tests.
let summaryFailure (text: string) : string option =
    match testSummaries text with
    | [] -> Some TestRunFailureMessage
    | summaries when summaries |> List.forall (fun (total, skipped) -> total > 0 && skipped = 0) -> None
    | _ -> Some TestRunFailureMessage

let private run (root: string) (arguments: string list) (timeout: TimeSpan) : ProcessResult =
    runTeeCaptureBounded (Some root) (InheritWith []) timeout DefaultMaxCaptureBytes "dotnet" arguments

let private usageLine = "usage: product"

/// Run the product gate and return its exit code.
let main (argv: string array) : int =
    let unexpected = argv |> Array.filter (fun argument -> not (String.IsNullOrWhiteSpace argument))

    if unexpected.Length > 0 then
        Console.Error.WriteLine usageLine
        Console.Error.WriteLine(sprintf "%s: error: unrecognized argument: %s" ToolName unexpected.[0])
        2
    else
        let root = repoRoot ()
        let build = run root buildArguments (TimeSpan.FromMinutes 30.0)

        if build.ExitCode <> 0 then
            Console.Error.WriteLine(sprintf "ERROR: the product solution build failed with exit code %d." build.ExitCode)
            build.ExitCode
        else
            let tests = run root testArguments (TimeSpan.FromMinutes 30.0)
            let log = tests.Stdout + "\n" + tests.Stderr

            match tests.ExitCode, summaryFailure log with
            | exitCode, _ when exitCode <> 0 ->
                Console.Error.WriteLine(sprintf "ERROR: the product tests failed with exit code %d." exitCode)
                exitCode
            | _, Some message ->
                Console.Out.WriteLine("::error::" + message)
                fail ToolName message
                1
            | _, None ->
                pass (sprintf "%s: %d test summaries, zero skipped tests" ToolName (List.length (testSummaries log)))
                0
