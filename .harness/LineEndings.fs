module FunnySharp.Harness.LineEndings

// LF / EOL hygiene guard: every maintained tracked text file must be stored and
// checked out with LF (index and worktree columns of `git ls-files --eol`), and
// no non-ignored text file may contain CR bytes. Binary files and frozen
// read-only historical archives (marked `-text` in `.gitattributes`) are skipped.

open System
open System.IO
open System.Text.RegularExpressions
open FunnySharp.Harness.Output
open FunnySharp.Harness.Proc
open FunnySharp.Harness.Repo

let private trackedEolPattern =
    Regex(@"^i/(lf|none|-text)\s+w/(lf|none|-text)?\s", RegexOptions.Compiled)

// Frozen read-only historical archives that retain measured bytes, including CRLF.
let private frozenArchivePrefixes =
    [ "eng/evaluation/results/"
      "eng/evaluation/studies/"
      "docs/audits/goal-24-resolution/" ]

let private normalizeRelativePath (relativePath: string) : string =
    relativePath.Replace('\\', '/').TrimStart('/')

let isFrozenArchivePath (relativePath: string) : bool =
    let normalized = normalizeRelativePath relativePath
    frozenArchivePrefixes |> List.exists (fun prefix -> normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))

let private tryExtractEolPath (line: string) : string option =
    let tabIndex = line.IndexOf '\t'
    if tabIndex >= 0 && tabIndex + 1 < line.Length then
        Some(normalizeRelativePath (line.Substring(tabIndex + 1)))
    else
        None

/// The `git ls-files --eol` lines whose index or worktree entry is not LF/none/-text,
/// excluding frozen read-only historical archives.
let trackedEolProblems (lines: string seq) : string list =
    lines
    |> Seq.filter (fun line ->
        if String.IsNullOrWhiteSpace line then
            false
        else
            match tryExtractEolPath line with
            | Some path when isFrozenArchivePath path -> false
            | _ -> not (trackedEolPattern.IsMatch line))
    |> List.ofSeq

/// Relative paths of non-frozen text files that contain a CR byte; binary files
/// (containing a NUL byte) are skipped because their bytes carry no text EOL meaning.
let crTextFiles (root: string) (relativePaths: string seq) : string list =
    [ for rawPath in relativePaths do
          let relativePath = normalizeRelativePath rawPath

          if not (isFrozenArchivePath relativePath) then
              let fullPath = Path.Combine(root, relativePath)

              if File.Exists fullPath then
                  let bytes = File.ReadAllBytes fullPath
                  let isBinary = Array.IndexOf(bytes, 0uy) >= 0

                  if not isBinary && Array.IndexOf(bytes, 13uy) >= 0 then
                      yield relativePath ]
    |> List.sortWith (fun left right -> String.CompareOrdinal(left, right))

type CheckSummary =
    { TrackedCount: int
      CheckedFileCount: int
      BadTrackedEol: string list
      CrFiles: string list }

let checkRepository (repositoryRoot: string) : Result<CheckSummary, string> =
    let root = canonicalPath repositoryRoot

    let eol =
        runCaptureBounded
            (Some root)
            (InheritWith [])
            (TimeSpan.FromSeconds 60.0)
            "git"
            [ "ls-files"; "--eol" ]

    if eol.ExitCode <> 0 then
        Error(sprintf "git ls-files --eol failed with exit code %d: %s" eol.ExitCode (eol.Stderr.Trim()))
    else
        let eolLines =
            splitLines eol.Stdout
            |> Array.filter (fun line -> not (String.IsNullOrWhiteSpace line))

        if eolLines.Length = 0 then
            Error "0 tracked files reported by git ls-files --eol; refusing vacuous EOL check"
        else
            let files =
                runCaptureBounded
                    (Some root)
                    (InheritWith [])
                    (TimeSpan.FromSeconds 60.0)
                    "git"
                    [ "ls-files"; "-co"; "--exclude-standard"; "-z" ]

            if files.ExitCode <> 0 then
                Error(sprintf "git ls-files -co failed with exit code %d: %s" files.ExitCode (files.Stderr.Trim()))
            else
                let filePaths =
                    files.Stdout.Split([| '\000' |], StringSplitOptions.RemoveEmptyEntries)

                Ok
                    { TrackedCount = eolLines.Length
                      CheckedFileCount = filePaths.Length
                      BadTrackedEol = trackedEolProblems eolLines
                      CrFiles = crTextFiles root filePaths }

type private CliOptions =
    { RepositoryRoot: string option
      Help: bool }

let private usageLine = "usage: check-line-endings [-h] [--repository-root PATH]"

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

let mainWith (stdout: TextWriter) (stderr: TextWriter) (argv: string list) : int =
    match parseArgs argv with
    | Error message ->
        stderr.WriteLine usageLine
        stderr.WriteLine("check-line-endings: error: " + message)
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
            match checkRepository root with
            | Error message ->
                stderr.WriteLine("ERROR: " + message)
                2
            | Ok summary ->
                let mutable failed = false

                if not summary.BadTrackedEol.IsEmpty then
                    failed <- true

                    for line in summary.BadTrackedEol do
                        stderr.WriteLine("bad tracked eol: " + line)

                    stderr.WriteLine(
                        sprintf "FAIL: git ls-files --eol reported %d non-LF entry/entries." summary.BadTrackedEol.Length
                    )

                if not summary.CrFiles.IsEmpty then
                    failed <- true

                    for path in summary.CrFiles do
                        stderr.WriteLine("CR byte in text file: " + path)

                    stderr.WriteLine(sprintf "FAIL: %d text file(s) contain CR bytes." summary.CrFiles.Length)

                if failed then
                    1
                else
                    stdout.WriteLine(
                        sprintf
                            "OK: %d tracked and %d non-ignored files clean (LF only)."
                            summary.TrackedCount
                            summary.CheckedFileCount
                    )

                    0

let main (argv: string array) : int =
    mainWith Console.Out Console.Error (List.ofArray argv)
