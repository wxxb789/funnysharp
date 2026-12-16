module FunnySharp.Harness.LocGuard

// Enforces a 1,000 LOC hard cap on tracked hand-written source and config files
// while skipping build outputs, generated artifacts, lockfiles, fixtures, binary
// files, and frozen read-only historical archives.

open System
open System.IO
open System.Text
open FunnySharp.Harness.Proc
open FunnySharp.Harness.Repo

[<Literal>]
let HardCap = 1000

type LocFinding =
    { Path: string
      LineCount: int }

    member this.Format() : string =
        sprintf "%s: %d lines (cap %d)" this.Path this.LineCount HardCap

let private sourceExtensions =
    Set.ofList
        [ ".fs"
          ".fsi"
          ".fsx"
          ".cs"
          ".ts"
          ".tsx"
          ".js"
          ".jsx"
          ".py"
          ".yml"
          ".yaml"
          ".json"
          ".toml"
          ".sh"
          ".ps1" ]

let private excludedDirectorySegments =
    [ "obj/"
      "bin/"
      "artifacts/"
      ".git/"
      "node_modules/"
      "TestResults/"
      "vendor/"
      "third_party/"
      "fixtures/" ]
    |> List.map (fun prefix -> prefix, "/" + prefix)

// Frozen read-only historical archives and machine-generated benchmark/audit manifests.
let private excludedPathPrefixes =
    [ "eng/evaluation/results/"
      "eng/evaluation/studies/"
      "docs/audits/"
      "docs/reviews/"
      "docs/release-evidence/"
      "docs/performance-evidence/"
      "docs/next-stage/"
      "eng/performance/" ]

let private generatedSuffixes =
    [ ".g.cs"
      ".g.fs"
      ".g.i.cs"
      ".designer.cs"
      ".designer.fs" ]

let private lockfileNames =
    Set.ofList
        [ "packages.lock.json"
          "pnpm-lock.yaml"
          "package-lock.json"
          "bun.lock"
          "yarn.lock"
          "uv.lock"
          "cargo.lock" ]

let private normalizeRelativePath (relativePath: string) : string =
    relativePath.Replace('\\', '/').TrimStart('/')

let isExcludedPath (relativePath: string) : bool =
    let normalized = normalizeRelativePath relativePath
    let fileName = Path.GetFileName normalized

    let inExcludedPrefix =
        excludedPathPrefixes
        |> List.exists (fun prefix -> normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))

    let inExcludedDir =
        excludedDirectorySegments
        |> List.exists (fun (prefix, segment) ->
            normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || normalized.Contains(segment, StringComparison.OrdinalIgnoreCase))

    let isGeneratedName =
        generatedSuffixes
        |> List.exists (fun suffix -> fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        || fileName.Contains(".generated.", StringComparison.OrdinalIgnoreCase)

    let isLockfile = lockfileNames.Contains(fileName.ToLowerInvariant())

    inExcludedPrefix || inExcludedDir || isGeneratedName || isLockfile

let isHandWrittenSource (relativePath: string) : bool =
    if isExcludedPath relativePath then
        false
    else
        let normalized = normalizeRelativePath relativePath
        let fileName = Path.GetFileName normalized
        let ext = Path.GetExtension fileName

        if sourceExtensions.Contains(ext.ToLowerInvariant()) then
            true
        else
            fileName.StartsWith("Dockerfile", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("Containerfile", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("Containerfile.", StringComparison.OrdinalIgnoreCase)

let tryCountTextLines (fullPath: string) : int option =
    let bytes = File.ReadAllBytes fullPath

    if Array.IndexOf(bytes, 0uy) >= 0 then
        None
    else
        let text = Encoding.UTF8.GetString bytes
        let mutable count = 0

        for ch in text do
            if ch = '\n' then
                count <- count + 1

        let total =
            if text.Length > 0 && not (text.EndsWith('\n')) then
                count + 1
            else
                count

        Some total

let formatFinding (finding: LocFinding) : string = finding.Format()

let scanFiles (repoRoot: string) (relativePaths: string list) : Result<int * LocFinding list, string> =
    if relativePaths.IsEmpty then
        Error "0 tracked files found; refusing vacuous LOC guard pass"
    else
        let mutable scanned = 0
        let findings = ResizeArray<LocFinding>()

        for rawPath in relativePaths do
            let relativePath = normalizeRelativePath rawPath

            if isHandWrittenSource relativePath then
                let fullPath = Path.Combine(repoRoot, relativePath)

                if File.Exists fullPath then
                    match tryCountTextLines fullPath with
                    | None -> ()
                    | Some lineCount ->
                        scanned <- scanned + 1

                        if lineCount > HardCap then
                            findings.Add { Path = relativePath; LineCount = lineCount }

        if scanned = 0 then
            Error "0 hand-written source files found; refusing vacuous LOC guard pass"
        else
            let sorted =
                findings
                |> Seq.sortBy (fun f -> f.Path)
                |> Seq.toList

            Ok(scanned, sorted)

let checkRepository (repositoryRoot: string) : Result<int * LocFinding list, string> =
    let root = canonicalPath repositoryRoot

    let listed =
        runCaptureBounded
            (Some root)
            (InheritWith [])
            (TimeSpan.FromSeconds 60.0)
            "git"
            [ "ls-files"; "-z"; "--cached"; "--others"; "--exclude-standard" ]

    if listed.ExitCode <> 0 then
        Error(sprintf "git ls-files -z failed with exit code %d: %s" listed.ExitCode (listed.Stderr.Trim()))
    else
        let paths =
            listed.Stdout.Split([| '\000' |], StringSplitOptions.RemoveEmptyEntries)
            |> Array.toList

        scanFiles root paths

type private CliOptions =
    { RepositoryRoot: string option
      Help: bool }

let private usageLine = "usage: check-loc [-h] [--repository-root PATH]"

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
        stderr.WriteLine("check-loc: error: " + message)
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
                        stderr.WriteLine(formatFinding finding)

                    stderr.WriteLine(
                        sprintf
                            "FAIL: %d hand-written source file(s) exceed the %d-line cap (scanned %d)."
                            findings.Length
                            HardCap
                            scannedCount
                    )

                    1
                else
                    stdout.WriteLine(
                        sprintf "OK: %d hand-written source file(s) checked; all <= %d lines." scannedCount HardCap
                    )

                    0

let main (argv: string array) : int =
    mainWith Console.Out Console.Error (List.ofArray argv)
