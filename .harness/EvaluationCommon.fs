module FunnySharp.Harness.EvaluationCommon

// Shared helpers, JSON builders, process runner, and study binding used by
// EvaluationPrepFeed, EvaluationVerify, and EvaluationAggregate.

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open FunnySharp.Harness.Output
open FunnySharp.Harness.Proc

let styles = [ "idiomatic"; "funnysharp" ]

let studyEnvironmentPaths = [ "global.json"; "Directory.Build.props" ]

let jsonOptions = JsonSerializerOptions(WriteIndented = true)

let nupkgName =
    Regex(@"^(?<id>.+)\.(?<version>\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)*)\.nupkg$")

/// The last `length` characters of a string (Python s[-n:]).
let tailChars (length: int) (text: string) : string =
    if text.Length <= length then text else text.Substring(text.Length - length)

/// Python's "\n".join(text.strip().splitlines()[-n:]).
let tailLines (count: int) (text: string) : string =
    let lines = splitLines (text.Trim())

    let last =
        if lines.Length <= count then lines
        else lines.[lines.Length - count ..]

    String.Join("\n", last)

/// Python's Path(x).name, tolerant of a trailing separator.
let pathName (path: string) : string =
    path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
    |> Path.GetFileName

/// Count non-blank, non-comment lines of a C# file.
let countLoc (path: string) : int = Loc.countLoc path

let private runProcessWithEnv
    (workingDirectory: string)
    (environment: (string * string) list)
    (command: string list)
    : ProcessResult =
    match command with
    | [] -> invalidArg "command" "the command list must not be empty"
    | exe :: args ->
        let overrides = environment |> List.map (fun (key, value) -> key, Some value)
        runCaptureBounded (Some workingDirectory) (InheritWith overrides) (TimeSpan.FromSeconds 1800.0) exe args

/// The process runner. Tests replace this to inject canned dotnet output.
let mutable childRunner : string -> (string * string) list -> string list -> ProcessResult =
    fun workingDirectory environment command -> runProcessWithEnv workingDirectory environment command

/// Monotonic clock in seconds. Tests replace this to make buildSeconds deterministic.
let mutable clock : unit -> float =
    fun () -> float (Stopwatch.GetTimestamp()) / float Stopwatch.Frequency

/// The environment every dotnet child sees, mirroring runner.DOTNET_ENV.
let childEnvironment (repositoryRoot: string) : (string * string) list =
    let home = Environment.GetFolderPath Environment.SpecialFolder.UserProfile
    let path = Environment.GetEnvironmentVariable "PATH"

    let extendedPath =
        match path with
        | null -> Path.Combine(home, ".dotnet")
        | value -> value + string Path.PathSeparator + Path.Combine(home, ".dotnet")

    [ "DOTNET_CLI_TELEMETRY_OPTOUT", "1"
      "DOTNET_NOLOGO", "1"
      "DOTNET_CLI_UI_LANGUAGE", "en"
      "NUGET_PACKAGES", Path.Combine(repositoryRoot, "artifacts", ".nuget-packages-dev")
      "NUGET_HTTP_CACHE_PATH", Path.Combine(repositoryRoot, "artifacts", ".nuget-http-dev")
      "PATH", extendedPath ]

let sortedNupkgs (feedDir: string) : string list =
    Directory.GetFiles(feedDir, "*.nupkg")
    |> Array.map Path.GetFileName
    |> Array.sortWith (fun left right -> String.CompareOrdinal(left, right))
    |> List.ofArray

let sortedCsFiles (directory: string) : string list =
    Directory.GetFiles(directory, "*.cs")
    |> Array.sortWith (fun left right -> String.CompareOrdinal(left, right))
    |> List.ofArray

let jstr (value: string) : JsonValue = JsonValue.Create value
let jint (value: int) : JsonValue = JsonValue.Create value
let jbool (value: bool) : JsonValue = JsonValue.Create value

/// Python json.dumps(round(x, 1)): a float always keeps a decimal point ("7.0").
let jfloat (value: float) : JsonNode =
    let text = value.ToString("0.0", Globalization.CultureInfo.InvariantCulture)

    match Option.ofObj (JsonNode.Parse text) with
    | Some node -> node
    | None -> failwith "JsonNode.Parse returned null for a float"

let jsonNull : JsonNode = Unchecked.defaultof<JsonNode>

/// CreateNew reserves attempts so interrupted rounds are retained, never reused.
let writeNew (path: string) (text: string) =
    use stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)
    use writer = new StreamWriter(stream, UTF8Encoding(false))
    writer.Write text

let requiredNode (value: JsonNode | null) : JsonNode =
    match value with
    | null -> invalidArg "JSON" "required JSON node is missing"
    | value -> value

let field (node: JsonNode) (name: string) =
    match node.[name] with
    | null -> invalidArg name (name + " is required")
    | value -> value

let parentDirectory (path: string) =
    match Path.GetDirectoryName path with
    | null -> invalidArg "path" "path has no parent directory"
    | directory -> directory

let xmlAttribute (element: System.Xml.Linq.XElement) (name: string) =
    match element.Attribute(System.Xml.Linq.XName.Get name) with
    | null -> invalidArg name (name + " attribute is missing")
    | attribute -> attribute.Value

let readJson (path: string) =
    (JsonNode.Parse(File.ReadAllText path) |> requiredNode).AsObject()

let textField (node: JsonNode | null) (name: string) =
    let value = (field (requiredNode node) name).GetValue<string>()
    if String.IsNullOrWhiteSpace value then invalidArg name (name + " is required")
    value

let fileNames (directory: string) =
    Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
    |> Array.sort
    |> Array.map (fun path -> Path.GetRelativePath(directory, path).Replace('\\', '/'))
    |> JsonSerializer.SerializeToNode

let studyRoot repositoryRoot study =
    if
        study <> "audit-resolution-v1"
        && study <> "audit-resolution-v2"
        && study <> "audit-resolution-v3"
        && study <> "audit-resolution-v4"
        && study <> "audit-resolution-v5"
        && study <> "audit-resolution-v6"
    then
        invalidArg "study" "unknown study"

    Path.Combine(repositoryRoot, "eng", "evaluation", "studies", study)

let upstreamPackageFeed (plan: JsonObject) =
    match plan.["upstreamPackageFeed"] with
    | null -> None
    | value -> Some(value.GetValue<string>())

let writeNugetConfig (repositoryRoot: string) (buildDir: string) (upstreamFeed: string option) : unit =
    let feedDir = Path.Combine(repositoryRoot, "artifacts", "evaluation", "feed")
    let relativeFeed = Path.GetRelativePath(buildDir, feedDir).Replace('\\', '/')

    let upstreamAttribute =
        System.Xml.Linq.XAttribute(
            System.Xml.Linq.XName.Get "value",
            upstreamFeed |> Option.defaultValue "https://api.nuget.org/v3/index.json"
        )
            .ToString()

    let selectedSources =
        match upstreamFeed with
        | None -> ""
        | Some _ ->
            "  <disabledPackageSources>\n"
            + "    <clear />\n"
            + "  </disabledPackageSources>\n"

    let content =
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n"
        + "<configuration>\n"
        + "  <packageSources>\n"
        + "    <clear />\n"
        + sprintf "    <add key=\"evaluation-feed\" value=\"%s\" />\n" relativeFeed
        + "    <add key=\"nuget.org\" " + upstreamAttribute + " />\n"
        + "  </packageSources>\n"
        + selectedSources
        + "</configuration>\n"

    File.WriteAllText(Path.Combine(buildDir, "NuGet.config"), content, UTF8Encoding(false))
