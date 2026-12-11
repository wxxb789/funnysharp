module FunnySharp.Harness.EvaluationPrepFeed

// Evaluation feed preparation and study snapshot freezing (`prep-feed` subcommand).

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open FunnySharp.Harness.EvaluationCommon

let private nugetPackagesDir (repositoryRoot: string) : string =
    let value =
        childEnvironment repositoryRoot
        |> List.tryFind (fun (key, _) -> key = "NUGET_PACKAGES")

    match value with
    | Some(_, path) -> path
    | None -> Path.Combine(repositoryRoot, "artifacts", ".nuget-packages-dev")

let runPrepFeed
    (repositoryRoot: string)
    (stdout: TextWriter)
    (stderr: TextWriter)
    (feedOverride: string option)
    : int =
    let feedDir =
        feedOverride |> Option.defaultValue (Path.Combine(repositoryRoot, "artifacts", "evaluation", "feed"))

    Directory.CreateDirectory feedDir |> ignore
    let environment = childEnvironment repositoryRoot

    let projects =
        [ "src/FunnySharp/FunnySharp.csproj"
          "src/FunnySharp.AspNetCore/FunnySharp.AspNetCore.csproj" ]

    let mutable failed = false

    for project in projects do
        if not failed then
            let command =
                [ "dotnet"; "pack"; project; "--configuration"; "Release"; "--output"; feedDir ]

            let result = childRunner repositoryRoot environment command

            if result.ExitCode <> 0 then
                stdout.WriteLine(tailChars 4000 result.Stdout)
                stdout.WriteLine(tailChars 4000 result.Stderr)
                stderr.WriteLine(sprintf "prep-feed failed for %s" project)
                failed <- true

    if failed then
        1
    else
        let packages = sortedNupkgs feedDir
        let packagesCache = nugetPackagesDir repositoryRoot

        for package in packages do
            let matched = nupkgName.Match package

            if matched.Success then
                let cached =
                    Path.Combine(
                        packagesCache,
                        matched.Groups.["id"].Value.ToLowerInvariant(),
                        matched.Groups.["version"].Value.ToLowerInvariant()
                    )

                if Directory.Exists cached then
                    Directory.Delete(cached, true)

        stdout.WriteLine("Prepared evaluation feed:")

        for package in packages do
            stdout.WriteLine(sprintf "  %s" package)

        0

// Freeze is an explicit pre-generation action on the existing prep-feed route.
// Neither historical tasks nor their prompts/results are modified. Only a curated
// allowlist is copied; the producer is not given the repository or parent context.
let freezeStudy repositoryRoot study (feed: string) =
    let root = studyRoot repositoryRoot study
    let plan = readJson (Path.Combine(root, "plan.json"))
    let upstreamFeed = upstreamPackageFeed plan
    let snapshot = Path.Combine(root, "snapshot")
    if Directory.Exists snapshot then invalidArg "study" "snapshot already exists; retain it"
    Directory.CreateDirectory snapshot |> ignore
    writeNew (Path.Combine(snapshot, "freeze.started.json")) (plan.ToJsonString jsonOptions)

    let copy (source: string) (target: string) =
        Directory.CreateDirectory(parentDirectory target) |> ignore
        File.Copy(source, target, false)

    for guide in (field plan "guides").AsArray() do
        let relative = (requiredNode guide).GetValue<string>()
        copy (Path.Combine(repositoryRoot, relative)) (Path.Combine(snapshot, "guides", relative))

    for relative in studyEnvironmentPaths do
        copy (Path.Combine(repositoryRoot, relative)) (Path.Combine(snapshot, "environment", relative))

    let packages = sortedNupkgs feed
    if packages.Length <> 2 then invalidArg "feed" "freeze requires exactly the two candidate packages"

    let versions =
        packages
        |> List.map (fun name ->
            let m = nupkgName.Match name
            if not m.Success then invalidArg "feed" "invalid package name"
            m.Groups.["id"].Value, m.Groups.["version"].Value)
        |> Map.ofList

    if not (versions.ContainsKey "FunnySharp" && versions.ContainsKey "FunnySharp.AspNetCore") then
        invalidArg "feed" "wrong package identities"

    for package in packages do
        copy (Path.Combine(feed, package)) (Path.Combine(snapshot, "feed", package))

    for taskNode in (field plan "tasks").AsArray() do
        let task = (requiredNode taskNode).GetValue<string>()
        let historical = Path.Combine(repositoryRoot, "eng", "evaluation", "tasks", task)
        let destination = Path.Combine(snapshot, "tasks", task)
        let proposed = Path.Combine(root, "tasks", task)
        let proposedTests = Path.Combine(proposed, "tests")
        let trusted = Directory.GetFiles(Path.Combine(historical, "tests"), "*.cs")

        for file in trusted do
            let replacement = Path.Combine(proposedTests, pathName file)
            copy (if File.Exists replacement then replacement else file) (Path.Combine(destination, "tests", pathName file))

        if Directory.Exists proposedTests then
            for file in Directory.GetFiles(proposedTests, "*.cs") do
                let target = Path.Combine(destination, "tests", pathName file)
                if not (File.Exists target) then copy file target

        let brief =
            if File.Exists(Path.Combine(proposed, "brief.md")) then
                File.ReadAllText(Path.Combine(proposed, "brief.md"))
            else
                let prompt = File.ReadAllText(Path.Combine(historical, "prompt-idiomatic.md"))
                let index = prompt.IndexOf("## Style:", StringComparison.Ordinal)
                if index < 0 then invalidArg "prompt" "missing style boundary"
                prompt.Substring(0, index)

        for style in styles do
            let directive =
                if style = "idiomatic" then
                    "Use idiomatic C#, .NET 10 BCL only."
                else
                    "Use the supplied FunnySharp packages and public-guide snapshot. Ordinary C# remains available."

            writeNew
                (Path.Combine(destination, "prompt-" + style + ".md"))
                (brief
                 + "\n## Style\n\n"
                 + directive
                 + "\n\nDeliver C# files only in solution/. Do not read repository source, historical solutions, audits, plans or other sessions.\n")

            for file in Directory.GetFiles(Path.Combine(historical, "template-" + style)) do
                let target = Path.Combine(destination, "template-" + style, pathName file)
                Directory.CreateDirectory(parentDirectory target) |> ignore
                let mutable template = File.ReadAllText file

                for KeyValue(id, version) in versions do
                    template <-
                        template.Replace(
                            sprintf "Include=\"%s\" Version=\"0.1.0\"" id,
                            sprintf "Include=\"%s\" Version=\"%s\"" id version
                        )

                writeNew target template

    let cacheRoot = Path.Combine(repositoryRoot, "artifacts", "evaluation", "freeze-" + Guid.NewGuid().ToString("N"))

    let environment =
        childEnvironment repositoryRoot
        |> List.map (fun (key, value) ->
            if key = "NUGET_PACKAGES" || key = "NUGET_HTTP_CACHE_PATH" then
                key, Path.Combine(cacheRoot, key)
            else
                key, value)

    let preparation (directory: string) (name: string) command =
        let config = Path.Combine(directory, "NuGet.config")

        if File.Exists config then
            let xml = System.Xml.Linq.XDocument.Load config

            let add =
                xml.Descendants(System.Xml.Linq.XName.Get "add")
                |> Seq.find (fun node -> xmlAttribute node "key" = "evaluation-feed")

            add.SetAttributeValue(System.Xml.Linq.XName.Get "value", Path.Combine(snapshot, "feed"))
            xml.Save config

        let result = childRunner directory environment command
        writeNew (Path.Combine(directory, name + ".stdout.log")) result.Stdout
        writeNew (Path.Combine(directory, name + ".stderr.log")) result.Stderr
        let processReceipt = JsonObject()
        processReceipt.["command"] <- JsonSerializer.SerializeToNode(command)
        processReceipt.["environment"] <- JsonSerializer.SerializeToNode(environment)
        processReceipt.["workingDirectory"] <- jstr directory
        processReceipt.["exitCode"] <- jint result.ExitCode
        writeNew (Path.Combine(directory, name + ".process.json")) (processReceipt.ToJsonString jsonOptions + "\n")
        result

    let sdk = preparation snapshot "sdk" [ "dotnet"; "--info" ]
    if sdk.ExitCode <> 0 then invalidArg "SDK" "SDK environment capture failed"

    for taskNode in (field plan "tasks").AsArray() do
        for style in styles do
            let kit = Path.Combine(snapshot, "tasks", (requiredNode taskNode).GetValue<string>(), "template-" + style)
            writeNugetConfig repositoryRoot kit upstreamFeed
            copy (Path.Combine(repositoryRoot, "Directory.Build.props")) (Path.Combine(kit, "Directory.Build.props"))
            let result = preparation kit "restore" [ "dotnet"; "restore"; "--use-lock-file" ]
            if result.ExitCode <> 0 then invalidArg "freeze" "kit restore failed; retain interrupted snapshot"

    let control = Path.Combine(snapshot, "analyzer-control")
    Directory.CreateDirectory control |> ignore

    writeNew
        (Path.Combine(control, "Control.csproj"))
        ("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include=\"FunnySharp\" Version=\""
         + versions.["FunnySharp"]
         + "\" /></ItemGroup></Project>")

    writeNew
        (Path.Combine(control, "Control.cs"))
        "public static class Control { public static FunnySharp.Result<int,string> Invalid() => default(FunnySharp.Result<int,string>); }\n"

    writeNugetConfig repositoryRoot control upstreamFeed
    let result = preparation control "control" [ "dotnet"; "build"; "-p:ErrorLog=control.sarif"; "-bl:control.binlog" ]

    if not (Regex.IsMatch(result.Stdout + result.Stderr, @"\bFS1001\b")) then
        invalidArg "freeze" "same-package FS1001 control missing; retain failed snapshot"

    let manifest = JsonObject()
    manifest.["schema"] <- jstr "funnysharp-evaluation-study/v1"
    manifest.["study"] <- jstr study
    manifest.["condition"] <- jstr "unassisted-public-guides"
    manifest.["expectedTests"] <- (field plan "expectedTests").DeepClone()
    manifest.["cohort"] <- (field plan "cohort").DeepClone()
    writeNew (Path.Combine(root, "manifest.json")) (manifest.ToJsonString jsonOptions + "\n")
