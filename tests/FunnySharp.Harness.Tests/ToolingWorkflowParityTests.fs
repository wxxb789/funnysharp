module FunnySharp.Harness.Tests.ToolingWorkflowParityTests

// CI-parity proof: the tooling workflow calls the harness pipelines and never
// restates the individual checks those pipelines own.

open System
open System.IO
open System.Text.RegularExpressions
open Xunit
open YamlDotNet.RepresentationModel
open FunnySharp.Harness.Tests.Support

let private parseDocument (text: string) : YamlNode =
    let stream = YamlStream()
    use reader = new StringReader(text)
    stream.Load reader

    if stream.Documents.Count <> 1 then
        failwithf "expected exactly one YAML document, found %d" stream.Documents.Count

    stream.Documents.[0].RootNode

let private workflowFile (name: string) : YamlNode =
    parseDocument (File.ReadAllText(Path.Combine(repositoryRoot (), ".github", "workflows", name)))

let private workflow () : YamlNode = workflowFile "tooling.yml"
let private releaseWorkflow () : YamlNode = workflowFile "release.yml"

let private mapping (node: YamlNode) : YamlMappingNode =
    match node with
    | :? YamlMappingNode as map -> map
    | _ -> failwithf "expected a YAML mapping, found %s" (node.GetType().Name)

let private sequenceOf (node: YamlNode) : YamlNode list =
    match node with
    | :? YamlSequenceNode as sequence -> List.ofSeq sequence.Children
    | _ -> failwithf "expected a YAML sequence, found %s" (node.GetType().Name)

let private scalar (node: YamlNode) : string =
    match node with
    | :? YamlScalarNode as value ->
        match value.Value with
        | null -> ""
        | text -> text
    | _ -> failwithf "expected a YAML scalar, found %s" (node.GetType().Name)

let private child (key: string) (map: YamlMappingNode) : YamlNode option =
    map.Children
    |> Seq.tryPick (fun pair ->
        match pair.Key with
        | :? YamlScalarNode as name when name.Value = key -> Some pair.Value
        | _ -> None)

let private requiredChild (key: string) (map: YamlMappingNode) : YamlNode =
    match child key map with
    | Some node -> node
    | None -> failwithf "tooling.yml is missing the YAML key '%s'" key

let private pinnedShaPattern = Regex(@"^[^/@\s]+/[^/@\s]+@[0-9a-f]{40}$")

let private unpinnedUsesIn (workflowName: string) (root: YamlNode) : string list =
    let violations = ResizeArray<string>()

    let rec walk (node: YamlNode) =
        match node with
        | :? YamlMappingNode as map ->
            match child "uses" map |> Option.map scalar with
            | Some uses when not (uses.StartsWith("./", StringComparison.Ordinal)) ->
                if not (pinnedShaPattern.IsMatch(uses.Trim())) then
                    violations.Add(sprintf "%s: unpinned uses '%s'" workflowName uses)
            | _ -> ()

            for pair in map.Children do
                walk pair.Value
        | :? YamlSequenceNode as sequence ->
            for item in sequence.Children do
                walk item
        | _ -> ()

    walk root
    List.ofSeq violations

let private jobsOf (root: YamlNode) : YamlMappingNode =
    mapping root |> requiredChild "jobs" |> mapping

let private missingJobTimeouts (root: YamlNode) : string list =
    let jobs = jobsOf root

    [ for pair in jobs.Children do
          let name = scalar pair.Key
          let job = mapping pair.Value

          match child "timeout-minutes" job |> Option.map scalar with
          | Some value when fst (Int32.TryParse value) -> ()
          | _ -> yield name ]

let private topLevelContentsPermission (root: YamlNode) : string option =
    match child "permissions" (mapping root) with
    | Some permissions -> child "contents" (mapping permissions) |> Option.map scalar
    | None -> None

let private concurrencySetting (root: YamlNode) (key: string) : string option =
    match child "concurrency" (mapping root) with
    | Some concurrency -> child key (mapping concurrency) |> Option.map scalar
    | None -> None

let private jobNamed (name: string) : YamlMappingNode =
    workflow () |> mapping |> requiredChild "jobs" |> mapping |> requiredChild name |> mapping

let private runTexts (job: YamlMappingNode) : string list =
    job
    |> requiredChild "steps"
    |> sequenceOf
    |> List.choose (fun step -> child "run" (mapping step) |> Option.map scalar)

let private harnessCalls (job: YamlMappingNode) : string list =
    runTexts job |> List.filter (fun text -> text.Contains("dotnet fsi build.fsx", StringComparison.Ordinal))

let private normalizedValue (value: string) : string =
    value.Trim().Trim([| '"'; '\'' |]).Replace(" ", "").Replace("\t", "").ToLowerInvariant()

let private disablesJob (value: string) : bool =
    match normalizedValue value with
    | "false"
    | "${{false}}" -> true
    | _ -> false

let private enablesContinueOnError (value: string) : bool =
    match normalizedValue value with
    | "true"
    | "${{true}}" -> true
    | _ -> false

let private stepProblems (jobName: string) (step: YamlNode) : string list =
    let problems = ResizeArray<string>()
    let stepMap = mapping step

    let label =
        child "name" stepMap
        |> Option.map scalar
        |> Option.defaultValue "<unnamed step>"

    match child "if" stepMap with
    | Some node when disablesJob (scalar node) ->
        problems.Add(sprintf "job '%s' step '%s' is disabled by if: %s" jobName label (scalar node))
    | _ -> ()

    match child "continue-on-error" stepMap with
    | Some node when enablesContinueOnError (scalar node) ->
        problems.Add(sprintf "job '%s' step '%s' enables continue-on-error" jobName label)
    | _ -> ()

    List.ofSeq problems

let private jobProblems (name: string) (job: YamlMappingNode) : string list =
    let problems = ResizeArray<string>()

    match child "if" job with
    | Some node when disablesJob (scalar node) ->
        problems.Add(sprintf "job '%s' is disabled by if: %s" name (scalar node))
    | _ -> ()

    match child "continue-on-error" job with
    | Some node when enablesContinueOnError (scalar node) ->
        problems.Add(sprintf "job '%s' enables continue-on-error" name)
    | _ -> ()

    for step in sequenceOf (requiredChild "steps" job) do
        problems.AddRange(stepProblems name step)

    List.ofSeq problems

/// Disabled jobs/steps and continue-on-error entries would let a workflow report
/// green without running its checks.
let private workflowViolations (jobNames: string list) (root: YamlNode) : string list =
    let jobs = mapping root |> requiredChild "jobs" |> mapping

    jobNames
    |> List.collect (fun name -> jobProblems name (mapping (requiredChild name jobs)))

let private gateViolations (root: YamlNode) : string list =
    workflowViolations [ "tooling"; "product"; "tooling-gate" ] root

let private mutationWorkflow (jobExtra: string) (stepExtra: string) : string =
    String.concat
        "\n"
        [ "name: mutation"
          "on:"
          "  pull_request:"
          "jobs:"
          "  tooling:"
          "    runs-on: ubuntu-latest"
          jobExtra
          "    steps:"
          "      - run: dotnet fsi build.fsx -- -p check-tooling"
          stepExtra
          "  tooling-gate:"
          "    runs-on: ubuntu-latest"
          "    steps:"
          "      - run: dotnet fsi build.fsx -- -p check-ci-results"
          "  product:"
          "    runs-on: ubuntu-latest"
          "    steps:"
          "      - run: dotnet fsi build.fsx -- -p product" ]

type ToolingWorkflowParityTests() =
    [<Fact>]
    member _.ToolingJobCallsTheCheckToolingPipeline() =
        let calls = harnessCalls (jobNamed "tooling")
        Assert.Equal(1, List.length calls)
        Assert.Contains("-p check-tooling", List.head calls)

    [<Fact>]
    member _.ToolingJobDoesNotRestateIndividualChecks() =
        let texts = runTexts (jobNamed "tooling")

        for text in texts do
            Assert.DoesNotContain("-p verify-docs-snippets", text)
            Assert.DoesNotContain("-p check-action-pins", text)
            Assert.DoesNotContain("-p check-file-sizes", text)
            Assert.DoesNotContain("dotnet build .harness/FunnySharp.Harness.fsproj", text)

    [<Fact>]
    member _.GateCallsTheCiResultsPipeline() =
        let calls = harnessCalls (jobNamed "tooling-gate")
        Assert.Equal(1, List.length calls)
        let call = List.head calls
        Assert.Contains("-p check-ci-results", call)
        Assert.Contains("-ProductResult '${{ needs.product.result }}'", call)
        Assert.Contains("-ToolingResult '${{ needs.tooling.result }}'", call)
        Assert.Contains("-Repository \"$GITHUB_REPOSITORY\"", call)
        Assert.Contains("-RunId \"$GITHUB_RUN_ID\"", call)

    [<Fact>]
    member _.GateNoLongerInlinesTheClassifier() =
        let texts = runTexts (jobNamed "tooling-gate")
        Assert.Equal(1, List.length texts)

        for text in texts do
            Assert.DoesNotContain("gh api", text)
            Assert.DoesNotContain("while IFS=", text)
            Assert.DoesNotContain("required_leg", text)

    [<Fact>]
    member _.GateStillDependsOnToolingAndProduct() =
        let gate = jobNamed "tooling-gate"
        let needs = requiredChild "needs" gate |> sequenceOf |> List.map scalar
        Assert.Equal<string list>([ "tooling"; "product" ], needs)
        Assert.Equal("always()", requiredChild "if" gate |> scalar)

    [<Fact>]
    member _.GateKeepsActionsReadPermission() =
        let gate = jobNamed "tooling-gate"
        let permissions = requiredChild "permissions" gate |> mapping
        Assert.Equal("read", requiredChild "actions" permissions |> scalar)
        Assert.Equal("read", requiredChild "contents" permissions |> scalar)

    [<Fact>]
    member _.GateJobsAndStepsAreEnabled() =
        Assert.Equal<string list>([], gateViolations (workflow ()))

    [<Fact>]
    member _.ToolingWorkflowPinsEveryRemoteActionToAFullSha() =
        Assert.Equal<string list>([], unpinnedUsesIn "tooling.yml" (workflow ()))

    [<Fact>]
    member _.EveryJobDeclaresANumericTimeout() =
        Assert.Equal<string list>([], missingJobTimeouts (workflow ()))

    [<Fact>]
    member _.WorkflowDeclaresReadOnlyContentsPermission() =
        Assert.Equal(Some "read", topLevelContentsPermission (workflow ()))

    [<Fact>]
    member _.WorkflowCancelsOnlyPullRequestRuns() =
        Assert.Equal(Some "tooling-${{ github.event.pull_request.number || github.ref }}", concurrencySetting (workflow ()) "group")

        Assert.Equal(
            Some "${{ github.event_name == 'pull_request' }}",
            concurrencySetting (workflow ()) "cancel-in-progress"
        )

    [<Fact>]
    member _.ProductJobCallsTheProductPipeline() =
        let calls = harnessCalls (jobNamed "product")
        Assert.Equal(1, List.length calls)
        Assert.Contains("-p product", List.head calls)

    [<Fact>]
    member _.ProductJobDoesNotRestateTheBuildOrTestSteps() =
        for text in runTexts (jobNamed "product") do
            Assert.DoesNotContain("dotnet build", text)
            Assert.DoesNotContain("dotnet test", text)
            Assert.DoesNotContain("awk", text)

type ReleaseWorkflowParityTests() =
    let releaseJobNamed (name: string) : YamlMappingNode =
        releaseWorkflow () |> mapping |> requiredChild "jobs" |> mapping |> requiredChild name |> mapping

    [<Fact>]
    member _.ReleaseWorkflowRunsThroughHarnessPipelines() =
        for name in [ "win-x64"; "linux-x64"; "osx-arm64" ] do
            let calls = harnessCalls (releaseJobNamed name)
            Assert.True(calls |> List.exists (fun call -> call.Contains("-p release")), sprintf "job '%s' must call -p release" name)

        for name in [ "linux-x64"; "osx-arm64" ] do
            let calls = harnessCalls (releaseJobNamed name)
            Assert.True(calls |> List.exists (fun call -> call.Contains("-p compatibility")), sprintf "job '%s' must call -p compatibility" name)

    [<Fact>]
    member _.ReleaseWorkflowIsManualDispatchOnlyWithoutPrivilegedTriggers() =
        let triggers = releaseWorkflow () |> mapping |> requiredChild "on" |> mapping
        let names = triggers.Children |> Seq.map (fun pair -> scalar pair.Key) |> List.ofSeq
        Assert.Equal<string list>([ "workflow_dispatch" ], names)

    [<Fact>]
    member _.ReleaseWorkflowJobsAndStepsAreEnabled() =
        Assert.Equal<string list>(
            [],
            workflowViolations [ "win-x64"; "linux-x64"; "osx-arm64"; "publish-nuget" ] (releaseWorkflow ())
        )

    [<Fact>]
    member _.ReleaseWorkflowPinsEveryRemoteActionToAFullSha() =
        Assert.Equal<string list>([], unpinnedUsesIn "release.yml" (releaseWorkflow ()))

    [<Fact>]
    member _.EveryJobDeclaresANumericTimeout() =
        Assert.Equal<string list>([], missingJobTimeouts (releaseWorkflow ()))

    [<Fact>]
    member _.WorkflowDeclaresReadOnlyContentsPermission() =
        Assert.Equal(Some "read", topLevelContentsPermission (releaseWorkflow ()))

    [<Fact>]
    member _.WorkflowNeverCancelsInProgressRuns() =
        Assert.Equal(Some "false", concurrencySetting (releaseWorkflow ()) "cancel-in-progress")

    [<Fact>]
    member _.UnpinnedActionInAnyWorkflowIsRejected() =
        let bad =
            parseDocument
                "name: bad\non:\n  workflow_dispatch:\njobs:\n  build:\n    runs-on: ubuntu-latest\n    steps:\n      - uses: actions/checkout@v4\n"

        let violations = unpinnedUsesIn "bad.yml" bad
        Assert.Single(violations) |> ignore
        Assert.Contains("actions/checkout@v4", violations.Head)

type GateMutationTests() =
    [<Theory>]
    [<InlineData("    if: false")>]
    [<InlineData("    if: ${{ false }}")>]
    [<InlineData("    if: '${{ false }}'")>]
    member _.DisabledJobIsRejected(extra: string) =
        let violations = gateViolations (parseDocument (mutationWorkflow extra ""))
        Assert.True(violations |> List.exists (fun violation -> violation.Contains "job 'tooling' is disabled"))

    [<Theory>]
    [<InlineData("        if: false")>]
    [<InlineData("        if: ${{ false }}")>]
    member _.DisabledStepIsRejected(extra: string) =
        let violations = gateViolations (parseDocument (mutationWorkflow "" extra))
        Assert.True(violations |> List.exists (fun violation -> violation.Contains "step '<unnamed step>' is disabled"))

    [<Theory>]
    [<InlineData("    continue-on-error: true")>]
    [<InlineData("    continue-on-error: 'true'")>]
    [<InlineData("    continue-on-error: ${{ true }}")>]
    member _.ContinueOnErrorJobIsRejected(extra: string) =
        let violations = gateViolations (parseDocument (mutationWorkflow extra ""))
        Assert.True(violations |> List.exists (fun violation -> violation.Contains "job 'tooling' enables continue-on-error"))

    [<Theory>]
    [<InlineData("        continue-on-error: true")>]
    [<InlineData("        continue-on-error: 'true'")>]
    [<InlineData("        continue-on-error: ${{ true }}")>]
    member _.ContinueOnErrorStepIsRejected(extra: string) =
        let violations = gateViolations (parseDocument (mutationWorkflow "" extra))
        Assert.True(violations |> List.exists (fun violation -> violation.Contains "step '<unnamed step>' enables continue-on-error"))
