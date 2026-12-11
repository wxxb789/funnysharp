module FunnySharp.Harness.Secrets

// Secret scan via gitleaks over tracked + untracked-non-ignored working-tree files.
// Fails closed if .gitleaks.toml is missing. When gitleaks is not on PATH, returns
// SKIP locally and FAIL under CI=true.

open System
open System.IO
open System.Text.Json
open FunnySharp.Harness.Output
open FunnySharp.Harness.Proc
open FunnySharp.Harness.Repo

[<Literal>]
let ConfigFileName = ".gitleaks.toml"

/// Exit code used internally by CheckTooling to distinguish optional SKIP from PASS/FAIL.
[<Literal>]
let SkipExitCode = 77

type ScanStatus =
    | Pass of detail: string
    | Skip of reason: string
    | Fail of detail: string * lines: string list

type CommandRunner = string -> string -> string list -> ProcessResult

let private defaultRunner (workingDirectory: string) (exe: string) (args: string list) : ProcessResult =
    runCaptureBounded (Some workingDirectory) (InheritWith []) (TimeSpan.FromSeconds 300.0) exe args

let private isCi (env: Map<string, string>) : bool =
    match Map.tryFind "CI" env with
    | Some value ->
        let trimmed = value.Trim().ToLowerInvariant()
        trimmed = "true" || trimmed = "1" || trimmed = "yes"
    | None -> false

let private parseLeakLines (reportPath: string) : string list option =
    try
        if not (File.Exists reportPath) then
            None
        else
            use doc = JsonDocument.Parse(File.ReadAllText reportPath)

            if doc.RootElement.ValueKind <> JsonValueKind.Array then
                None
            else
                let lines = ResizeArray<string>()

                for item in doc.RootElement.EnumerateArray() do
                    if item.ValueKind = JsonValueKind.Object then
                        let prop (name: string) (fallback: string) =
                            let mutable v = Unchecked.defaultof<JsonElement>

                            if item.TryGetProperty(name, &v) then
                                match v.ValueKind with
                                | JsonValueKind.String -> Option.ofObj (v.GetString()) |> Option.defaultValue fallback
                                | JsonValueKind.Number -> v.ToString()
                                | _ -> fallback
                            else
                                fallback

                        lines.Add(sprintf "%s:%s: %s" (prop "File" "?") (prop "StartLine" "?") (prop "RuleID" "secret"))

                Some(List.ofSeq lines)
    with _ ->
        None

/// Stage tracked + untracked-non-ignored files that are not excluded by .gitignore,
/// then run `gitleaks dir` with the committed `.gitleaks.toml`.
/// Note: gitleaks `dir` honours `.gitignore` automatically when run on a git worktree
/// or directory, so scanning the repository root directly covers tracked + untracked
/// non-ignored files without copying 700 MB of historical archives.
let runScan
    (repositoryRoot: string)
    (env: Map<string, string>)
    (findGitleaks: Map<string, string> -> string option)
    (runner: CommandRunner)
    : ScanStatus =
    let root = canonicalPath repositoryRoot
    let configPath = Path.Combine(root, ConfigFileName)

    if not (File.Exists configPath) then
        Fail(sprintf "missing committed gitleaks config: %s" configPath, [])
    else
        match findGitleaks env with
        | None ->
            if isCi env then
                Fail("gitleaks not found on PATH; CI=true requires the secret scan", [])
            else
                Skip "gitleaks not found on PATH; install it or run with CI=true to require it"
        | Some executable ->
            // Verify the working tree has at least one tracked/non-ignored file (no empty instrument).
            let listed = runner root "git" [ "ls-files"; "-co"; "--exclude-standard" ]

            if listed.ExitCode <> 0 then
                Fail(sprintf "git ls-files failed (exit %d)" listed.ExitCode, List.ofArray (splitLines listed.Stderr))
            elif String.IsNullOrWhiteSpace listed.Stdout then
                Fail("no tracked or non-ignored files found to scan", [])
            else
                let tempDir = Path.Combine(Path.GetTempPath(), "funnysharp-gitleaks-" + Guid.NewGuid().ToString("N"))
                Directory.CreateDirectory tempDir |> ignore

                try
                    let reportPath = Path.Combine(tempDir, "report.json")

                    let args =
                        [ "dir"
                          "."
                          "--config"
                          configPath
                          "--no-banner"
                          "--redact"
                          "--exit-code"
                          "1"
                          "--report-format"
                          "json"
                          "--report-path"
                          reportPath ]

                    let outcome = runner root executable args

                    if outcome.ExitCode = 0 then
                        Pass "gitleaks: no leaks found"
                    elif outcome.ExitCode = 1 then
                        match parseLeakLines reportPath with
                        | None -> Fail("gitleaks reported leaks but its JSON report was unreadable", [])
                        | Some [] -> Fail("gitleaks exited 1 but its JSON report contains no findings", [])
                        | Some leaks ->
                            Fail(sprintf "gitleaks: %d leak(s) found" leaks.Length, leaks |> List.truncate 25)
                    else
                        let tail =
                            splitLines (outcome.Stdout + "\n" + outcome.Stderr)
                            |> Array.filter (fun l -> not (String.IsNullOrWhiteSpace l))
                            |> Array.toList
                            |> List.truncate 20

                        Fail(sprintf "gitleaks failed to run (exit %d)" outcome.ExitCode, tail)
                finally
                    try
                        if Directory.Exists tempDir then
                            Directory.Delete(tempDir, true)
                    with _ ->
                        ()

type private CliOptions =
    { RepositoryRoot: string option
      Help: bool }

let private usageLine = "usage: check-secrets [-h] [--repository-root PATH]"

let private parseArgs (argv: string list) : Result<CliOptions, string> =
    let rec loop (options: CliOptions) (remaining: string list) =
        match remaining with
        | [] -> Ok options
        | ("-h" | "--help") :: _ -> Ok { options with Help = true }
        | "--repository-root" :: value :: rest -> loop { options with RepositoryRoot = Some value } rest
        | [ "--repository-root" ] -> Error "argument --repository-root: expected one argument"
        | arg :: rest when arg.StartsWith("--repository-root=", StringComparison.Ordinal) ->
            loop { options with RepositoryRoot = Some(arg.Substring("--repository-root=".Length)) } rest
        | arg :: _ -> Error("unrecognized argument: " + arg)

    loop { RepositoryRoot = None; Help = false } argv

let mainWith
    (stdout: TextWriter)
    (stderr: TextWriter)
    (env: Map<string, string>)
    (findGitleaks: Map<string, string> -> string option)
    (runner: CommandRunner)
    (argv: string list)
    : int =
    match parseArgs argv with
    | Error message ->
        stderr.WriteLine usageLine
        stderr.WriteLine("check-secrets: error: " + message)
        2
    | Ok options when options.Help ->
        stdout.WriteLine usageLine
        0
    | Ok options ->
        let rootOption =
            match options.RepositoryRoot with
            | Some root -> Some(canonicalPath root)
            | None -> tryFindRootFromHarnessLocation ()

        match rootOption with
        | None ->
            stderr.WriteLine "ERROR: repository root could not be found; pass --repository-root <path>."
            2
        | Some root ->
            match runScan root env findGitleaks runner with
            | Pass detail ->
                stdout.WriteLine("OK: " + detail)
                0
            | Skip reason ->
                stdout.WriteLine("SKIP: " + reason)
                SkipExitCode
            | Fail(detail, lines) ->
                for line in lines do
                    stderr.WriteLine line

                stderr.WriteLine("FAIL: " + detail)
                1

let main (argv: string array) : int =
    let env = environmentMap ()
    let code = mainWith Console.Out Console.Error env (findExecutable "gitleaks") defaultRunner (List.ofArray argv)
    if code = SkipExitCode then 0 else code
