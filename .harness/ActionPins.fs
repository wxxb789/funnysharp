module FunnySharp.Harness.ActionPins

// Workflow action-pin guard powered by YamlDotNet (no regex YAML parsing).
// Every remote `uses:` in .github/workflows/*.yml and *.yaml must be pinned as
// owner/repo@<40-hex-sha> with a trailing `# <version>` comment, local actions
// (`./...`) are exempt, release.yml's `actions/*` pins stay with
// ReleaseProtocolTests.fs / ToolingWorkflowParityTests.fs, and tooling.yml must
// take the uv version from uv.toml rather than a `with: version:` input.

open System
open System.IO
open System.Text
open System.Text.RegularExpressions
open YamlDotNet.RepresentationModel
open FunnySharp.Harness.Output
open FunnySharp.Harness.Repo

let private workflowSuffixes = [ ".yml"; ".yaml" ]

// release.yml's `actions/*` pins stay with ReleaseProtocolTests.fs and
// ToolingWorkflowParityTests.fs; checking them here would create a divergent
// second owner for the same pins.
let private releaseWorkflowNames = Set.ofList [ "release.yml"; "release.yaml" ]
let private frozenActionOwner = "actions"
let private toolingWorkflowName = "tooling.yml"
let private uvSetupAction = "astral-sh/setup-uv"
let private uvPinFileName = "uv.toml"

let private uvRequiredVersionPattern =
    Regex(
        @"^[ \t]*required-version[ \t]*=[ \t]*['""]==\d+\.\d+\.\d+['""][ \t]*$",
        RegexOptions.Multiline
    )

let private pinnedReferencePattern =
    Regex(@"^(?<owner>[^/@\s]+)/(?<repo>[^/@\s]+)@(?<sha>[0-9a-f]{40})$")

let private toPosix (path: string) : string =
    path.Replace('\\', '/')

let private relativePosix (repositoryRoot: string) (path: string) : string =
    let root = canonicalPath repositoryRoot
    let full = canonicalPath path
    let relative = Path.GetRelativePath(root, full)
    if relative.StartsWith("..") || Path.IsPathRooted relative then
        toPosix full
    else
        toPosix relative

let private readTextReplacing (path: string) : string =
    File.ReadAllText(path, Encoding.UTF8)

/// One pinning violation at a precise file:line location.
type Finding =
    { Path: string
      Line: int
      Message: string }

    member this.Format(repositoryRoot: string) : string =
        let relative = relativePosix repositoryRoot this.Path
        sprintf "%s:%d: %s" relative this.Line this.Message

/// A `uses:` reference extracted from a parsed YAML mapping node.
type UsesReference =
    { Line: int
      Reference: string
      Comment: string
      VersionInputLine: int option }

    member this.IsLocal: bool =
        this.Reference.StartsWith("./", StringComparison.Ordinal)

/// Extract the trailing `# ...` comment from a raw source line, honouring quotes.
let private extractInlineComment (line: string) : string =
    let mutable quote = '\000'
    let mutable commentAt = -1
    let mutable index = 0

    while commentAt < 0 && index < line.Length do
        let ch = line.[index]

        if quote <> '\000' then
            if ch = quote then
                quote <- '\000'
        elif ch = '\'' || ch = '"' then
            quote <- ch
        elif ch = '#' && (index = 0 || Char.IsWhiteSpace line.[index - 1]) then
            commentAt <- index

        index <- index + 1

    if commentAt >= 0 then line.Substring(commentAt).Trim() else ""

let private scalarValue (node: YamlNode) : string option =
    match node with
    | :? YamlScalarNode as scalar -> Some(Option.ofObj scalar.Value |> Option.defaultValue "")
    | _ -> None

let private tryMappingChild (keyName: string) (mapping: YamlMappingNode) : (YamlNode * YamlNode) option =
    mapping.Children
    |> Seq.tryPick (fun pair ->
        match pair.Key with
        | :? YamlScalarNode as key when key.Value = keyName -> Some(pair.Key, pair.Value)
        | _ -> None)

let private findVersionInputLine (step: YamlMappingNode) : int option =
    match tryMappingChild "with" step with
    | Some(_, (:? YamlMappingNode as withMap)) ->
        tryMappingChild "version" withMap
        |> Option.map (fun (keyNode, _) -> int keyNode.Start.Line)
    | _ -> None

let private parseYamlDocuments (text: string) : Result<YamlNode list, string> =
    try
        let stream = YamlStream()
        use reader = new StringReader(text)
        stream.Load reader
        Ok [ for doc in stream.Documents -> doc.RootNode ]
    with ex ->
        Error(sprintf "invalid YAML: %s" ex.Message)

let private lineComment (lines: string array) (lineNumber: int) : string =
    if lineNumber >= 1 && lineNumber <= lines.Length then
        extractInlineComment lines.[lineNumber - 1]
    else
        ""

/// Walk a parsed YAML tree and collect every `uses:` entry from mappings
/// (step blocks, reusable workflow calls, composite actions).
let private collectUsesReferences (lines: string array) (roots: YamlNode list) : UsesReference list =
    let references = ResizeArray<UsesReference>()

    let rec walk (node: YamlNode) =
        match node with
        | :? YamlMappingNode as mapping ->
            match tryMappingChild "uses" mapping with
            | Some(keyNode, valueNode) ->
                let keyLine = int keyNode.Start.Line
                let valueLine = int valueNode.Start.Line
                let rawValue = scalarValue valueNode |> Option.defaultValue ""
                // A continuation `uses:` value sits on a later line than the `uses:` key;
                // match the legacy contract that pins single-line `uses: owner/repo@sha # vX`.
                let effectiveValue, effectiveLine =
                    if valueLine > keyLine then "", keyLine
                    else rawValue.Trim(), keyLine

                references.Add
                    { Line = effectiveLine
                      Reference = effectiveValue
                      Comment = lineComment lines effectiveLine
                      VersionInputLine = findVersionInputLine mapping }
            | None -> ()

            for pair in mapping.Children do
                walk pair.Value
        | :? YamlSequenceNode as sequence ->
            for item in sequence.Children do
                walk item
        | _ -> ()

    for root in roots do
        walk root

    references
    |> Seq.sortBy (fun item -> item.Line)
    |> List.ofSeq

/// Every pinning finding for one workflow's parsed references.
let private checkWorkflowText
    (path: string)
    (references: UsesReference list)
    (ignoredOwners: Set<string>)
    : Finding list =
    [ for uses in references do
          if
              not uses.IsLocal
              && not (ignoredOwners.Contains(uses.Reference.Split([| '/' |], 2).[0]))
          then
              if not (pinnedReferencePattern.IsMatch uses.Reference) then
                  yield
                      { Path = path
                        Line = uses.Line
                        Message =
                          sprintf
                              "uses reference '%s' must be pinned as owner/repo@<40-hex-sha> with a '# <version>' comment"
                              uses.Reference }
              elif uses.Comment.TrimStart('#').Trim() = "" then
                  yield
                      { Path = path
                        Line = uses.Line
                        Message = sprintf "uses reference '%s' is missing the trailing '# <version>' comment" uses.Reference } ]

/// Assert tooling.yml takes the uv version from uv.toml, not a `version:` input.
let private checkToolingPins
    (path: string)
    (references: UsesReference list)
    (repositoryRoot: string)
    : Finding list =
    let findings = ResizeArray<Finding>()

    let setupUv =
        references
        |> List.filter (fun uses ->
            uses.Reference = uvSetupAction
            || uses.Reference.StartsWith(uvSetupAction + "@", StringComparison.Ordinal))

    for uses in setupUv do
        match uses.VersionInputLine with
        | Some lineNumber ->
            findings.Add
                { Path = path
                  Line = lineNumber
                  Message =
                    "the setup-uv step must not set 'version:'; the uv version comes from uv.toml's required-version" }
        | None -> ()

    if not setupUv.IsEmpty then
        let uvPinPath = Path.Combine(repositoryRoot, uvPinFileName)

        let declared =
            try
                if File.Exists uvPinPath then
                    uvRequiredVersionPattern.IsMatch(readTextReplacing uvPinPath)
                else
                    false
            with _ ->
                false

        if not declared then
            findings.Add
                { Path = path
                  Line = (List.head setupUv).Line
                  Message =
                    sprintf
                        "%s must take the uv version from '%s' required-version, but that pin is missing or is not an exact '==x.y.z' specification"
                        toolingWorkflowName
                        uvPinFileName }

    List.ofSeq findings

let private fileNameOf (path: string) : string = Path.GetFileName path

let private extensionOf (path: string) : string = Path.GetExtension path

/// The workflow files to scan, sorted by name.
let private workflowFiles (workflowsDirectory: string) : string list =
    if not (Directory.Exists workflowsDirectory) then
        []
    else
        Directory.GetFiles workflowsDirectory
        |> Array.filter (fun path -> List.contains (extensionOf path) workflowSuffixes)
        |> Array.sortBy fileNameOf
        |> List.ofArray

/// Check every workflow under `repositoryRoot`.
/// Returns the scanned files (in scope) and all findings.
let checkRepository (repositoryRoot: string) : string list * Finding list =
    let workflowsDirectory = Path.Combine(repositoryRoot, ".github", "workflows")
    let scanned = ResizeArray<string>()
    let findings = ResizeArray<Finding>()

    for path in workflowFiles workflowsDirectory do
        let text = readTextReplacing path
        let lines = splitLines text
        let name = fileNameOf path
        scanned.Add path

        match parseYamlDocuments text with
        | Error message ->
            findings.Add
                { Path = path
                  Line = 1
                  Message = message }
        | Ok roots ->
            let references = collectUsesReferences lines roots

            if releaseWorkflowNames.Contains name then
                findings.AddRange(checkWorkflowText path references (Set.singleton frozenActionOwner))
            else
                findings.AddRange(checkWorkflowText path references Set.empty)

                if name = toolingWorkflowName then
                    findings.AddRange(checkToolingPins path references repositoryRoot)

    List.ofSeq scanned, List.ofSeq findings

// ---- Command line ----

type private CliOptions =
    { Verbose: bool
      RepositoryRoot: string option
      Help: bool }

let private usageLine = "usage: check-action-pins [-h] [--verbose] [--repository-root PATH]"

let private helpText =
    String.concat
        "\n"
        [ usageLine
          ""
          "Check that remote workflow actions are pinned to full commit SHAs with version comments, and that tooling.yml reads the uv pin from uv.toml's required-version."
          ""
          "options:"
          "  -h, --help            show this help message and exit"
          "  --verbose             print every scanned workflow file, including files without findings."
          "  --repository-root PATH"
          "                        repository root (default: resolved from the harness location)." ]

let private parseArgs (argv: string list) : Result<CliOptions, string> =
    let rec loop (options: CliOptions) (remaining: string list) =
        match remaining with
        | [] -> Ok options
        | "-h" :: _ | "--help" :: _ -> Ok { options with Help = true }
        | "--verbose" :: rest -> loop { options with Verbose = true } rest
        | "--repository-root" :: value :: rest ->
            loop { options with RepositoryRoot = Some value } rest
        | [ "--repository-root" ] -> Error "argument --repository-root: expected one argument"
        | arg :: rest when arg.StartsWith("--repository-root=") ->
            loop { options with RepositoryRoot = Some(arg.Substring("--repository-root=".Length)) } rest
        | arg :: _ -> Error("unrecognized arguments: " + arg)

    loop { Verbose = false; RepositoryRoot = None; Help = false } argv

/// Run the check writing to the supplied writers. Returns:
/// 0 all checks pass, 1 findings, 2 environment or usage failure.
let mainWith (stdout: TextWriter) (stderr: TextWriter) (argv: string list) : int =
    match parseArgs argv with
    | Error message ->
        stderr.WriteLine usageLine
        stderr.WriteLine("check-action-pins: error: " + message)
        2
    | Ok options when options.Help ->
        stdout.WriteLine helpText
        0
    | Ok options ->
        let repositoryRoot =
            match options.RepositoryRoot with
            | Some root -> canonicalPath root
            | None ->
                match tryFindRootFromHarnessLocation () with
                | Some root -> root
                | None -> canonicalPath Environment.CurrentDirectory

        let workflowsDirectory = Path.Combine(repositoryRoot, ".github", "workflows")

        if not (Directory.Exists workflowsDirectory) then
            stderr.WriteLine(sprintf "ERROR: workflow directory '%s' was not found." workflowsDirectory)
            2
        else
            let scanned, findings = checkRepository repositoryRoot

            if options.Verbose then
                for path in scanned do
                    stdout.WriteLine(sprintf "checked %s" (relativePosix repositoryRoot path))

            if not findings.IsEmpty then
                for finding in findings do
                    stderr.WriteLine(finding.Format repositoryRoot)

                stderr.WriteLine(
                    sprintf "FAIL: %d pinning finding(s) in %d workflow file(s)." findings.Length scanned.Length
                )

                1
            else
                stdout.WriteLine(
                    sprintf
                        "OK: %d workflow file(s) checked; every remote action is pinned to a full commit SHA with a '# <version>' comment."
                        scanned.Length
                )

                0

/// Entry point.
let main (argv: string array) : int =
    mainWith Console.Out Console.Error (List.ofArray argv)
