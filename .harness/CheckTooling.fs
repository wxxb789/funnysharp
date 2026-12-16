module FunnySharp.Harness.CheckTooling

// The lightweight CI tooling gate: builds the harness project and runs all
// repository-wide guards in declared order (never fail-fast), reporting per-check
// timings, slowest-first summary, --list, --json (schema_version: 1), and a
// unified GATE: PASS / GATE: PASS (partial: ...) / GATE: FAIL footer.

open System
open System.Diagnostics
open System.IO
open System.Text.Json
open FunnySharp.Harness
open FunnySharp.Harness.Output
open FunnySharp.Harness.Proc
open FunnySharp.Harness.Repo

[<Literal>]
let ToolName = "check-tooling"

[<Literal>]
let HarnessProject = ".harness/FunnySharp.Harness.fsproj"

[<Literal>]
let private OutputTailLines = 20

/// One check: a captured child process or an in-process verifier.
type CheckCommand =
    | ChildProcess of exe: string * args: string list
    | Verifier of run: (TextWriter -> TextWriter -> int)

type CheckSpec =
    { Id: string
      Title: string
      Optional: bool
      Command: CheckCommand }

type CheckResult =
    { Name: string
      Title: string
      Status: string // PASS | FAIL | SKIP
      ExitCode: int
      Detail: string
      DurationMs: int64
      FailureTail: string list }

type CliOptions =
    { RepositoryRoot: string option
      List: bool
      Json: bool
      Help: bool }

/// Receives the repository root, the check name and the command; tests replace it with a fake.
type Runner = string -> string -> CheckCommand -> ProcessResult

/// Arguments for one in-process verifier; the action-pin check reports every
/// scanned workflow like build.fsx's direct command does.
let verifierArguments (name: string) (repositoryRoot: string) : string list =
    [ if name = "check-action-pins" then
          "--verbose"
      "--repository-root"
      repositoryRoot ]

let private secretsEnv () = environmentMap ()

/// Full check specifications in declared execution order.
let checkSpecs (repositoryRoot: string) : CheckSpec list =
    let verifier name run =
        Verifier(fun stdout stderr -> run stdout stderr (verifierArguments name repositoryRoot))

    let secretsVerifier =
        Verifier(fun stdout stderr ->
            let env = secretsEnv ()
            Secrets.mainWith
                stdout
                stderr
                env
                (findExecutable "gitleaks")
                (fun cwd exe args -> runCaptureBounded (Some cwd) (InheritWith []) (TimeSpan.FromSeconds 300.0) exe args)
                [ "--repository-root"; repositoryRoot ])

    [ { Id = "harness-build"
        Title = "Build harness project"
        Optional = false
        Command =
          ChildProcess(
              "dotnet",
              MsBuild.argumentsFor "dotnet" [ "build"; HarnessProject; "-p:RestoreLockedMode=true" ]
          ) }
      { Id = "verify-docs-snippets"
        Title = "Verify documentation snippets"
        Optional = false
        Command = verifier "verify-docs-snippets" DocsSnippets.mainWith }
      { Id = "check-action-pins"
        Title = "Check workflow action pins"
        Optional = false
        Command = verifier "check-action-pins" ActionPins.mainWith }
      { Id = "check-file-sizes"
        Title = "Check tracked file sizes and waivers"
        Optional = false
        Command = verifier "check-file-sizes" FileSizes.mainWith }
      { Id = "check-loc"
        Title = "Check hand-written source files <= 1,000 LOC"
        Optional = false
        Command = verifier "check-loc" LocGuard.mainWith }
      { Id = "check-line-endings"
        Title = "Check LF line endings on tracked and non-ignored text files"
        Optional = false
        Command = verifier "check-line-endings" LineEndings.mainWith }
      { Id = "check-lockfiles"
        Title = "Check lockfile feed and hash hygiene"
        Optional = false
        Command = verifier "check-lockfiles" LockfileHygiene.mainWith }
      { Id = "check-secrets"
        Title = "Scan tracked and non-ignored files with gitleaks"
        Optional = true
        Command = secretsVerifier } ]

/// The exact scope of the `tooling` CI job, in order.
let commands (repositoryRoot: string) : (string * CheckCommand) list =
    checkSpecs repositoryRoot |> List.map (fun spec -> spec.Id, spec.Command)

let private optionalIds =
    Set.ofList [ "check-secrets" ]

let private titleMap (repositoryRoot: string) =
    checkSpecs repositoryRoot |> List.map (fun spec -> spec.Id, spec.Title) |> Map.ofList

let private outputTail (text: string) : string list =
    let lines =
        splitLines (text.Trim('\n'))
        |> Array.filter (fun line -> not (String.IsNullOrWhiteSpace line))
        |> List.ofArray

    let count = lines.Length

    if count <= OutputTailLines then
        lines
    else
        lines |> List.skip (count - OutputTailLines)

let private summaryLine (text: string) : string =
    splitLines text
    |> Array.map (fun line -> line.Trim())
    |> Array.filter (fun line -> not (String.IsNullOrWhiteSpace line))
    |> Array.tryLast
    |> Option.defaultValue ""

/// The production runner: captured children and captured in-process verifiers.
let runCommand (environment: Map<string, string>) : Runner =
    fun repositoryRoot _ command ->
        match command with
        | ChildProcess(exe, args) -> ToolingVerify.runChildProcess exe args environment repositoryRoot
        | Verifier run ->
            use stdout = new StringWriter()
            use stderr = new StringWriter()

            let exitCode =
                try
                    run stdout stderr
                with error ->
                    stderr.WriteLine("ERROR: " + error.Message)
                    1

            { ExitCode = exitCode
              Stdout = stdout.ToString()
              Stderr = stderr.ToString() }

/// Run all checks in declared order (never fail-fast), collecting timings and bounded failure tails.
let runChecks
    (repositoryRoot: string)
    (checks: (string * CheckCommand) list)
    (runner: Runner)
    (stderr: TextWriter)
    : CheckResult list * string list =
    let titles = titleMap repositoryRoot
    let results = ResizeArray<CheckResult>()
    let failed = ResizeArray<string>()

    for name, command in checks do
        let title = Map.tryFind name titles |> Option.defaultValue name
        let sw = Stopwatch.StartNew()

        let result =
            try
                runner repositoryRoot name command
            with error ->
                { ExitCode = 1
                  Stdout = ""
                  Stderr = error.Message }

        sw.Stop()
        let elapsedMs = sw.ElapsedMilliseconds

        if result.ExitCode = 0 then
            let detail = summaryLine result.Stdout
            results.Add
                { Name = name
                  Title = title
                  Status = "PASS"
                  ExitCode = 0
                  Detail = if String.IsNullOrEmpty detail then "ok" else detail
                  DurationMs = elapsedMs
                  FailureTail = [] }
        elif result.ExitCode = Secrets.SkipExitCode && optionalIds.Contains name then
            let reason = summaryLine result.Stdout
            results.Add
                { Name = name
                  Title = title
                  Status = "SKIP"
                  ExitCode = 0
                  Detail = if String.IsNullOrEmpty reason then "skipped" else reason
                  DurationMs = elapsedMs
                  FailureTail = [] }
        else
            let tail = outputTail (result.Stdout + "\n" + result.Stderr)
            stderr.WriteLine(sprintf "--- %s output (last %d lines) ---" name OutputTailLines)

            for line in tail do
                stderr.WriteLine line

            let detail =
                match summaryLine result.Stderr with
                | "" -> sprintf "exit code %d" result.ExitCode
                | line -> sprintf "exit code %d: %s" result.ExitCode line

            results.Add
                { Name = name
                  Title = title
                  Status = "FAIL"
                  ExitCode = result.ExitCode
                  Detail = detail
                  DurationMs = elapsedMs
                  FailureTail = tail }

            failed.Add name

    List.ofSeq results, List.ofSeq failed

let private formatSeconds (ms: int64) : string =
    sprintf "%.1fs" (float ms / 1000.0)

let renderJson (results: CheckResult list) (ok: bool) (partial: string list) : string =
    let checks =
        results
        |> List.map (fun item ->
            dict [ "id", box item.Name
                   "status", box item.Status
                   "detail", box item.Detail
                   "ms", box item.DurationMs ])
        |> List.toArray

    let payload =
        dict [ "schema_version", box 1
               "ok", box ok
               "partial", box (List.toArray partial)
               "checks", box checks ]

    JsonSerializer.Serialize(payload, JsonSerializerOptions(WriteIndented = true))

let private usageLine = "usage: check-tooling [-h] [--list] [--json] [--repository-root PATH]"

let private helpText =
    String.concat
        "\n"
        [ usageLine
          ""
          "Run the lightweight CI tooling checks in declared order: harness build, documentation snippets, action pins, tracked file sizes, LOC guard, line endings, lockfile hygiene, and gitleaks secret scan."
          ""
          "options:"
          "  -h, --help            show this help message and exit"
          "  --list                list check ids and exit"
          "  --json                emit machine-readable JSON (schema_version: 1)"
          "  --repository-root PATH"
          "                        repository root (default: resolved from the harness location)." ]

let private parseArgs (argv: string list) : Result<CliOptions, string> =
    let rec loop (options: CliOptions) (remaining: string list) =
        match remaining with
        | [] -> Ok options
        | "-h" :: _ | "--help" :: _ -> Ok { options with Help = true }
        | "--list" :: rest -> loop { options with List = true } rest
        | "--json" :: rest -> loop { options with Json = true } rest
        | "--repository-root" :: value :: rest ->
            if String.IsNullOrWhiteSpace value || value.StartsWith "-" then
                Error "argument --repository-root: expected one argument"
            else
                loop { options with RepositoryRoot = Some value } rest
        | [ "--repository-root" ] -> Error "argument --repository-root: expected one argument"
        | arg :: rest when arg.StartsWith("--repository-root=") ->
            let value = arg.Substring("--repository-root=".Length)

            if String.IsNullOrWhiteSpace value || value.StartsWith "-" then
                Error "argument --repository-root: expected one argument"
            else
                loop { options with RepositoryRoot = Some value } rest
        | arg :: _ -> Error("unrecognized argument: " + arg)

    loop { RepositoryRoot = None; List = false; Json = false; Help = false } argv

/// Run the pipeline writing to the supplied writers with an injectable check runner.
let mainWith
    (stdout: TextWriter)
    (stderr: TextWriter)
    (startDirectory: string)
    (argv: string list)
    (runner: Runner)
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
        let repositoryRoot =
            match options.RepositoryRoot with
            | Some root -> Ok(canonicalPath root)
            | None ->
                match tryFindRootFromHarnessLocation () with
                | Some root -> Ok root
                | None ->
                    match tryFindRootFrom startDirectory with
                    | Some root -> Ok root
                    | None ->
                        Error(
                            sprintf
                                "'%s' is not inside a FunnySharp checkout; the repository root could not be found."
                                startDirectory
                        )

        match repositoryRoot with
        | Error message ->
            stderr.WriteLine("ERROR: " + message)
            stderr.WriteLine "  Remediation: run this pipeline from a FunnySharp checkout or pass --repository-root <path>."
            2
        | Ok root ->
            let specs = checkSpecs root

            if options.List then
                for spec in specs do
                    let qualifier = if spec.Optional then "optional" else "required"
                    stdout.WriteLine(sprintf "%s\t%s\t%s" spec.Id qualifier spec.Title)

                0
            else
                let checkList = specs |> List.map (fun spec -> spec.Id, spec.Command)
                let results, failed = runChecks root checkList runner (if options.Json then TextWriter.Null else stderr)

                if results.IsEmpty then
                    stderr.WriteLine "ERROR: zero checks executed."
                    1
                else
                    let partial =
                        results
                        |> List.filter (fun r -> r.Status = "SKIP")
                        |> List.map (fun r -> r.Name)

                    let ok = failed.IsEmpty

                    if options.Json then
                        stdout.WriteLine(renderJson results ok partial)
                    else
                        for result in results do
                            stdout.WriteLine(
                                sprintf
                                    "%s  %s (%s) [%s]"
                                    (result.Status.PadRight 4)
                                    result.Name
                                    result.Detail
                                    (formatSeconds result.DurationMs)
                            )

                        stdout.WriteLine ""
                        stdout.WriteLine "Timing (slowest first):"

                        for item in results |> List.sortByDescending (fun r -> r.DurationMs) do
                            stdout.WriteLine(sprintf "  %s  %s" (formatSeconds item.DurationMs) item.Name)

                        let passedCount = results |> List.filter (fun r -> r.Status = "PASS") |> List.length
                        let failedCount = failed.Length
                        let skippedCount = partial.Length
                        stdout.WriteLine(sprintf "%d passed, %d failed, %d skipped" passedCount failedCount skippedCount)

                        if not ok then
                            stdout.WriteLine "GATE: FAIL"
                        elif partial.IsEmpty then
                            stdout.WriteLine "GATE: PASS"
                        else
                            stdout.WriteLine(sprintf "GATE: PASS (partial: %s)" (String.concat ", " partial))

                    if ok then 0 else 1

/// CLI entry point.
let main (argv: string array) : int =
    let environment = environmentMap () |> Map.add "DOTNET_CLI_UI_LANGUAGE" "en"
    mainWith Console.Out Console.Error Environment.CurrentDirectory (List.ofArray argv) (runCommand environment)
