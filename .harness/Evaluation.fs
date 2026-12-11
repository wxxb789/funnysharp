module FunnySharp.Harness.Evaluation

// Model-agnostic coding-evaluation CLI entrypoint. Implementation lives behind
// three cohesive subcommand seams: EvaluationPrepFeed, EvaluationVerify, and
// EvaluationAggregate (sharing EvaluationCommon).

open System
open System.IO
open FunnySharp.Harness.EvaluationCommon
open FunnySharp.Harness.EvaluationPrepFeed
open FunnySharp.Harness.EvaluationVerify
open FunnySharp.Harness.EvaluationAggregate
open FunnySharp.Harness.Proc
open FunnySharp.Harness.Repo

/// Count non-blank, non-comment lines of a C# file.
let countLoc (path: string) : int = EvaluationCommon.countLoc path

/// The environment every dotnet child sees.
let childEnvironment (repositoryRoot: string) : (string * string) list =
    EvaluationCommon.childEnvironment repositoryRoot

/// The process runner. Tests replace this to inject canned dotnet output.
let mutable childRunner : string -> (string * string) list -> string list -> ProcessResult =
    fun workingDirectory environment command ->
        EvaluationCommon.childRunner workingDirectory environment command

/// Monotonic clock in seconds. Tests replace this to make buildSeconds deterministic.
let mutable clock : unit -> float =
    fun () -> EvaluationCommon.clock ()

type private Command =
    | PrepFeed
    | PrepStudy of study: string
    | Verify of task: string * style: string * runDir: string * roundNumber: int * study: string option * replay: bool
    | Aggregate of outPath: string
    | Help

let private usageText =
    String.concat
        "\n"
        [ "usage: eval-{prep-feed,verify,aggregate} ..."
          ""
          "Goal 21 model-agnostic coding evaluation runner."
          ""
          "commands:"
          "  prep-feed"
          "  verify    <task> <idiomatic|funnysharp> <run_dir> [--round ROUND_NUMBER]"
          "  aggregate <out>" ]

let private parsePositiveInt (value: string) : int option =
    match Int32.TryParse(value, Globalization.NumberStyles.AllowLeadingSign, Globalization.CultureInfo.InvariantCulture) with
    | true, parsed -> Some parsed
    | false, _ -> None

let private parseVerifyArgs (args: string list) : Result<Command, string> =
    let positionals = ResizeArray<string>()
    let mutable roundNumber = 1
    let mutable study = None
    let mutable replay = false
    let mutable error: string option = None
    let mutable remaining = args

    while error.IsNone && not remaining.IsEmpty do
        match remaining with
        | "--replay" :: rest ->
            replay <- true
            remaining <- rest
        | "--study" :: value :: rest ->
            study <- Some value
            remaining <- rest
        | "--round" :: value :: rest ->
            match parsePositiveInt value with
            | Some parsed ->
                roundNumber <- parsed
                remaining <- rest
            | None -> error <- Some(sprintf "argument --round: invalid int value: '%s'" value)
        | [ "--round" ] -> error <- Some "argument --round: expected one argument"
        | arg :: rest when arg.StartsWith("--round=", StringComparison.Ordinal) ->
            let value = arg.Substring "--round=".Length

            match parsePositiveInt value with
            | Some parsed ->
                roundNumber <- parsed
                remaining <- rest
            | None -> error <- Some(sprintf "argument --round: invalid int value: '%s'" value)
        | arg :: _ when arg.StartsWith("-", StringComparison.Ordinal) && arg <> "-" ->
            error <- Some("unrecognized arguments: " + arg)
        | value :: rest ->
            positionals.Add value
            remaining <- rest
        | [] -> ()

    match error with
    | Some message -> Error message
    | None ->
        match List.ofSeq positionals with
        | [ task; style; runDir ] ->
            if List.contains style styles then
                if roundNumber < 1 || roundNumber > 3 then Error "round must be 1..3"
                elif replay && study.IsNone then Error "--replay requires --study"
                else Ok(Verify(task, style, runDir, roundNumber, study, replay))
            else
                Error(
                    sprintf
                        "argument style: invalid choice: '%s' (choose from 'idiomatic', 'funnysharp')"
                        style
                )
        | _ -> Error "the following arguments are required: task, style, run_dir"

let private parseArgs (argv: string list) : Result<Command, string> =
    match argv with
    | [] -> Error "the following arguments are required: command"
    | ("-h" | "--help") :: _ -> Ok Help
    | "prep-feed" :: [] -> Ok PrepFeed
    | "prep-feed" :: "--study" :: study :: [] -> Ok(PrepStudy study)
    | "prep-feed" :: rest -> Error("unrecognized arguments: " + String.concat " " rest)
    | "verify" :: rest -> parseVerifyArgs rest
    | "aggregate" :: outPath :: [] -> Ok(Aggregate outPath)
    | "aggregate" :: [] -> Error "the following arguments are required: out"
    | "aggregate" :: rest -> Error("unrecognized arguments: " + String.concat " " rest)
    | unknown :: _ ->
        Error(sprintf "argument command: invalid choice: '%s' (choose from 'prep-feed', 'verify', 'aggregate')" unknown)

/// Run the harness writing to the supplied writers, resolving every path from
/// `repositoryRoot`. Returns 0 pass, 1 red/pack failure, 2 usage.
let mainWith
    (stdout: TextWriter)
    (stderr: TextWriter)
    (repositoryRoot: string)
    (argv: string list)
    : int =
    // Propagate test-injected hooks to EvaluationCommon for the duration of this call.
    let savedRunner = EvaluationCommon.childRunner
    let savedClock = EvaluationCommon.clock
    EvaluationCommon.childRunner <- childRunner
    EvaluationCommon.clock <- clock

    try
        match parseArgs argv with
        | Error message ->
            stderr.WriteLine usageText
            stderr.WriteLine("evaluation: error: " + message)
            2
        | Ok Help ->
            stdout.WriteLine usageText
            0
        | Ok command ->
            let root = canonicalPath repositoryRoot

            try
                match command with
                | PrepFeed -> runPrepFeed root stdout stderr None
                | PrepStudy study ->
                    let feed = Path.Combine(root, "artifacts", "evaluation", "feed-" + study)
                    let studyPath = studyRoot root study

                    if Directory.Exists(Path.Combine(studyPath, "snapshot")) then
                        invalidArg "study" "snapshot already exists"

                    let code = runPrepFeed root stdout stderr (Some feed)
                    if code = 0 then freezeStudy root study feed
                    code
                | Verify(task, style, runDir, roundNumber, study, replay) ->
                    runVerify root stdout stderr task style runDir roundNumber study replay
                | Aggregate outPath -> runAggregate root stdout outPath
                | Help -> 0
            with ex ->
                stderr.WriteLine ex.Message
                1
    finally
        EvaluationCommon.childRunner <- savedRunner
        EvaluationCommon.clock <- savedClock

/// Entry point.
let main (argv: string array) : int =
    let root =
        match tryFindRootFromHarnessLocation () with
        | Some found -> found
        | None -> canonicalPath Environment.CurrentDirectory

    mainWith Console.Out Console.Error root (List.ofArray argv)
