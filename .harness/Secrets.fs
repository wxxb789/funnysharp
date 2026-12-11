module FunnySharp.Harness.Secrets

// Secret scan via gitleaks over tracked + untracked-non-ignored working-tree files.
// Fails closed if .gitleaks.toml is missing. When gitleaks is not on PATH, returns
// SKIP locally and FAIL under CI=true.

open System
open System.IO
open System.Runtime.InteropServices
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

[<DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)>]
extern bool private CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes)

[<DllImport("libc", SetLastError = true)>]
extern int private link(string oldpath, string newpath)

let private tryHardLink (source: string) (destination: string) : bool =
    try
        if OperatingSystem.IsWindows() then
            CreateHardLinkW(destination, source, IntPtr.Zero)
        else
            link(source, destination) = 0
    with _ ->
        false

let private pathWithinRoot (root: string) (candidate: string) : bool =
    let comparison =
        if OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() then
            StringComparison.OrdinalIgnoreCase
        else
            StringComparison.Ordinal

    let rootWithSep =
        if root.EndsWith(string Path.DirectorySeparatorChar) then root
        else root + string Path.DirectorySeparatorChar

    String.Equals(candidate, root, comparison)
    || candidate.StartsWith(rootWithSep, comparison)

let private isReparseOrSymlink (path: string) : bool =
    try
        let info = FileInfo path
        if not (isNull info.LinkTarget) then
            true
        elif info.Exists || Directory.Exists path then
            let attrs = File.GetAttributes path
            attrs.HasFlag FileAttributes.ReparsePoint
        else
            false
    with _ ->
        false

let private hasSymlinkAncestor (root: string) (relativePath: string) : bool =
    let segments = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
    let mutable current = root
    let mutable found = false

    for segment in segments do
        if not found then
            current <- Path.Combine(current, segment)

            if isReparseOrSymlink current then
                found <- true

    found

/// Stage tracked + untracked-non-ignored regular files from `root` into `stageRoot`,
/// rejecting any symlink/reparse point or path escaping `root`.
let stageWorkingTree (root: string) (stageRoot: string) (relativePaths: string list) : Result<int, string> =
    let canonicalRoot = canonicalPath root
    Directory.CreateDirectory stageRoot |> ignore
    let mutable staged = 0
    let mutable error: string option = None

    for rawRelative in relativePaths do
        if error.IsNone then
            let normalized = rawRelative.Replace('\\', '/')

            if
                String.IsNullOrWhiteSpace normalized
                || Path.IsPathRooted normalized
                || normalized.Split('/') |> Array.exists (fun seg -> seg = "..")
            then
                error <- Some(sprintf "refusing unsafe relative path '%s' escaping repository root" rawRelative)
            else
                let candidate = Path.GetFullPath(Path.Combine(canonicalRoot, normalized))

                if not (pathWithinRoot canonicalRoot candidate) then
                    error <- Some(sprintf "refusing path '%s' escaping repository root" rawRelative)
                elif hasSymlinkAncestor canonicalRoot normalized then
                    // Verify whether a symlink/reparse point escapes the repository root.
                    let targetPath =
                        try
                            match File.ResolveLinkTarget(candidate, true) with
                            | null -> candidate
                            | resolved -> canonicalPath resolved.FullName
                        with _ ->
                            candidate

                    if not (pathWithinRoot canonicalRoot targetPath) then
                        error <- Some(sprintf "refusing symlink/reparse point '%s' escaping repository root" rawRelative)
                    // Symlinks inside the repository are never dereferenced into staged regular files.
                elif File.Exists candidate then
                    let canonicalSource = canonicalPath candidate

                    if not (pathWithinRoot canonicalRoot canonicalSource) then
                        error <- Some(sprintf "refusing path '%s' resolving outside repository root" rawRelative)
                    else
                        let destination = Path.GetFullPath(Path.Combine(stageRoot, normalized))

                        if not (pathWithinRoot stageRoot destination) then
                            error <- Some(sprintf "refusing staged destination '%s' escaping staging directory" rawRelative)
                        else
                            match Path.GetDirectoryName destination with
                            | null -> ()
                            | dir -> Directory.CreateDirectory dir |> ignore

                            if not (tryHardLink canonicalSource destination) then
                                File.Copy(canonicalSource, destination, true)

                            staged <- staged + 1

    match error with
    | Some message -> Error message
    | None when staged = 0 -> Error "no tracked or non-ignored files found to stage"
    | None -> Ok staged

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

/// Enumerate tracked + untracked-non-ignored files via
/// `git ls-files -z --cached --others --exclude-standard`, stage regular files
/// into a temporary directory (rejecting symlink/reparse escapes and 0-file runs),
/// and run `gitleaks dir` on the staged directory with `-v --redact=100`.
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
            let listed = runner root "git" [ "ls-files"; "-z"; "--cached"; "--others"; "--exclude-standard" ]

            if listed.ExitCode <> 0 then
                Fail(sprintf "git ls-files failed (exit %d)" listed.ExitCode, List.ofArray (splitLines listed.Stderr))
            else
                let relativePaths =
                    listed.Stdout.Split([| '\000' |], StringSplitOptions.RemoveEmptyEntries)
                    |> Array.toList

                if relativePaths.IsEmpty then
                    Fail("no tracked or non-ignored files found to scan", [])
                else
                    let tempDir = Path.Combine(Path.GetTempPath(), "funnysharp-gitleaks-" + Guid.NewGuid().ToString("N"))
                    let stageDir = Path.Combine(tempDir, "tree")
                    Directory.CreateDirectory stageDir |> ignore

                    try
                        match stageWorkingTree root stageDir relativePaths with
                        | Error reason -> Fail(reason, [])
                        | Ok _ ->
                            let reportPath = Path.Combine(tempDir, "report.json")

                            let args =
                                [ "dir"
                                  "."
                                  "--config"
                                  configPath
                                  "--no-banner"
                                  "-v"
                                  "--redact=100"
                                  "--exit-code"
                                  "1"
                                  "--report-format"
                                  "json"
                                  "--report-path"
                                  reportPath ]

                            let outcome = runner stageDir executable args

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
