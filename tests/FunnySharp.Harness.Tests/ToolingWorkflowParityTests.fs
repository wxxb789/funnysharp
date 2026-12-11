module FunnySharp.Harness.Tests.ToolingWorkflowParityTests

// CI-parity proof: the tooling workflow calls the harness pipelines and never
// restates the individual checks those pipelines own.

open System
open System.IO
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

let private workflow () : YamlNode =
    parseDocument (File.ReadAllText(Path.Combine(repositoryRoot (), ".github", "workflows", "tooling.yml")))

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

/// Disabled jobs/steps and continue-on-error entries would let the gate report
/// green without running the checks.
let private gateViolations (root: YamlNode) : string list =
    let jobs = mapping root |> requiredChild "jobs" |> mapping

    [ "tooling"; "tooling-gate" ]
    |> List.collect (fun name -> jobProblems name (mapping (requiredChild name jobs)))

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
          "      - run: dotnet fsi build.fsx -- -p check-ci-results" ]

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
            Assert.DoesNotContain("dotnet build eng/harness/FunnySharp.Harness.fsproj", text)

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
