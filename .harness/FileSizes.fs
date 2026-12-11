module FunnySharp.Harness.FileSizes

// Tracked-file size guard. The tracked tree, not Git history, is the boundary:
// a new file above 1 MiB fails unless it is named in the explicit legacy
// allowlist. New evidence files are never absorbed by a wildcard.

open System
open System.IO
open FunnySharp.Harness.Output
open FunnySharp.Harness.Proc
open FunnySharp.Harness.Repo

/// The largest tracked file a new path may add: 1 MiB.
[<Literal>]
let MaxTrackedBytes = 1048576L

/// Exact paths that were already tracked when the guard landed.
[<Literal>]
let AllowlistRelativePath = ".harness/waivers/large-tracked-files.allowlist"

type TrackedFile =
    { Path: string
      Size: int64 }

let violationMessage (file: TrackedFile) : string =
    sprintf
        "%s is %d bytes, above the %d-byte limit; only pre-existing legacy files belong in %s"
        file.Path
        file.Size
        MaxTrackedBytes
        AllowlistRelativePath

/// Parse the allowlist: one exact repository-relative path per line, with
/// blank lines and `#` comments ignored. Only line endings are normalized;
/// leading and trailing spaces are part of a legal path and are preserved.
let parseAllowlist (text: string) : Set<string> =
    splitLines text
    |> Array.map (fun line -> line.TrimEnd('\r').Replace('\\', '/'))
    |> Array.filter (fun line -> not (String.IsNullOrWhiteSpace line) && not (line.StartsWith("#", StringComparison.Ordinal)))
    |> Set.ofArray

/// Every oversized tracked file whose exact path is not in the legacy allowlist.
let findViolations (allowlist: Set<string>) (files: TrackedFile seq) : TrackedFile list =
    files
    |> Seq.filter (fun file -> file.Size > MaxTrackedBytes && not (allowlist.Contains file.Path))
    |> Seq.sortBy (fun file -> file.Path)
    |> List.ofSeq

/// Every path in the allowlist that no longer matches a tracked file above 1 MiB.
let findStaleAllowlistEntries (allowlist: Set<string>) (files: TrackedFile seq) : string list =
    let oversizedPaths =
        files
        |> Seq.filter (fun file -> file.Size > MaxTrackedBytes)
        |> Seq.map (fun file -> file.Path)
        |> Set.ofSeq

    Set.difference allowlist oversizedPaths
    |> Set.toList
    |> List.sortWith (fun left right -> String.CompareOrdinal(left, right))

let staleEntryMessage (path: string) : string =
    sprintf
        "%s is listed in %s but is no longer a tracked file above %d bytes; remove stale waiver entries"
        path
        AllowlistRelativePath
        MaxTrackedBytes

let readAllowlist (repositoryRoot: string) : Result<string, string> =
    let path = Path.Combine(repositoryRoot, AllowlistRelativePath)

    if File.Exists path then
        Ok(File.ReadAllText path)
    else
        Error(sprintf "the tracked-file allowlist '%s' was not found." AllowlistRelativePath)

let private splitNul (text: string) : string array =
    text.Split([| '\000' |], StringSplitOptions.RemoveEmptyEntries)

let private parseTreeEntry (entry: string) : TrackedFile option =
    let separator = entry.IndexOf '\t'

    if separator < 0 then
        invalidArg "entry" "a git ls-tree entry has no path separator"

    let metadata = entry.Substring(0, separator).Split(' ', StringSplitOptions.RemoveEmptyEntries)

    if metadata.Length < 4 then
        invalidArg "entry" "a git ls-tree entry has no type and size"

    if metadata.[1] <> "blob" then
        // Submodules are commit entries without a blob size and cannot carry
        // repository evidence files themselves.
        None
    else
        match Int64.TryParse metadata.[3] with
        | true, size -> Some { Path = entry.Substring(separator + 1); Size = size }
        | _ -> invalidArg "entry" "a git ls-tree entry has no numeric size"

/// The tracked files at HEAD and their committed blob sizes, as Git stores them.
/// Git's blob sizes do not depend on the checkout's line endings or on sparse
/// files; uncommitted working-tree edits are intentionally outside this guard.
let listTrackedFiles (repositoryRoot: string) : Result<TrackedFile list, string> =
    let root = Path.GetFullPath repositoryRoot
    let listed = runCaptureIn (Some root) "git" [ "ls-tree"; "-r"; "-l"; "-z"; "HEAD" ] |> Async.RunSynchronously

    if listed.ExitCode <> 0 then
        Error(sprintf "git ls-tree HEAD failed with exit code %d: %s" listed.ExitCode (listed.Stderr.Trim()))
    else
        try
            listed.Stdout
            |> splitNul
            |> Array.choose parseTreeEntry
            |> Array.toList
            |> Ok
        with error ->
            Error(sprintf "could not read the tracked tree: %s" error.Message)

// ---- Command line ----

type private CliOptions =
    { RepositoryRoot: string option
      Help: bool }

let private usageLine = "usage: check-file-sizes [-h] [--repository-root PATH]"

let private helpText =
    String.concat
        "\n"
        [ usageLine
          ""
          "Fail when a file tracked at HEAD is larger than 1 MiB and not in .harness/waivers/large-tracked-files.allowlist."
          ""
          "options:"
          "  -h, --help            show this help message and exit"
          "  --repository-root PATH"
          "                        repository root (default: resolved from the harness location)." ]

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
        | arg :: _ -> Error("unrecognized arguments: " + arg)

    loop { RepositoryRoot = None; Help = false } argv

/// Run the guard. Returns 0 when clean, 1 on findings, 2 on an environment or usage failure.
let mainWith (stdout: TextWriter) (stderr: TextWriter) (argv: string list) : int =
    match parseArgs argv with
    | Error message ->
        stderr.WriteLine usageLine
        stderr.WriteLine("check-file-sizes: error: " + message)
        2
    | Ok options when options.Help ->
        stdout.WriteLine helpText
        0
    | Ok options ->
        let repositoryRoot =
            match options.RepositoryRoot with
            | Some root -> Some(Path.GetFullPath root)
            | None -> tryFindRootFromHarnessLocation ()

        match repositoryRoot with
        | None ->
            stderr.WriteLine("ERROR: the repository root could not be found; pass --repository-root <path>.")
            2
        | Some root ->
            match readAllowlist root, listTrackedFiles root with
            | Error message, _ | _, Error message ->
                stderr.WriteLine("ERROR: " + message)
                2
            | Ok allowlistText, Ok files ->
                let allowlist = parseAllowlist allowlistText
                let findings = findViolations allowlist files
                let stale = findStaleAllowlistEntries allowlist files

                if not findings.IsEmpty || not stale.IsEmpty then
                    for finding in findings do
                        stderr.WriteLine(violationMessage finding)

                    for entry in stale do
                        stderr.WriteLine(staleEntryMessage entry)

                    if not findings.IsEmpty then
                        stderr.WriteLine(
                            sprintf
                                "FAIL: %d tracked file(s) exceed 1 MiB outside the %d legacy allowlist entries."
                                findings.Length
                                allowlist.Count
                        )

                    if not stale.IsEmpty then
                        stderr.WriteLine(
                            sprintf
                                "FAIL: %d stale waiver entry/entries in %s no longer match an oversized tracked file."
                                stale.Length
                                AllowlistRelativePath
                        )

                    1
                else
                    stdout.WriteLine(
                        sprintf
                            "OK: %d tracked file(s) checked; no file exceeds 1 MiB outside the %d legacy allowlist entries."
                            files.Length
                            allowlist.Count
                    )

                    0

/// Entry point.
let main (argv: string array) : int =
    mainWith Console.Out Console.Error (List.ofArray argv)
