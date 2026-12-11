module FunnySharp.Harness.CheckTooling

// The lightweight CI tooling gate: the harness project compiles and the
// repository-wide guards pass. The product build and tests stay in their own CI
// job, so this pipeline never compiles the shipping projects.

open System
open System.IO
open FunnySharp.Harness
open FunnySharp.Harness.Output
open FunnySharp.Harness.Proc
open FunnySharp.Harness.Repo

[<Literal>]
let ToolName = "check-tooling"

[<Literal>]
let HarnessProject = "eng/harness/FunnySharp.Harness.fsproj"

[<Literal>]
let private OutputTailLines = 20

/// One check: a captured child process or an in-process verifier.
type CheckCommand =
    | ChildProcess of exe: string * args: string list
    | Verifier of run: (TextWriter -> TextWriter -> int)

type CheckResult =
    { Name: string
      ExitCode: int }

type CliOptions =
    { RepositoryRoot: string option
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

/// The exact scope of the `tooling` CI job, in order.
let commands (repositoryRoot: string) : (string * CheckCommand) list =
    let verifier name run =
        Verifier(fun stdout stderr -> run stdout stderr (verifierArguments name repositoryRoot))

    [ "harness-build",
      ChildProcess(
          "dotnet",
          MsBuild.argumentsFor "dotnet" [ "build"; HarnessProject; "-p:RestoreLockedMode=true" ]
      )
      "verify-docs-snippets", verifier "verify-docs-snippets" DocsSnippets.mainWith
      "check-action-pins", verifier "check-action-pins" ActionPins.mainWith
      "check-file-sizes", verifier "check-file-sizes" FileSizes.mainWith ]

let private outputTail (text: string) : string list =
    let lines = List.ofArray (splitLines (text.Trim('\n')))
    let count = lines.Length

    if count <= OutputTailLines then
        lines
    else
        lines |> List.skip (count - OutputTailLines)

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

/// Run the checks in order and stop at the first failure.
let runChecks
    (repositoryRoot: string)
    (checks: (string * CheckCommand) list)
    (runner: Runner)
    (stderr: TextWriter)
    : CheckResult list * string option =
    let results = ResizeArray<CheckResult>()
    let mutable failed: string option = None
    let mutable index = 0
    let items = List.toArray checks

    while failed.IsNone && index < items.Length do
        let name, command = items.[index]

        let result =
            try
                runner repositoryRoot name command
            with error ->
                { ExitCode = 1
                  Stdout = ""
                  Stderr = error.Message }

        if result.ExitCode = 0 then
            results.Add
                { Name = name
                  ExitCode = 0 }
        else
            let tail = outputTail (result.Stdout + "\n" + result.Stderr)
            stderr.WriteLine(sprintf "--- %s output (last %d lines) ---" name OutputTailLines)

            for line in tail do
                stderr.WriteLine line

            results.Add
                { Name = name
                  ExitCode = result.ExitCode }

            failed <- Some name

        index <- index + 1

    List.ofSeq results, failed

let private usageLine = "usage: check-tooling [-h] [--repository-root PATH]"

let private helpText =
    String.concat
        "\n"
        [ usageLine
          ""
          "Run the lightweight CI tooling checks: build the harness project, verify documentation snippets, check workflow action pins and check tracked file sizes."
          ""
          "options:"
          "  -h, --help            show this help message and exit"
          "  --repository-root PATH"
          "                        repository root (default: resolved from the current directory)." ]

let private parseArgs (argv: string list) : Result<CliOptions, string> =
    let rec loop (options: CliOptions) (remaining: string list) =
        match remaining with
        | [] -> Ok options
        | "-h" :: _ | "--help" :: _ -> Ok { options with Help = true }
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

    loop { RepositoryRoot = None; Help = false } argv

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
            | Some root -> Ok(Path.GetFullPath root)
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
            let results, failed = runChecks root (commands root) runner stderr

            for result in results do
                if result.ExitCode = 0 then
                    stdout.WriteLine("PASS " + result.Name)
                else
                    stdout.WriteLine(sprintf "FAIL %s (exit code %d)" result.Name result.ExitCode)

            match failed with
            | None ->
                stdout.WriteLine "check-tooling passed."
                0
            | Some name ->
                stdout.WriteLine(sprintf "check-tooling failed at '%s'." name)
                1

/// CLI entry point.
let main (argv: string array) : int =
    let environment = environmentMap () |> Map.add "DOTNET_CLI_UI_LANGUAGE" "en"
    mainWith Console.Out Console.Error Environment.CurrentDirectory (List.ofArray argv) (runCommand environment)
