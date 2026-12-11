module FunnySharp.Harness.CiGate

// The aggregate CI gate for the `tooling` workflow. A runner-infrastructure
// cancellation is a warning, not a code failure; a leg that ran and failed still
// fails the gate. The GitHub Actions jobs payload is parsed as JSON with
// System.Text.Json, never with shell text surgery.

open System
open System.IO
open System.Text.Json
open FunnySharp.Harness.Output
open FunnySharp.Harness.Proc

[<Literal>]
let ToolName = "check-ci-results"

[<Literal>]
let private RequiredUbuntu = "tooling (ubuntu-latest)"

[<Literal>]
let private RequiredWindows = "tooling (windows-2025)"

[<Literal>]
let private OptionalMacOs = "tooling (macos-15)"

let private toolingJobPrefix = "tooling ("

/// One tooling matrix leg from the Actions jobs payload.
type JobLeg =
    { Name: string
      Conclusion: string
      StepConclusions: string list }

/// The gate's verdict: the process exit code plus the annotation lines to print.
type GateReport =
    { ExitCode: int
      Lines: string list }

let private errorLine (message: string) : string = "::error::" + message

let private warningLine (message: string) : string = "::warning::" + message

// System.Text.Json string accessors return null for a JSON null; the gate reads
// that as the empty conclusion the shell classifier saw.
let private nonNull (value: string | null) : string =
    match value with
    | null -> ""
    | text -> text

let private stepDetail (leg: JobLeg) : string =
    let steps = leg.StepConclusions.Length
    let results = if leg.StepConclusions.IsEmpty then "none" else String.concat "," leg.StepConclusions
    sprintf "%d step(s): %s" steps results

let private readConclusion (element: JsonElement) : string =
    match element.TryGetProperty "conclusion" with
    | true, value when value.ValueKind = JsonValueKind.String -> nonNull (value.GetString())
    | _ -> ""

let private readSteps (jobName: string) (job: JsonElement) : Result<string list, string> =
    match job.TryGetProperty "steps" with
    | true, steps when steps.ValueKind = JsonValueKind.Array ->
        let conclusions = ResizeArray<string>()
        let mutable malformed = None

        for step in steps.EnumerateArray() do
            if malformed.IsNone then
                if step.ValueKind = JsonValueKind.Object then
                    conclusions.Add(readConclusion step)
                else
                    malformed <- Some(sprintf "the tooling matrix job '%s' contains a non-object step entry." jobName)

        match malformed with
        | Some message -> Error message
        | None -> Ok(List.ofSeq conclusions)
    | true, steps when steps.ValueKind = JsonValueKind.Null ->
        Error(sprintf "the tooling matrix job '%s' has a null 'steps' value." jobName)
    | true, _ -> Error(sprintf "the tooling matrix job '%s' has a non-array 'steps' value." jobName)
    | _ -> Error(sprintf "the tooling matrix job '%s' has no 'steps' array." jobName)

/// Parse the `jobs` array of one Actions run, keeping only tooling matrix legs.
let parseJobs (json: string) : Result<JobLeg list, string> =
    try
        use document = JsonDocument.Parse json
        let root = document.RootElement

        if root.ValueKind <> JsonValueKind.Object then
            Error "the Actions jobs response is not a JSON object."
        else
            match root.TryGetProperty "jobs" with
            | true, jobs when jobs.ValueKind = JsonValueKind.Array ->
                let legs = ResizeArray<JobLeg>()
                let mutable malformed = None

                for job in jobs.EnumerateArray() do
                    if malformed.IsNone then
                        if job.ValueKind <> JsonValueKind.Object then
                            malformed <- Some "the Actions jobs response contains a non-object job entry."
                        else
                            match job.TryGetProperty "name" with
                            | true, name when name.ValueKind = JsonValueKind.String ->
                                let name = nonNull (name.GetString())

                                if name.StartsWith(toolingJobPrefix, StringComparison.Ordinal) then
                                    match readSteps name job with
                                    | Error message -> malformed <- Some message
                                    | Ok steps ->
                                        legs.Add
                                            { Name = name
                                              Conclusion = readConclusion job
                                              StepConclusions = steps }
                            | _ -> malformed <- Some "the Actions jobs response contains a job without a string name."

                match malformed with
                | Some message -> Error message
                | None -> Ok(List.ofSeq legs)
            | _ -> Error "the Actions jobs response has no 'jobs' array."
    with
    | :? JsonException as error -> Error("the Actions jobs response is not valid JSON: " + error.Message)
    | :? InvalidOperationException as error -> Error("the Actions jobs response could not be read: " + error.Message)

/// Classify the product and tooling results, reading the jobs payload only when
/// the matrix as a whole did not succeed.
let classifyResults (productResult: string) (toolingResult: string) (jobsJson: string) : GateReport =
    let lines = ResizeArray<string>()
    let mutable failed = productResult <> "success"

    if failed then
        lines.Add(errorLine (sprintf "the product build/test job concluded '%s'." productResult))

    if toolingResult = "success" then
        if not failed then
            lines.Add "tooling matrix and product job succeeded."

        { ExitCode = (if failed then 1 else 0)
          Lines = List.ofSeq lines }
    else
        match parseJobs jobsJson with
        | Error message ->
            lines.Add(errorLine message)

            { ExitCode = 1
              Lines = List.ofSeq lines }
        | Ok legs when legs.IsEmpty ->
            lines.Add(errorLine "could not read any tooling matrix job results.")

            { ExitCode = 1
              Lines = List.ofSeq lines }
        | Ok legs ->
            let mutable infrastructure = 0
            let mutable required = 0
            let mutable seen = Set.empty

            for leg in legs do
                let requiredLeg =
                    match leg.Name with
                    | RequiredUbuntu
                    | RequiredWindows -> Some true
                    | OptionalMacOs -> Some false
                    | _ -> None

                match requiredLeg with
                | None ->
                    lines.Add(errorLine (sprintf "unexpected tooling matrix job '%s'." leg.Name))
                    failed <- true
                | Some _ when seen.Contains leg.Name ->
                    lines.Add(errorLine (sprintf "duplicate tooling matrix job '%s'." leg.Name))
                    failed <- true
                | Some isRequired ->
                    seen <- seen.Add leg.Name

                    if isRequired then
                        required <- required + 1

                    if leg.Conclusion <> "success" then
                        let steps = leg.StepConclusions.Length
                        let allStepsSucceeded = leg.StepConclusions |> List.forall ((=) "success")

                        // A cancelled job is infrastructure when it never started a
                        // step, or when every step it did run finished successfully.
                        // A required leg still needs at least one completed step.
                        let infrastructureCancellation =
                            leg.Conclusion = "cancelled"
                            && (steps = 0 || allStepsSucceeded)
                            && (not isRequired || steps > 0)

                        if infrastructureCancellation then
                            infrastructure <- infrastructure + 1

                            lines.Add(
                                warningLine (
                                    sprintf
                                        "%s was cancelled by the runner (%s); treating it as infrastructure, not a code failure."
                                        leg.Name
                                        (stepDetail leg)
                                )
                            )
                        else
                            lines.Add(
                                errorLine (
                                    sprintf
                                        "%s concluded '%s' (%s)."
                                        leg.Name
                                        leg.Conclusion
                                        (stepDetail leg)
                                )
                            )

                            failed <- true

            if required < 2 then
                lines.Add(errorLine "the required operating systems did not both report a result.")
                failed <- true

            if failed then
                { ExitCode = 1
                  Lines = List.ofSeq lines }
            elif infrastructure <> 0 then
                lines.Add(sprintf "tooling matrix passed with %d infrastructure-cancelled leg(s)." infrastructure)

                { ExitCode = 0
                  Lines = List.ofSeq lines }
            else
                lines.Add "tooling matrix succeeded."

                { ExitCode = 0
                  Lines = List.ofSeq lines }

type CliOptions =
    { ProductResult: string option
      ToolingResult: string option
      Repository: string option
      RunId: string option
      JobsFile: string option
      Help: bool }

let private usageLine =
    "usage: check-ci-results -ProductResult <result> -ToolingResult <result> (-Repository <owner/repo> -RunId <id> | -JobsFile <path>)"

let private helpText =
    String.concat
        "\n"
        [ usageLine
          ""
          "Classify the tooling matrix and product job results of the tooling workflow. Runner-infrastructure cancellations are warnings; a leg that ran and failed still fails the gate."
          ""
          "options:"
          "  -h, --help        show this help message and exit"
          "  -ProductResult    the product job result exposed by the workflow's `needs` context."
          "  -ToolingResult    the tooling matrix job result exposed by the workflow's `needs` context."
          "  -Repository       owner/repo whose Actions run is read (default: GITHUB_REPOSITORY)."
          "  -RunId            Actions run id whose jobs are read (default: GITHUB_RUN_ID)."
          "  -JobsFile         read a recorded Actions jobs payload instead of calling `gh api`." ]

let private parseArgs (argv: string list) : Result<CliOptions, string> =
    let rec loop (options: CliOptions) (remaining: string list) =
        let takeValue name value rest setter =
            if String.IsNullOrWhiteSpace value || value.StartsWith "-" then
                Error(sprintf "argument %s: expected one argument" name)
            else
                loop (setter value options) rest

        match remaining with
        | [] -> Ok options
        | "-h" :: _ | "--help" :: _ -> Ok { options with Help = true }
        | "-ProductResult" :: value :: rest -> takeValue "-ProductResult" value rest (fun v o -> { o with ProductResult = Some v })
        | [ "-ProductResult" ] -> Error "argument -ProductResult: expected one argument"
        | "-ToolingResult" :: value :: rest -> takeValue "-ToolingResult" value rest (fun v o -> { o with ToolingResult = Some v })
        | [ "-ToolingResult" ] -> Error "argument -ToolingResult: expected one argument"
        | "-Repository" :: value :: rest -> takeValue "-Repository" value rest (fun v o -> { o with Repository = Some v })
        | [ "-Repository" ] -> Error "argument -Repository: expected one argument"
        | "-RunId" :: value :: rest -> takeValue "-RunId" value rest (fun v o -> { o with RunId = Some v })
        | [ "-RunId" ] -> Error "argument -RunId: expected one argument"
        | "-JobsFile" :: value :: rest -> takeValue "-JobsFile" value rest (fun v o -> { o with JobsFile = Some v })
        | [ "-JobsFile" ] -> Error "argument -JobsFile: expected one argument"
        | arg :: _ -> Error("unrecognized argument: " + arg)

    loop
        { ProductResult = None
          ToolingResult = None
          Repository = None
          RunId = None
          JobsFile = None
          Help = false }
        argv

/// Read the recorded payload of one Actions run, or the live payload through `gh api`.
let fetchJobs (repository: string) (runId: string) : Result<string, string> =
    let result =
        runCaptureSync "gh" [ "api"; sprintf "repos/%s/actions/runs/%s/jobs?per_page=100" repository runId ]

    if result.ExitCode <> 0 then
        let detail = (result.Stderr.Trim(), result.Stdout.Trim()) |> function
            | "", "" -> sprintf "gh exited %d" result.ExitCode
            | "", stdout -> sprintf "gh exited %d: %s" result.ExitCode stdout
            | stderr, _ -> sprintf "gh exited %d: %s" result.ExitCode stderr

        Error("could not read the tooling matrix job results: " + detail)
    else
        Ok result.Stdout

let private readJobsFile (path: string) : Result<string, string> =
    try
        Ok(File.ReadAllText path)
    with error ->
        Error(sprintf "could not read the recorded jobs payload '%s': %s" path error.Message)

/// Run the gate writing to the supplied writers with an injectable `gh api` fetch.
let mainWith
    (stdout: TextWriter)
    (stderr: TextWriter)
    (fetch: string -> string -> Result<string, string>)
    (argv: string list)
    : int =
    match parseArgs argv with
    | Error message ->
        stderr.WriteLine usageLine
        stderr.WriteLine(ToolName + ": error: " + message)
        2
    | Ok options when options.Help ->
        stdout.WriteLine helpText
        0
    | Ok options ->
        match options.ProductResult, options.ToolingResult with
        | None, _ -> stderr.WriteLine(ToolName + ": error: argument -ProductResult is required"); 2
        | _, None -> stderr.WriteLine(ToolName + ": error: argument -ToolingResult is required"); 2
        | Some productResult, Some toolingResult when toolingResult = "success" ->
            // An all-green matrix never reads the jobs payload: the aggregate
            // result already proves every leg succeeded.
            let report = classifyResults productResult toolingResult ""

            for line in report.Lines do
                stdout.WriteLine line

            report.ExitCode
        | Some productResult, Some toolingResult ->
            let jobs =
                match options.JobsFile with
                | Some path -> readJobsFile path
                | None ->
                    match options.Repository, options.RunId with
                    | Some repository, Some runId -> fetch repository runId
                    | _ ->
                        let environmentValue name = nonNull (Environment.GetEnvironmentVariable name)

                        match environmentValue "GITHUB_REPOSITORY", environmentValue "GITHUB_RUN_ID" with
                        | repository, runId
                            when not (String.IsNullOrWhiteSpace repository)
                                 && not (String.IsNullOrWhiteSpace runId) -> fetch repository runId
                        | _ ->
                            Error(
                                "pass -Repository and -RunId (or GITHUB_REPOSITORY and GITHUB_RUN_ID) to read the tooling matrix job results."
                            )

            match jobs with
            | Error message ->
                stdout.WriteLine(errorLine message)
                1
            | Ok jobsJson ->
                let report = classifyResults productResult toolingResult jobsJson

                for line in report.Lines do
                    stdout.WriteLine line

                report.ExitCode

/// CLI entry point.
let main (argv: string array) : int =
    mainWith Console.Out Console.Error fetchJobs (List.ofArray argv)
