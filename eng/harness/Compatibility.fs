module FunnySharp.Harness.Compatibility

// Restores, publishes and runs package consumers using an isolated cache.
// The package archive contract is checked directly, without evidence replay.

open System
open System.Globalization
open System.IO
open System.Runtime.InteropServices
open System.Text
open FunnySharp.Harness.Output
open FunnySharp.Harness.CompatibilitySpec

[<Literal>]
let private defaultPackageFeed = "https://api.nuget.org/v3/index.json"

/// The host RID used for the default -RuntimeIdentifier and the equality check.
/// Tests override this to exercise the mismatch path deterministically.
let mutable hostRuntimeIdentifier = RuntimeInformation.RuntimeIdentifier

/// Whether the current host is a platform the runner supports. Tests override.
let mutable hostOsSupported =
    OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()

type ScenarioDefinition = CompatibilitySpec.ScenarioDefinition

let targetFrameworks = CompatibilitySpec.targetFrameworks
let defaultScenarios = CompatibilitySpec.defaultScenarios

let scenarioDefinitions (repositoryRoot: string) : Map<string, ScenarioDefinition> =
    CompatibilitySpec.scenarioDefinitions repositoryRoot

let validatePackage
    (path: string)
    (expectedId: string)
    (expectedVersion: string)
    (coreVersion: string)
    : string list =
    CompatibilitySpec.validatePackage path expectedId expectedVersion coreVersion

let nuGetConfigText (localSource: string) (upstreamSource: string) : string =
    CompatibilitySpec.nuGetConfigText localSource upstreamSource

// ---- process runner (injectable so tests never touch the SDK) ----

/// Runs one child process with inherited stdio and the supplied environment
/// overrides, returning its exit code. The default starts the process directly
/// (never a shell); tests replace it with a fake.
let mutable processRunner : string -> (string * string) list -> string list -> int =
    fun workingDirectory environment command ->
        match command with
        | [] -> invalidArg "command" "the command list must not be empty"
        | exe :: args ->
            use proc = new Diagnostics.Process()
            let info = Diagnostics.ProcessStartInfo exe
            info.UseShellExecute <- false
            info.WorkingDirectory <- workingDirectory

            for arg in args do
                info.ArgumentList.Add arg

            for key, value in environment do
                info.Environment.[key] <- value

            proc.StartInfo <- info

            if not (proc.Start()) then
                failwithf "failed to start process '%s'" exe

            proc.WaitForExit()
            proc.ExitCode

// ---- small helpers ----

type private RailBuilder() =
    member _.Bind(value: Result<'T, HarnessError>, f: 'T -> Result<'U, HarnessError>) : Result<'U, HarnessError> =
        Result.bind f value

    member _.Return(value: 'T) : Result<'T, HarnessError> = Ok value
    member _.ReturnFrom(value: Result<'T, HarnessError>) : Result<'T, HarnessError> = value
    member _.Zero() : Result<unit, HarnessError> = Ok()
    member _.Delay(f: unit -> Result<'T, HarnessError>) : unit -> Result<'T, HarnessError> = f
    member _.Run(f: unit -> Result<'T, HarnessError>) : Result<'T, HarnessError> = f ()

let private rail = RailBuilder()

let private usageError (message: string) : Result<'T, HarnessError> =
    failErrorWith 2 message

let private usageFail (message: string) : Result<unit, HarnessError> =
    failErrorWith 2 message

/// Resolve a directory path to its canonical, symlink-free form, mirroring
/// PowerShell's Resolve-Path for the artifacts directory.
let private resolveDirectoryPath (path: string) : string =
    try
        match Directory.ResolveLinkTarget(path, true) with
        | null -> Path.GetFullPath path
        | target -> target.FullName
    with _ ->
        Path.GetFullPath path

let private pathComparison () : StringComparison =
    if OperatingSystem.IsWindows() then StringComparison.OrdinalIgnoreCase else StringComparison.Ordinal

let private pathAtOrWithin (childPath: string) (parentPath: string) : bool =
    let comparison = pathComparison ()
    let prefix = parentPath.TrimEnd('\\', '/') + string Path.DirectorySeparatorChar
    childPath.Equals(parentPath, comparison) || childPath.StartsWith(prefix, comparison)

/// The security boundary: <paramref name="path"/> must be a proper, non-reparse
/// subdirectory of the artifacts directory. Fails closed otherwise.
let private assertSafeArtifactsSubdirectory (artifactsDirectory: string) (path: string) : Result<unit, HarnessError> =
    let fullPath = Path.GetFullPath path

    if fullPath.Equals(artifactsDirectory, pathComparison ()) || not (pathAtOrWithin fullPath artifactsDirectory) then
        usageFail (sprintf "Path must be a proper subdirectory of '%s': '%s'." artifactsDirectory fullPath)
    else
        let relative = Path.GetRelativePath(artifactsDirectory, fullPath)

        let segments =
            relative.Split(
                [| Path.DirectorySeparatorChar; Path.AltDirectorySeparatorChar |],
                StringSplitOptions.RemoveEmptyEntries
            )

        let mutable current = artifactsDirectory
        let mutable failure: HarnessError option = None

        for segment in segments do
            if failure.IsNone then
                current <- Path.Combine(current, segment)

                if Directory.Exists current || File.Exists current then
                    let attributes = File.GetAttributes current

                    if attributes.HasFlag FileAttributes.ReparsePoint then
                        failure <-
                            Some(
                                Errors.withExitCode
                                    2
                                    (sprintf "Path cannot contain a reparse point: '%s'." current)
                            )
                    else
                        let resolved = Path.GetFullPath current

                        if not (pathAtOrWithin resolved artifactsDirectory) then
                            failure <-
                                Some(
                                    Errors.withExitCode
                                        2
                                        (sprintf "Resolved path escapes '%s': '%s'." artifactsDirectory resolved)
                                )
                        else
                            current <- resolved

        match failure with
        | Some err -> Error err
        | None -> Ok()

let private resetDirectory (artifactsDirectory: string) (path: string) : unit =
    if Directory.Exists path then
        match assertSafeArtifactsSubdirectory artifactsDirectory path with
        | Error err -> failwith err.Message
        | Ok() -> Directory.Delete(path, true)
    elif File.Exists path then
        match assertSafeArtifactsSubdirectory artifactsDirectory path with
        | Error err -> failwith err.Message
        | Ok() -> File.Delete path

    Directory.CreateDirectory path |> ignore

let isolatedNuGetPackagesDirectory (artifactsDirectory: string) (_outputDirectory: string) : string =
    // Native AOT package assets exceed Windows path limits under nested attempt directories.
    Path.Combine(artifactsDirectory, "nuget", Guid.NewGuid().ToString("N"))

// ---- scenario execution ----

type private Context =
    { RepositoryRoot: string
      ArtifactsDirectory: string
      OutputRoot: string
      NuGetConfigPath: string
      RuntimeIdentifier: string
      PackageFeed: string
      SdkVersion: string
      CoreVersion: string
      AspNetCoreVersion: string
      CorePackageAssets: string list
      AspNetCorePackageAssets: string list
      Definitions: Map<string, ScenarioDefinition>
      Environment: (string * string) list }

let private invokeDotNet (context: Context) (stdout: TextWriter) (arguments: string list) : unit =
    stdout.WriteLine("+ dotnet " + String.concat " " arguments)
    let exitCode = processRunner context.RepositoryRoot context.Environment ("dotnet" :: arguments)

    if exitCode <> 0 then
        failwithf "dotnet exited with code %d." exitCode

let private invokePublishedApplication
    (context: Context)
    (stdout: TextWriter)
    (publishDirectory: string)
    (assemblyName: string)
    : unit =
    let suffix = if OperatingSystem.IsWindows() then ".exe" else ""
    let application = Path.Combine(publishDirectory, assemblyName + suffix)

    if not (File.Exists application) then
        failwithf "Published application was not found: %s" application

    stdout.WriteLine("+ " + application)
    let exitCode = processRunner context.RepositoryRoot context.Environment [ application ]

    if exitCode <> 0 then
        failwithf "Published application exited with code %d." exitCode

let private runScenario
    (context: Context)
    (stdout: TextWriter)
    (stderr: TextWriter)
    (name: string)
    : ScenarioResult =
    let definition = context.Definitions.[name]
    let scenarioRoot = Path.Combine(context.OutputRoot, name)
    let publishDirectory = Path.Combine(scenarioRoot, "publish")
    let intermediateDirectory = Path.Combine(scenarioRoot, "obj")
    let binaryDirectory = Path.Combine(scenarioRoot, "bin")
    let startedAt = DateTimeOffset.UtcNow
    let mutable runtimeFrameworks : (string * string) list = []

    let build (outcome: string) (error: string option) =
        { Scenario = name
          Outcome = outcome
          StartedAtUtc = startedAt.ToString("O", CultureInfo.InvariantCulture)
          FinishedAtUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)
          TargetFramework = definition.TargetFramework
          RuntimeIdentifier = context.RuntimeIdentifier
          PackageFeed = context.PackageFeed
          Project = definition.Project
          PublishProperties = definition.PublishProperties
          CorePackageVersion = context.CoreVersion
          AspNetCorePackageVersion = context.AspNetCoreVersion
          SelectedPackageAssets = selectedPackageAssets definition context.CorePackageAssets context.AspNetCorePackageAssets
          RuntimeFrameworks = runtimeFrameworks
          Error = error }

    try
        resetDirectory context.ArtifactsDirectory scenarioRoot
        let separator = string Path.DirectorySeparatorChar

        let commonProperties =
            [ sprintf "-p:TargetFramework=%s" definition.TargetFramework
              sprintf "-p:FunnySharpPackageVersion=%s" context.CoreVersion
              sprintf "-p:FunnySharpAspNetCorePackageVersion=%s" context.AspNetCoreVersion
              "-p:SelfContained=true"
              sprintf "-p:BaseIntermediateOutputPath=%s%s" intermediateDirectory separator
              sprintf "-p:BaseOutputPath=%s%s" binaryDirectory separator ]

        invokeDotNet
            context
            stdout
            ([ "restore"
               definition.Project
               "--configfile"
               context.NuGetConfigPath
               "--no-cache"
               "--runtime"
               context.RuntimeIdentifier ]
             @ commonProperties
             @ definition.PublishProperties)

        invokeDotNet
            context
            stdout
            ([ "publish"
               definition.Project
               "--configuration"
               "Release"
               "--runtime"
               context.RuntimeIdentifier
               "--self-contained"
               "true"
               "--no-restore"
               "--output"
               publishDirectory ]
             @ commonProperties
             @ definition.PublishProperties)

        invokePublishedApplication context stdout publishDirectory definition.AssemblyName

        runtimeFrameworks <-
            readRuntimeFrameworks
                publishDirectory
                intermediateDirectory
                definition.TargetFramework
                context.RuntimeIdentifier
                definition.AssemblyName

        build "Passed" None
    with ex ->
        stderr.WriteLine(sprintf "%s failed: %s" name ex.Message)
        build "Failed" (Some ex.Message)

// ---- command line ----

type private CliOptions =
    { RepositoryRoot: string option
      PackageDirectory: string option
      OutputDirectory: string option
      RuntimeIdentifier: string option
      PackageFeed: string option
      Scenario: string list
      Help: bool }

let private usageLine =
    "usage: Run-Compatibility.ps1 -PackageDirectory <dir> -OutputDirectory <dir> [-RepositoryRoot <dir>] [-RuntimeIdentifier <rid>] [-PackageFeed <feed>] [-Scenario <list>]"

let private helpText =
    String.concat
        "\n"
        [ usageLine
          ""
          "Restore, publish and run the compatibility consumers against the packed FunnySharp packages."
          ""
          "options:"
          "  -h, -Help                      show this help message and exit"
          "  -RepositoryRoot <dir>          repository root (default: resolved from the current directory)."
          "  -PackageDirectory <dir>        directory holding the packed FunnySharp*.nupkg files (required)."
          "  -OutputDirectory <dir>         proper subdirectory of <RepositoryRoot>/artifacts (required)."
          sprintf "  -RuntimeIdentifier <rid>       runnable host RID (default: %s)." hostRuntimeIdentifier
          sprintf "  -PackageFeed <feed>            upstream NuGet feed (default: %s)." defaultPackageFeed
          "  -Scenario <list>               comma-separated scenario names (default: the four trim/AOT scenarios)." ]

let private knownFlags =
    [ "repositoryroot"; "packagedirectory"; "outputdirectory"; "runtimeidentifier"; "packagefeed"; "scenario" ]

let private setFlag (options: CliOptions) (key: string) (value: string) : CliOptions =
    match key with
    | "repositoryroot" -> { options with RepositoryRoot = Some value }
    | "packagedirectory" -> { options with PackageDirectory = Some value }
    | "outputdirectory" -> { options with OutputDirectory = Some value }
    | "runtimeidentifier" -> { options with RuntimeIdentifier = Some value }
    | "packagefeed" -> { options with PackageFeed = Some value }
    | "scenario" -> { options with Scenario = options.Scenario @ [ value ] }
    | _ -> options

let private parseArgs (argv: string list) : Result<CliOptions, string> =
    let empty =
        { RepositoryRoot = None
          PackageDirectory = None
          OutputDirectory = None
          RuntimeIdentifier = None
          PackageFeed = None
          Scenario = []
          Help = false }

    let rec loop (options: CliOptions) (remaining: string list) =
        match remaining with
        | [] -> Ok options
        | argument :: rest ->
            let separator =
                let equals = argument.IndexOf '='
                let colon = argument.IndexOf ':'
                if equals > 0 then equals elif colon > 0 then colon else -1

            let name, inlineValue =
                if separator > 0 then
                    argument.Substring(0, separator), Some(argument.Substring(separator + 1))
                else
                    argument, None

            let key = name.TrimStart('-').ToLowerInvariant()

            if key = "h" || key = "help" then
                Ok { options with Help = true }
            elif List.contains key knownFlags then
                match inlineValue with
                | Some value -> loop (setFlag options key value) rest
                | None ->
                    match rest with
                    | value :: tail -> loop (setFlag options key value) tail
                    | [] -> Error(sprintf "argument %s: expected one argument" name)
            else
                Error("unrecognized arguments: " + argument)

    loop empty argv

let private splitScenarioArguments (values: string list) : string list =
    values
    |> List.collect (fun value -> value.Split(',') |> List.ofArray)
    |> List.filter (fun name -> not (String.IsNullOrWhiteSpace name))

let private validateScenarios (names: string list) : Result<string list, HarnessError> =
    match names |> List.tryFind (fun name -> not (knownScenarioNames.Contains name)) with
    | Some unknown -> usageError (sprintf "Unknown compatibility scenario '%s'." unknown)
    | None -> Ok names

let private resolveRepositoryRoot
    (startDirectory: string)
    (configured: string option)
    : Result<string, HarnessError> =
    match configured with
    | Some root ->
        let full = Path.GetFullPath root

        if Directory.Exists full then
            Ok(resolveDirectoryPath full)
        else
            usageError (sprintf "Repository root was not found: '%s'." full)
    | None ->
        match Repo.tryFindRootFrom startDirectory with
        | Some root -> Ok root
        | None ->
            match Repo.tryFindRootFrom AppContext.BaseDirectory with
            | Some root -> Ok root
            | None -> usageError (sprintf "could not locate '%s' above '%s'" Repo.SolutionFileName startDirectory)

let private prepare
    (startDirectory: string)
    (repositoryRootOption: string option)
    (packageDirectoryRaw: string)
    (outputDirectoryRaw: string)
    (runtimeIdentifier: string)
    (packageFeed: string)
    : Result<Context, HarnessError> =
    rail {
        let! repositoryRoot = resolveRepositoryRoot startDirectory repositoryRootOption
        let artifactsDirectory = Path.GetFullPath(Path.Combine(repositoryRoot, "artifacts"))
        Directory.CreateDirectory artifactsDirectory |> ignore
        let artifactsDirectory = resolveDirectoryPath artifactsDirectory
        let outputFull = Path.GetFullPath outputDirectoryRaw
        do! assertSafeArtifactsSubdirectory artifactsDirectory outputFull
        let packageDirectory = Path.GetFullPath packageDirectoryRaw

        do!
            (if Directory.Exists packageDirectory then
                 Ok()
             else
                 usageFail (sprintf "Package directory does not exist: %s" packageDirectory))

        do!
            (if hostOsSupported then
                 Ok()
             else
                 usageFail "Unsupported host operating system.")

        do!
            (if String.Equals(runtimeIdentifier, hostRuntimeIdentifier, StringComparison.OrdinalIgnoreCase) then
                 Ok()
             else
                 usageFail (
                     sprintf
                         "RuntimeIdentifier '%s' must match the runnable host RID '%s'."
                         runtimeIdentifier
                         hostRuntimeIdentifier
                 ))

        let! coreVersion = packageVersion packageDirectory "FunnySharp"
        let! aspNetCoreVersion = packageVersion packageDirectory "FunnySharp.AspNetCore"
        do!
            if coreVersion <> aspNetCoreVersion then
                usageFail "Package versions must match."
            else
                validatePackageInventory packageDirectory coreVersion

        let corePackagePath = Path.Combine(packageDirectory, sprintf "FunnySharp.%s.nupkg" coreVersion)

        let aspNetCorePackagePath =
            Path.Combine(packageDirectory, sprintf "FunnySharp.AspNetCore.%s.nupkg" aspNetCoreVersion)


        let! coreAssets =
            try
                Ok(validatePackage corePackagePath "FunnySharp" coreVersion coreVersion)
            with ex ->
                usageError ex.Message

        let! aspNetCoreAssets =
            try
                Ok(validatePackage aspNetCorePackagePath "FunnySharp.AspNetCore" aspNetCoreVersion coreVersion)
            with ex ->
                usageError ex.Message

        Directory.CreateDirectory outputFull |> ignore
        let outputRoot = resolveDirectoryPath outputFull
        let nugetConfigPath = Path.Combine(outputRoot, "NuGet.Config")
        File.WriteAllText(nugetConfigPath, nuGetConfigText packageDirectory packageFeed, UTF8Encoding(false))
        let nugetPackagesDirectory = isolatedNuGetPackagesDirectory artifactsDirectory outputRoot
        resetDirectory artifactsDirectory nugetPackagesDirectory

        return
            { RepositoryRoot = repositoryRoot
              ArtifactsDirectory = artifactsDirectory
              OutputRoot = outputRoot
              NuGetConfigPath = nugetConfigPath
              RuntimeIdentifier = runtimeIdentifier
              PackageFeed = packageFeed
              SdkVersion = globalJsonSdkVersion repositoryRoot
              CoreVersion = coreVersion
              AspNetCoreVersion = aspNetCoreVersion
              CorePackageAssets = coreAssets
              AspNetCorePackageAssets = aspNetCoreAssets
              Definitions = scenarioDefinitions repositoryRoot
              Environment = [ ("NUGET_PACKAGES", nugetPackagesDirectory) ] }
    }

let private execute (context: Context) (stdout: TextWriter) (stderr: TextWriter) (names: string list) : int =
    let results =
        names |> List.map (fun name -> runScenario context stdout stderr name)

    let succeeded = not (results |> List.exists (fun result -> result.Outcome = "Failed"))

    let evidence =
        { SchemaVersion = 1
          Succeeded = succeeded
          SdkVersion = context.SdkVersion
          RuntimeIdentifier = context.RuntimeIdentifier
          PackageFeed = context.PackageFeed
          CorePackageVersion = context.CoreVersion
          AspNetCorePackageVersion = context.AspNetCoreVersion
          Scenarios = results }

    let resultsPath = Path.Combine(context.OutputRoot, "compatibility-results.json")

    File.WriteAllText(resultsPath, (evidenceJson evidence).ToJsonString(jsonOptions) + "\n", UTF8Encoding(false))
    stdout.WriteLine("results: " + resultsPath)

    for result in results do
        match result.Outcome with
        | "Passed" -> stdout.WriteLine(sprintf "PASS %s" result.Scenario)
        | _ -> stdout.WriteLine(sprintf "FAIL %s: %s" result.Scenario (defaultArg result.Error ""))

    let passed = results |> List.filter (fun result -> result.Outcome = "Passed") |> List.length

    stdout.WriteLine(
        sprintf
            "compatibility: %s (%d/%d scenarios passed)"
            (if succeeded then "PASS" else "FAIL")
            passed
            results.Length
    )

    if succeeded then 0 else 1

let private report (stderr: TextWriter) (err: HarnessError) : int =
    stderr.WriteLine("error: " + err.Message)
    err.ExitCode

/// Run the compatibility suite writing to the supplied writers. `startDirectory`
/// seeds the default repository-root lookup so tests can inject a fixture root.
/// Returns 0 pass, 1 a scenario verification failure, 2 usage/environment failure.
let mainWith (stdout: TextWriter) (stderr: TextWriter) (startDirectory: string) (argv: string list) : int =
    match parseArgs argv with
    | Error message ->
        stderr.WriteLine usageLine
        stderr.WriteLine("Run-Compatibility.ps1: error: " + message)
        2
    | Ok options when options.Help ->
        stdout.WriteLine helpText
        0
    | Ok options ->
        match options.PackageDirectory, options.OutputDirectory with
        | Some packageDirectory, Some outputDirectory when
            not (String.IsNullOrWhiteSpace packageDirectory)
            && not (String.IsNullOrWhiteSpace outputDirectory)
            ->
            let scenarioNames =
                match splitScenarioArguments options.Scenario with
                | [] -> defaultScenarios
                | names -> names

            match validateScenarios scenarioNames with
            | Error err -> report stderr err
            | Ok scenarioNames ->
                let runtimeIdentifier = Option.defaultValue hostRuntimeIdentifier options.RuntimeIdentifier
                let packageFeed = Option.defaultValue defaultPackageFeed options.PackageFeed

                match
                    prepare
                        startDirectory
                        options.RepositoryRoot
                        packageDirectory
                        outputDirectory
                        runtimeIdentifier
                        packageFeed
                with
                | Error err -> report stderr err
                | Ok context -> execute context stdout stderr scenarioNames
        | _ ->
            stderr.WriteLine usageLine

            stderr.WriteLine
                "Run-Compatibility.ps1: error: the -PackageDirectory and -OutputDirectory parameters are required."

            2

/// Entry point mirroring Run-Compatibility.ps1.
let main (argv: string array) : int =
    mainWith Console.Out Console.Error Environment.CurrentDirectory (List.ofArray argv)
