module FunnySharp.Harness.LockfileHygiene

// Lockfile & dependency-source hygiene guard: scans tracked + untracked-non-ignored
// lockfiles and NuGet.config files (packages.lock.json, NuGet.config, pnpm-lock.yaml,
// package-lock.json, bun.lock, yarn.lock, uv.lock, Cargo.lock) for leaked corporate
// feeds or legacy SHA-1 integrity entries.

open System
open System.IO
open System.Text
open System.Text.RegularExpressions
open FunnySharp.Harness.Output
open FunnySharp.Harness.Proc
open FunnySharp.Harness.Repo

type Finding =
    { Path: string
      Line: int
      Match: string }

    member this.Format() : string =
        sprintf "%s:%d: %s" this.Path this.Line this.Match

let private bannedFeedPatterns =
    [ Regex(@"(?:^|[^A-Za-z0-9_.-])(?:[A-Za-z0-9_-]+\.)*visualstudio\.com(?=$|[:/""'\s<>?#])", RegexOptions.IgnoreCase)
      Regex(@"pkgs\.dev\.azure\.com", RegexOptions.IgnoreCase)
      Regex(@"artifacts\.dev\.azure\.com", RegexOptions.IgnoreCase)
      Regex(@"(?:^|[^A-Za-z0-9_.-])(?:[A-Za-z0-9_-]+\.)*dev\.azure\.com(?=(?::\d+)?/(?:[^\s""'<>?#]*/)?_packaging(?:[/\s""'<>?#]|$))", RegexOptions.IgnoreCase)
      Regex(@"packagefeedproxy(?:\.[A-Za-z0-9._-]+)?", RegexOptions.IgnoreCase)
      Regex(@"\bms-feed\b", RegexOptions.IgnoreCase)
      Regex(@"(?:^|[^A-Za-z0-9_.-])(?:[A-Za-z0-9_-]+\.)*microsoft\.io(?=$|[:/""'\s<>?#])", RegexOptions.IgnoreCase) ]

let private sha1Pattern =
    Regex(@"\bsha1-[A-Za-z0-9+/=_-]{8,}", RegexOptions.IgnoreCase)

let private lockfileNames =
    Set.ofList
        [ "packages.lock.json"
          "pnpm-lock.yaml"
          "package-lock.json"
          "bun.lock"
          "yarn.lock"
          "uv.lock"
          "cargo.lock" ]

let private manifestNames =
    Set.ofList [ "nuget.config" ]

// Frozen read-only historical evaluation archives (AGENTS.md: never hand-edit).
let private frozenArchivePrefixes =
    [ "eng/evaluation/results/"
      "eng/evaluation/studies/" ]

let private isFrozenArchivePath (relativePath: string) : bool =
    let normalized = relativePath.Replace('\\', '/')
    frozenArchivePrefixes |> List.exists (fun prefix -> normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))

let isLockfilePath (relativePath: string) : bool =
    let normalized = relativePath.Replace('\\', '/')
    if isFrozenArchivePath normalized then
        false
    else
        let name = (Path.GetFileName normalized).ToLowerInvariant()
        lockfileNames.Contains name || manifestNames.Contains name

let private isLockfileOnly (relativePath: string) : bool =
    let normalized = relativePath.Replace('\\', '/')
    let name = (Path.GetFileName normalized).ToLowerInvariant()
    lockfileNames.Contains name

/// Inspect one lockfile or NuGet.config's lines for corporate feed URLs or sha1- integrity entries.
let scanText (relativePath: string) (text: string) : Finding list =
    let findings = ResizeArray<Finding>()
    let lines = splitLines text
    let checkSha1 = isLockfileOnly relativePath

    lines
    |> Array.iteri (fun index line ->
        let lineNumber = index + 1
        let seenLine = System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)

        for pattern in bannedFeedPatterns do
            let m = pattern.Match line

            if m.Success then
                let token = m.Value.TrimStart([| '/'; ':'; '"'; '\''; ' '; '\t'; '('; '<'; '=' |])

                if seenLine.Add token then
                    findings.Add
                        { Path = relativePath
                          Line = lineNumber
                          Match = sprintf "disallowed corporate feed reference '%s'" token }

        if checkSha1 then
            let sha1 = sha1Pattern.Match line

            if sha1.Success then
                findings.Add
                    { Path = relativePath
                      Line = lineNumber
                      Match = sprintf "disallowed legacy SHA-1 integrity hash '%s'" sha1.Value })

    List.ofSeq findings

let private listCandidateLockfiles (repositoryRoot: string) : Result<string list, string> =
    let root = canonicalPath repositoryRoot

    let listed =
        runCaptureBounded
            (Some root)
            (InheritWith [])
            (TimeSpan.FromSeconds 60.0)
            "git"
            [ "ls-files"; "-co"; "--exclude-standard"; "-z" ]

    if listed.ExitCode <> 0 then
        Error(sprintf "git ls-files failed with exit code %d: %s" listed.ExitCode (listed.Stderr.Trim()))
    else
        listed.Stdout.Split([| '\000' |], StringSplitOptions.RemoveEmptyEntries)
        |> Array.filter isLockfilePath
        |> Array.sortWith (fun left right -> String.CompareOrdinal(left, right))
        |> Array.toList
        |> Ok

let checkRepository (repositoryRoot: string) : Result<int * Finding list, string> =
    let root = canonicalPath repositoryRoot

    match listCandidateLockfiles root with
    | Error message -> Error message
    | Ok paths ->
        if paths.IsEmpty then
            Error "no lockfiles found; refusing empty lockfile hygiene check"
        else
            let findings = ResizeArray<Finding>()

            for relative in paths do
                let fullPath = Path.Combine(root, relative)

                if File.Exists fullPath then
                    let text = File.ReadAllText(fullPath, Encoding.UTF8)
                    findings.AddRange(scanText relative text)

            Ok(paths.Length, List.ofSeq findings)

type private CliOptions =
    { RepositoryRoot: string option
      Help: bool }

let private usageLine = "usage: check-lockfiles [-h] [--repository-root PATH]"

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
        stderr.WriteLine("check-lockfiles: error: " + message)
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
            | Ok(scannedCount, findings) ->
                if not findings.IsEmpty then
                    for finding in findings do
                        stderr.WriteLine(finding.Format())

                    stderr.WriteLine(
                        sprintf "FAIL: %d lockfile hygiene finding(s) across %d lockfile(s)." findings.Length scannedCount
                    )

                    1
                else
                    stdout.WriteLine(
                        sprintf "OK: %d lockfile(s) checked; no corporate feed URLs or sha1- entries found." scannedCount
                    )

                    0

let main (argv: string array) : int =
    mainWith Console.Out Console.Error (List.ofArray argv)
