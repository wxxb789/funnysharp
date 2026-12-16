module FunnySharp.Harness.Cli

open System
open System.IO
open FunnySharp.Harness

/// Build the native argument list without starting dotnet.
let nativeArguments (pipeline: string) (arguments: string list) : Result<string list, string> =
    let rec collect (target: string option) (forwarded: string list) (remaining: string list) =
        let setTarget (value: string) rest =
            if target.IsSome then Error "--project may be specified only once"
            elif String.IsNullOrWhiteSpace value || value.StartsWith "-" then
                Error "argument --project: expected one argument"
            else collect (Some value) forwarded rest
        match remaining with
        | [] ->
            let targetArguments =
                match pipeline, target with
                | "test", Some project -> [ "--project"; project ]
                | "test", None -> [ "--solution"; Repo.SolutionFileName ]
                | _, Some project -> [ project ]
                | _, None -> [ Repo.SolutionFileName ]
            let defaults = if pipeline = "format" then [ "--verify-no-changes"; "--no-restore" ] else []
            Ok ([ pipeline ] @ targetArguments @ defaults @ List.rev forwarded)
        | "--project" :: value :: rest -> setTarget value rest
        | [ "--project" ] -> Error "argument --project: expected one argument"
        | argument :: rest when argument.StartsWith("--project=", StringComparison.Ordinal) ->
            setTarget (argument.Substring "--project=".Length) rest
        | argument :: rest -> collect target (argument :: forwarded) rest
    collect None [] arguments

// Only the evaluation and LOC modules use positional arguments behind named launcher options.
let adaptNamed (values: string list) (switches: string list) (required: string list) (argv: string array) =
    let rec loop options forwarded remaining =
        let takeValue name (value: string) rest =
            if String.IsNullOrWhiteSpace value || value.StartsWith "-" then
                Error(sprintf "argument %s: expected one argument" name)
            elif Map.containsKey name options then Error(sprintf "argument %s: specified more than once" name)
            else loop (Map.add name value options) forwarded rest
        match remaining with
        | [] ->
            match required |> List.tryFind (fun name -> not (Map.containsKey name options)) with
            | Some name -> Error(sprintf "argument %s is required" name)
            | None ->
                let positional = required |> List.map (fun name -> Map.find name options)
                let optional =
                    values
                    |> List.filter (fun name -> not (List.contains name required))
                    |> List.collect (fun name -> Map.tryFind name options |> Option.map (fun value -> [ name; value ]) |> Option.defaultValue [])
                Ok(Array.ofList (positional @ optional @ List.rev forwarded))
        | name :: rest when List.contains name switches -> loop options (name :: forwarded) rest
        | name :: value :: rest when List.contains name values -> takeValue name value rest
        | [ name ] when List.contains name values -> Error(sprintf "argument %s: expected one argument" name)
        | argument :: rest ->
            let equals = argument.IndexOf '='
            if equals > 0 && List.contains (argument.Substring(0, equals)) values then
                takeValue (argument.Substring(0, equals)) (argument.Substring(equals + 1)) rest
            else Error("unrecognized argument: " + argument)
    loop Map.empty [] (List.ofArray argv)

let private native pipeline arguments =
    match nativeArguments pipeline (List.ofArray arguments) with
    | Error message -> Console.Error.WriteLine message; 2
    | Ok command -> Proc.runIn (Repo.repoRoot ()) "dotnet" command

let private adapted prefix values switches required run argv =
    match adaptNamed values switches required argv with
    | Error message -> Console.Error.WriteLine message; 2
    | Ok arguments -> run (Array.append prefix arguments)

let private tooling arguments =
    ToolingVerify.docsVerifier <-
        Some(fun repositoryRoot ->
            use stdout = new StringWriter()
            use stderr = new StringWriter()
            let code = DocsSnippets.mainWith stdout stderr [ "--repository-root"; repositoryRoot ]
            { ExitCode = code; Stdout = stdout.ToString(); Stderr = stderr.ToString() })
    ToolingVerify.main arguments

type Command =
    { Name: string
      Description: string
      Options: string
      Run: string array -> int }

let commands: Command list =
    [ { Name = "build"; Description = "Build the solution or one project."; Options = "[--project <path>] [dotnet build options]"; Run = native "build" }
      { Name = "test"; Description = "Run the solution or one project's tests."; Options = "[--project <path>] [dotnet test options]"; Run = native "test" }
      { Name = "product"; Description = "Build the Release solution and run every unit-test project."; Options = ""; Run = Product.main }
      { Name = "format"; Description = "Verify formatting for the solution or one project."; Options = "[--project <path>] [dotnet format options]"; Run = native "format" }
      { Name = "check-action-pins"; Description = "Check remote GitHub action pins."; Options = "[--repository-root <path>] [--verbose]"; Run = fun args -> ActionPins.main (Array.append [| "--verbose" |] args) }
      { Name = "check-file-sizes"; Description = "Check tracked files against the 1 MiB size guard and waiver staleness."; Options = "[--repository-root <path>]"; Run = FileSizes.main }
      { Name = "check-loc"; Description = "Check hand-written source and config files against the 1,000 LOC cap."; Options = "[--repository-root <path>]"; Run = LocGuard.main }
      { Name = "check-line-endings"; Description = "Check tracked and non-ignored text files for LF-only line endings."; Options = "[--repository-root <path>]"; Run = LineEndings.main }
      { Name = "check-lockfiles"; Description = "Check lockfiles for corporate feeds or legacy SHA-1 entries."; Options = "[--repository-root <path>]"; Run = LockfileHygiene.main }
      { Name = "check-secrets"; Description = "Scan tracked and non-ignored files with gitleaks."; Options = "[--repository-root <path>]"; Run = Secrets.main }
      { Name = "verify-docs-snippets"; Description = "Verify documentation samples against source regions."; Options = "[--repository-root <path>] [--samples-root <path>]"; Run = DocsSnippets.main }
      { Name = "verify-api-baseline"; Description = "Verify the public API baseline."; Options = "[--repository-root <path>] [--write]"; Run = ApiBaseline.main }
      { Name = "verify-tooling"; Description = "Run the local release pre-check."; Options = "[--repository-root <path>] [--json] [--skip-docs] [--skip-format]"; Run = tooling }
      { Name = "check-tooling"; Description = "Run the lightweight CI tooling checks."; Options = "[--repository-root <path>] [--list] [--json]"; Run = CheckTooling.main }
      { Name = "check-ci-results"; Description = "Classify the tooling workflow's matrix and product results."; Options = "-ProductResult <result> -ToolingResult <result> [-Repository <owner/repo>] [-RunId <id>] [-JobsFile <path>]"; Run = CiGate.main }
      { Name = "generate-inventory"; Description = "Regenerate evidence inventories."; Options = "[repository-root] [baseline-root] [ref-pack-dir] [--baseline-root <path>] [--ref-pack-dir <path>] [--output-dir <path>] [--check-inputs]"; Run = Inventory.main }
      { Name = "vertical-slice"; Description = "Verify the package-only vertical slice."; Options = "[--output <path>] [--feed <path>] [--package-feed <url>] [--repository-root <path>] [--no-pack] [--skip-tests] [--skip-measurements] [--json]"; Run = VerticalSlice.main }
      { Name = "verify-performance"; Description = "Verify performance allocation budgets."; Options = "[-RepositoryRoot <path>] [-ReceiptDirectory <path>] [-ObservationProposalPath <path>] [-ManifestPath <path>]"; Run = Performance.main }
      { Name = "generate-performance-docs"; Description = "Generate or verify performance documentation."; Options = "[-RepositoryRoot <path>] [-ManifestPath <path>] [-Verify]"; Run = PerformanceDocs.main }
      { Name = "verify-ruleset"; Description = "Verify required GitHub status checks."; Options = "-RulesetId <id> -ExpectedIntegrationId <id> -OutputPath <path> [-Repository <owner/repo>] [-TargetBranch <branch>]"; Run = Ruleset.main }
      { Name = "compatibility"; Description = "Verify package compatibility consumers."; Options = "-PackageDirectory <path> -OutputDirectory <path> [-RepositoryRoot <path>] [-RuntimeIdentifier <rid>] [-PackageFeed <url>] [-Scenario <name>]"; Run = Compatibility.main }
      { Name = "release"; Description = "Run the canonical release protocol."; Options = "-AttemptId <id> [-OutputDirectory <path>] [-RepositoryRoot <path>] [-CompatibilityRuntimeIdentifier <rid>] [-CompatibilityPackageFeed <url>] [-DistributionFeed <url>] [-SkipBenchmarks]"; Run = ReleaseRun.main }
      { Name = "eval-prep-feed"; Description = "Prepare the coding-evaluation feed."; Options = "[--study <name>]"; Run = adapted [| "prep-feed" |] [ "--study" ] [] [] Evaluation.main }
      { Name = "eval-verify"; Description = "Verify one evaluation solution directory."; Options = "--task <area> --style <style> --run-dir <path> [--round <number>] [--study <name>] [--replay]"; Run = adapted [| "verify" |] [ "--task"; "--style"; "--run-dir"; "--round"; "--study" ] [ "--replay" ] [ "--task"; "--style"; "--run-dir" ] Evaluation.main }
      { Name = "eval-aggregate"; Description = "Aggregate recorded evaluation runs."; Options = "--output <path>"; Run = adapted [| "aggregate" |] [ "--output" ] [] [ "--output" ] Evaluation.main }
      { Name = "rawloc"; Description = "Report call-site line counts."; Options = ""; Run = adapted [||] [] [] [] Loc.main }
      { Name = "loc-extract"; Description = "Extract one named method body."; Options = "--file <path> --method <name>"; Run = adapted [||] [ "--file"; "--method" ] [] [ "--file"; "--method" ] Loc.main } ]

let printHelp (stdout: TextWriter) (selected: Command list) : unit =
    stdout.WriteLine "FunnySharp pipelines:"
    for command in selected do
        stdout.WriteLine(sprintf "  %s: %s" command.Name command.Description)
        stdout.WriteLine(sprintf "    Options: %s" command.Options)
        stdout.WriteLine(sprintf "    dotnet fsi build.fsx -- -p %s --help" command.Name)

let mainWith (stdout: TextWriter) (stderr: TextWriter) (arguments: string array) : int =
    let usageError message =
        stderr.WriteLine("error: " + message)
        stderr.WriteLine "Run: dotnet fsi build.fsx -- --help"
        2
    let normalized =
        let list = List.ofArray arguments
        match list with
        | "--" :: rest -> rest
        | _ -> list
    match normalized with
    | [] | [ "-h" ] | [ "--help" ] -> printHelp stdout commands; 0
    | [ "--list" ] ->
        for command in commands do
            stdout.WriteLine(sprintf "%s\t%s" command.Name command.Description)
        0
    | "-p" :: name :: args ->
        match commands |> List.tryFind (fun command -> command.Name = name) with
        | None -> usageError ("unknown pipeline: " + name)
        | Some command when args |> List.exists (fun arg -> arg = "-h" || arg = "--help") ->
            printHelp stdout [ command ]; 0
        | Some command -> command.Run (Array.ofList args)
    | [ "-p" ] -> usageError "argument -p: expected a pipeline name"
    | argument :: _ -> usageError ("unrecognized argument: " + argument)

let main (arguments: string array) : int =
    mainWith Console.Out Console.Error arguments
