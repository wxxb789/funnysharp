module FunnySharp.Harness.CompatibilitySpec

open System
open System.IO
open System.IO.Compression
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open FunnySharp.Harness.Output

/// One consumer scenario: the project to publish, the app assembly name, the target
/// framework lane, and the MSBuild properties that turn trimming / Native AOT on.
type ScenarioDefinition =
    { Name: string
      Project: string
      AssemblyName: string
      TargetFramework: string
      PublishProperties: string list }

/// The supported runtime lanes every compatibility run covers.
let targetFrameworks = [ "net10.0"; "net11.0" ]

/// The default scenario set: both package surfaces, trimming and Native AOT, in both lanes.
let defaultScenarios =
    [ "CoreTrimmed"; "CoreTrimmedNet11"
      "CoreNativeAot"; "CoreNativeAotNet11"
      "AspNetCoreTrimmed"; "AspNetCoreTrimmedNet11"
      "AspNetCoreNativeAot"; "AspNetCoreNativeAotNet11" ]

let private smokeScenarios =
    [ "CoreSmoke"; "CoreSmokeNet11"; "AspNetCoreSmoke"; "AspNetCoreSmokeNet11" ]

let internal knownScenarioNames = Set.ofList (defaultScenarios @ smokeScenarios)

/// Every accepted scenario name mapped to its consumer project under
/// <paramref name="repositoryRoot"/>.
let scenarioDefinitions (repositoryRoot: string) : Map<string, ScenarioDefinition> =
    let compatibilityRoot =
        Path.Combine(repositoryRoot, "tests", "FunnySharp.Compatibility")

    let coreProject =
        Path.Combine(compatibilityRoot, "FunnySharp.Compatibility.Core", "FunnySharp.Compatibility.Core.csproj")

    let aspNetCoreProject =
        Path.Combine(
            compatibilityRoot,
            "FunnySharp.Compatibility.AspNetCore",
            "FunnySharp.Compatibility.AspNetCore.csproj"
        )

    let trimmed =
        [ "-p:PublishTrimmed=true"; "-p:TrimMode=full"; "-p:RootShippingAssemblies=true" ]

    let nativeAot =
        [ "-p:PublishTrimmed=true"
          "-p:TrimMode=full"
          "-p:PublishAot=true"
          "-p:IsAotCompatible=true"
          "-p:RootShippingAssemblies=false" ]

    let definition name project assemblyName targetFramework props =
        { Name = name
          Project = project
          AssemblyName = assemblyName
          TargetFramework = targetFramework
          PublishProperties = props }

    let core name targetFramework props =
        definition name coreProject "FunnySharp.Compatibility.Core" targetFramework props

    let aspNetCore name targetFramework props =
        definition name aspNetCoreProject "FunnySharp.Compatibility.AspNetCore" targetFramework props

    [ "CoreSmoke", core "CoreSmoke" "net10.0" []
      "CoreSmokeNet11", core "CoreSmokeNet11" "net11.0" []
      "CoreTrimmed", core "CoreTrimmed" "net10.0" trimmed
      "CoreTrimmedNet11", core "CoreTrimmedNet11" "net11.0" trimmed
      "CoreNativeAot", core "CoreNativeAot" "net10.0" nativeAot
      "CoreNativeAotNet11", core "CoreNativeAotNet11" "net11.0" nativeAot
      "AspNetCoreSmoke", aspNetCore "AspNetCoreSmoke" "net10.0" []
      "AspNetCoreSmokeNet11", aspNetCore "AspNetCoreSmokeNet11" "net11.0" []
      "AspNetCoreTrimmed", aspNetCore "AspNetCoreTrimmed" "net10.0" trimmed
      "AspNetCoreTrimmedNet11", aspNetCore "AspNetCoreTrimmedNet11" "net11.0" trimmed
      "AspNetCoreNativeAot", aspNetCore "AspNetCoreNativeAot" "net10.0" nativeAot
      "AspNetCoreNativeAotNet11", aspNetCore "AspNetCoreNativeAotNet11" "net11.0" nativeAot ]
    |> Map.ofList

/// PowerShell's [System.Security.SecurityElement]::Escape.
/// The five XML text escapes, delegating to the same framework call the PowerShell original used
/// (SecurityElement.Escape escapes &, <, >, " and ' in one pass, so an already-escaped entity is
/// escaped again exactly as before).
let private escapeXml (value: string) : string = System.Security.SecurityElement.Escape value

/// The archived entries the package gate requires for one package, in lane order.
let private requiredPackageEntries (expectedId: string) : string list =
    let lanes =
        targetFrameworks
        |> List.collect (fun targetFramework ->
            [ sprintf "lib/%s/%s.dll" targetFramework expectedId
              sprintf "lib/%s/%s.xml" targetFramework expectedId ])

    if expectedId = "FunnySharp" then
        lanes
        @ [ "analyzers/dotnet/cs/FunnySharp.Analyzers.dll"
            "analyzers/dotnet/cs/FunnySharp.Analyzers.CodeFixes.dll" ]
    else
        lanes

/// Validate one packed package against the two-lane contract and return the verified
/// assembly/metadata entries. Rejects a package that drops either lane's DLL or metadata.
let harnessEntriesInPackage (path: string) : string list =
    use archive = ZipFile.OpenRead path

    archive.Entries
    |> Seq.map (fun entry -> entry.FullName.Replace('\\', '/'))
    |> Seq.filter (fun name ->
        name.StartsWith(".harness/", StringComparison.OrdinalIgnoreCase)
        || name.Contains("/.harness/", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("/.harness", StringComparison.OrdinalIgnoreCase)
        || name.Equals(".harness", StringComparison.OrdinalIgnoreCase)
        || name.Contains("FunnySharp.Harness", StringComparison.OrdinalIgnoreCase))
    |> Seq.sortWith (fun left right -> String.CompareOrdinal(left, right))
    |> Seq.toList

let validatePackage (path: string) (expectedId: string) (expectedVersion: string) (coreVersion: string) : string list =
    match harnessEntriesInPackage path with
    | [] -> ()
    | leaked ->
        invalidOp (sprintf "Package '%s' contains forbidden harness entries: %s" expectedId (String.concat ", " leaked))

    use archive = ZipFile.OpenRead path
    let requiredEntry name =
        match archive.GetEntry name with
        | null -> invalidOp (sprintf "Package '%s' is missing '%s'." expectedId name)
        | entry -> entry
    let nuspecs = archive.Entries |> Seq.filter (fun entry -> entry.FullName.EndsWith(".nuspec", StringComparison.Ordinal)) |> Seq.toList
    let nuspec =
        match nuspecs with
        | [ entry ] -> entry
        | _ -> invalidOp "Package must contain exactly one nuspec."
    use stream = nuspec.Open()
    let document = System.Xml.Linq.XDocument.Load stream
    let elements name = document.Descendants() |> Seq.filter (fun item -> item.Name.LocalName = name) |> Seq.toList
    let text name = elements name |> List.tryHead |> Option.map (fun item -> item.Value) |> Option.defaultValue ""
    let attribute name (item: System.Xml.Linq.XElement) =
        match item.Attribute(System.Xml.Linq.XName.Get name) with
        | null -> ""
        | value -> value.Value
    if text "id" <> expectedId || text "version" <> expectedVersion then invalidOp "Package nuspec identity does not match its filename."
    for entry in "README.md" :: requiredPackageEntries expectedId do
        requiredEntry entry |> ignore
    if text "readme" <> "README.md" || text "license" <> "MIT"
       || (elements "license" |> List.exists (fun item -> attribute "type" item <> "expression")) then
        invalidOp "Package must declare its README and MIT license."
    let dependencyGroups = elements "dependencies" |> List.collect (fun item -> item.Elements() |> Seq.toList)
    let dependencyFrameworks = dependencyGroups |> List.map (attribute "targetFramework") |> Set.ofList
    if dependencyGroups.Length <> targetFrameworks.Length
       || dependencyFrameworks <> Set.ofList targetFrameworks then
        invalidOp (
            sprintf "Package must have exactly the dependency groups for %s." (String.concat ", " targetFrameworks)
        )
    for group in dependencyGroups do
        let lane = attribute "targetFramework" group
        let dependencies = group.Elements() |> Seq.toList
        if expectedId = "FunnySharp" then
            if not dependencies.IsEmpty then
                invalidOp (sprintf "FunnySharp must have no runtime dependencies in its %s group." lane)
        else if dependencies.Length <> 1 || attribute "id" dependencies.[0] <> "FunnySharp"
                || attribute "version" dependencies.[0] <> coreVersion then
            invalidOp (
                sprintf
                    "FunnySharp.AspNetCore must depend only on the candidate FunnySharp version in its %s group."
                    lane
            )
    let frameworkGroups = elements "frameworkReferences" |> List.collect (fun item -> item.Elements() |> Seq.toList)
    if expectedId = "FunnySharp" then
        if not frameworkGroups.IsEmpty then invalidOp "FunnySharp must have no framework references."
    else
        let frameworkFrameworks = frameworkGroups |> List.map (attribute "targetFramework") |> Set.ofList
        if frameworkGroups.Length <> targetFrameworks.Length
           || frameworkFrameworks <> Set.ofList targetFrameworks then
            invalidOp (
                sprintf
                    "FunnySharp.AspNetCore must have one framework reference group per lane: %s."
                    (String.concat ", " targetFrameworks)
            )
        for group in frameworkGroups do
            let references = group.Elements() |> Seq.toList
            if references.Length <> 1 || attribute "name" references.[0] <> "Microsoft.AspNetCore.App" then
                invalidOp (
                    sprintf
                        "FunnySharp.AspNetCore must reference only Microsoft.AspNetCore.App in its %s group."
                        (attribute "targetFramework" group)
                )
    requiredPackageEntries expectedId

let internal packageVersion (packageDirectory: string) (packageId: string) : Result<string, HarnessError> =
    let pattern =
        Regex("^" + Regex.Escape packageId + @"\.(?<version>[0-9][0-9A-Za-z.+-]*)\.nupkg$", RegexOptions.IgnoreCase)

    let matching =
        Directory.GetFiles packageDirectory
        |> Array.map Path.GetFileName
        |> Array.filter (fun name -> pattern.IsMatch name)

    if matching.Length <> 1 then
        failErrorWith 2 (
            sprintf "Expected exactly one %s package in '%s', but found %d." packageId packageDirectory matching.Length
        )
    else
        Ok(pattern.Match(matching.[0]).Groups.["version"].Value)

let internal validatePackageInventory (packageDirectory: string) (version: string) : Result<unit, HarnessError> =
    let expected =
        [ for id in [ "FunnySharp"; "FunnySharp.AspNetCore" ] do
              for extension in [ ".nupkg"; ".snupkg" ] do
                  yield id + "." + version + extension ]
        |> Set.ofList
    let actual =
        Directory.GetFiles packageDirectory
        |> Array.filter (fun path ->
            let extension = Path.GetExtension path
            String.Equals(extension, ".nupkg", StringComparison.OrdinalIgnoreCase)
            || String.Equals(extension, ".snupkg", StringComparison.OrdinalIgnoreCase))
        |> Array.map Path.GetFileName
        |> Set.ofArray
    if actual <> expected then
        failErrorWith 2 (
            sprintf
                "Package inventory must contain exactly the two candidate nupkg files and their matching snupkg files. Missing: [%s]. Unexpected: [%s]."
                (String.concat ", " (Set.difference expected actual))
                (String.concat ", " (Set.difference actual expected))
        )
    else
        Ok()

/// The NuGet.Config the runner writes into the output directory. The local feed
/// comes first and package-source mapping keeps FunnySharp* resolving only there.
let nuGetConfigText (localSource: string) (upstreamSource: string) : string =
    String.concat
        "\n"
        [ "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
          "<configuration>"
          "  <packageSources>"
          "    <clear />"
          sprintf "    <add key=\"local-release-packages\" value=\"%s\" />" (escapeXml localSource)
          sprintf "    <add key=\"upstream\" value=\"%s\" />" (escapeXml upstreamSource)
          "  </packageSources>"
          "  <packageSourceMapping>"
          "    <packageSource key=\"local-release-packages\">"
          "      <package pattern=\"FunnySharp\" />"
          "      <package pattern=\"FunnySharp.AspNetCore\" />"
          "    </packageSource>"
          "    <packageSource key=\"upstream\">"
          "      <package pattern=\"Microsoft.*\" />"
          "      <package pattern=\"runtime.*\" />"
          "      <package pattern=\"System.*\" />"
          "      <package pattern=\"NETStandard.Library\" />"
          "      <package pattern=\"NuGet.*\" />"
          "    </packageSource>"
          "  </packageSourceMapping>"
          "</configuration>" ]
    + "\n"

/// The package assets one scenario selected: its own TargetFramework entries from every
/// package it consumes, plus the direct package's lane-independent analyzer assets. ASP.NET
/// Core consumers select the transitive core lane assets; the core analyzers are not part of
/// that transitive selection.
let internal selectedPackageAssets
    (definition: ScenarioDefinition)
    (corePackageAssets: string list)
    (aspNetCorePackageAssets: string list)
    : string list =
    let lane = sprintf "lib/%s/" definition.TargetFramework

    let laneAssets (assets: string list) =
        assets |> List.filter (fun entry -> entry.StartsWith(lane, StringComparison.Ordinal))

    if definition.AssemblyName = "FunnySharp.Compatibility.Core" then
        corePackageAssets
        |> List.filter (fun entry ->
            entry.StartsWith(lane, StringComparison.Ordinal)
            || entry.StartsWith("analyzers/", StringComparison.Ordinal))
    else
        laneAssets aspNetCorePackageAssets @ laneAssets corePackageAssets

type internal ScenarioResult =
    { Scenario: string
      Outcome: string
      StartedAtUtc: string
      FinishedAtUtc: string
      TargetFramework: string
      RuntimeIdentifier: string
      PackageFeed: string
      Project: string
      PublishProperties: string list
      CorePackageVersion: string
      AspNetCorePackageVersion: string
      SelectedPackageAssets: string list
      RuntimeFrameworks: (string * string) list
      Error: string option }

type internal Evidence =
    { SchemaVersion: int
      Succeeded: bool
      SdkVersion: string
      RuntimeIdentifier: string
      PackageFeed: string
      CorePackageVersion: string
      AspNetCorePackageVersion: string
      Scenarios: ScenarioResult list }

let internal jsonOptions = JsonSerializerOptions(WriteIndented = true)

let private jstr (value: string) : JsonValue = JsonValue.Create value
let private jint (value: int) : JsonValue = JsonValue.Create value
let private jbool (value: bool) : JsonValue = JsonValue.Create value

/// F# cannot pass a literal null to the JsonObject setter; an uninitialized node
/// serializes as JSON null.
let private jsonNull: JsonNode = Unchecked.defaultof<JsonNode>

let private stringArray (values: string list) : JsonArray =
    let array = JsonArray()

    for value in values do
        array.Add(jstr value)

    array

let private runtimeFrameworksArray (values: (string * string) list) : JsonArray =
    let array = JsonArray()

    for name, version in values do
        let item = JsonObject()
        item.["Name"] <- jstr name
        item.["Version"] <- jstr version
        array.Add(item)

    array

let private optionalString (value: string option) : JsonNode =
    match value with
    | Some text -> jstr text :> JsonNode
    | None -> jsonNull

let private scenarioJson (result: ScenarioResult) : JsonNode =
    let node = JsonObject()
    node.["Scenario"] <- jstr result.Scenario
    node.["Outcome"] <- jstr result.Outcome
    node.["StartedAtUtc"] <- jstr result.StartedAtUtc
    node.["FinishedAtUtc"] <- jstr result.FinishedAtUtc
    node.["TargetFramework"] <- jstr result.TargetFramework
    node.["RuntimeIdentifier"] <- jstr result.RuntimeIdentifier
    node.["PackageFeed"] <- jstr result.PackageFeed
    node.["Project"] <- jstr result.Project
    node.["PublishProperties"] <- stringArray result.PublishProperties
    node.["CorePackageVersion"] <- jstr result.CorePackageVersion
    node.["AspNetCorePackageVersion"] <- jstr result.AspNetCorePackageVersion
    node.["SelectedPackageAssets"] <- stringArray result.SelectedPackageAssets
    node.["RuntimeFrameworks"] <- runtimeFrameworksArray result.RuntimeFrameworks
    node.["Error"] <- optionalString result.Error
    node :> JsonNode

let internal evidenceJson (evidence: Evidence) : JsonObject =
    let node = JsonObject()
    node.["SchemaVersion"] <- jint evidence.SchemaVersion
    node.["Succeeded"] <- jbool evidence.Succeeded
    node.["SdkVersion"] <- jstr evidence.SdkVersion
    node.["RuntimeIdentifier"] <- jstr evidence.RuntimeIdentifier
    node.["PackageFeed"] <- jstr evidence.PackageFeed
    node.["CorePackageVersion"] <- jstr evidence.CorePackageVersion
    node.["AspNetCorePackageVersion"] <- jstr evidence.AspNetCorePackageVersion
    let scenarios = JsonArray()

    for result in evidence.Scenarios do
        scenarios.Add(scenarioJson result)

    node.["Scenarios"] <- scenarios
    node

/// Read an optional string property without treating a missing or non-string value as an error.
let private jsonStringOrEmpty (element: JsonElement) (name: string) : string =
    let mutable value = Unchecked.defaultof<JsonElement>

    if element.ValueKind = JsonValueKind.Object && element.TryGetProperty(name, &value)
       && value.ValueKind = JsonValueKind.String then
        match value.GetString() with
        | null -> ""
        | text -> text
    else
        ""

/// The SDK the repository pins in global.json, or the empty string when it is not declared.
let internal globalJsonSdkVersion (repositoryRoot: string) : string =
    let path = Path.Combine(repositoryRoot, "global.json")

    if not (File.Exists path) then
        ""
    else
        try
            use document = JsonDocument.Parse(File.ReadAllText path)
            let mutable sdk = Unchecked.defaultof<JsonElement>

            if document.RootElement.TryGetProperty("sdk", &sdk) then
                jsonStringOrEmpty sdk "version"
            else
                ""
        with _ ->
            ""

/// The version a restore graph resolved for a download dependency, e.g. "[10.0.15, 10.0.15]" to "10.0.15".
let private restoreGraphVersion (value: string) : string =
    value.Trim().TrimStart('[').TrimEnd(']').Split(',')
    |> Array.tryHead
    |> Option.map (fun part -> part.Trim())
    |> Option.defaultValue ""

/// The runtime packs a Native AOT publish resolved for its lane, in framework order. Native
/// AOT publishes carry no runtimeconfig.json, so the restore graph is their runtime evidence:
/// each framework reference resolves its AOT runtime pack where the SDK publishes one and its
/// regular runtime pack otherwise.
let private readRuntimePacks
    (assetsPath: string)
    (targetFramework: string)
    (runtimeIdentifier: string)
    : (string * string) list =
    if not (File.Exists assetsPath) then
        []
    else
        try
            use document = JsonDocument.Parse(File.ReadAllText assetsPath)
            let mutable project = Unchecked.defaultof<JsonElement>
            let mutable frameworks = Unchecked.defaultof<JsonElement>
            let mutable framework = Unchecked.defaultof<JsonElement>

            if not (
                document.RootElement.TryGetProperty("project", &project)
                && project.ValueKind = JsonValueKind.Object
                && project.TryGetProperty("frameworks", &frameworks)
                && frameworks.ValueKind = JsonValueKind.Object
                && frameworks.TryGetProperty(targetFramework, &framework)
                && framework.ValueKind = JsonValueKind.Object
            ) then
                []
            else
                let dependencies =
                    let mutable value = Unchecked.defaultof<JsonElement>

                    if framework.TryGetProperty("downloadDependencies", &value) && value.ValueKind = JsonValueKind.Array then
                        [ for item in value.EnumerateArray() -> jsonStringOrEmpty item "name", jsonStringOrEmpty item "version" ]
                    else
                        []

                let runtimePack (frameworkName: string) =
                    [ frameworkName + ".Runtime.NativeAOT." + runtimeIdentifier
                      frameworkName + ".Runtime." + runtimeIdentifier ]
                    |> List.tryPick (fun candidate ->
                        dependencies
                        |> List.tryFind (fun (name, _) -> name = candidate)
                        |> Option.map (fun (name, version) -> name, restoreGraphVersion version))

                let mutable references = Unchecked.defaultof<JsonElement>

                if not (
                    framework.TryGetProperty("frameworkReferences", &references)
                    && references.ValueKind = JsonValueKind.Object
                ) then
                    []
                else
                    [ for reference in references.EnumerateObject() -> runtimePack reference.Name ]
                    |> List.choose id
                    |> List.sortBy (fun (name, _) ->
                        if name.StartsWith("Microsoft.NETCore.App", StringComparison.Ordinal) then 0 else 1)
        with _ ->
            []

/// The runtime frameworks a publish ran on: its runtimeconfig.json, or, when a Native AOT
/// publish has none, the runtime packs its restore graph resolved for the lane.
let internal readRuntimeFrameworks
    (publishDirectory: string)
    (intermediateDirectory: string)
    (targetFramework: string)
    (runtimeIdentifier: string)
    (assemblyName: string)
    : (string * string) list =
    let path = Path.Combine(publishDirectory, assemblyName + ".runtimeconfig.json")

    if not (File.Exists path) then
        readRuntimePacks (Path.Combine(intermediateDirectory, "project.assets.json")) targetFramework runtimeIdentifier
    else
        try
            use document = JsonDocument.Parse(File.ReadAllText path)
            let options = document.RootElement.GetProperty("runtimeOptions")

            [ "frameworks"; "includedFrameworks" ]
            |> List.choose (fun name ->
                let mutable value = Unchecked.defaultof<JsonElement>

                if options.TryGetProperty(name, &value) && value.ValueKind = JsonValueKind.Array then
                    Some value
                else
                    None)
            |> List.collect (fun array ->
                [ for item in array.EnumerateArray() ->
                      jsonStringOrEmpty item "name", jsonStringOrEmpty item "version" ])
        with _ ->
            []
