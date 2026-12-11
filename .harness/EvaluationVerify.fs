module FunnySharp.Harness.EvaluationVerify

// Solution verification and round-recording (`verify` subcommand).

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open FunnySharp.Harness.EvaluationCommon

let private errorLine = Regex @": error [A-Z]+[0-9]+:"
let private fsDiagnostic = Regex @": (warning|error) (FS[0-9]{4})"
let private testSummary = Regex @"Test run summary: (Passed|Failed)!"

let private testCounts =
    Regex(
        @"total:\s*(\d+)\s+failed:\s*(\d+)\s+succeeded:\s*(\d+)\s+skipped:\s*(\d+)",
        RegexOptions.Singleline
    )

type private StudyBinding =
    { TaskRoot: string
      Snapshot: string
      ExpectedTests: int
      ProducerPath: string }

let private loadStudy repositoryRoot study =
    let root = studyRoot repositoryRoot study
    let manifest = readJson (Path.Combine(root, "manifest.json"))
    let snapshot = Path.Combine(root, "snapshot")
    if textField manifest "study" <> study then invalidArg "study" "wrong study"

    if not (File.Exists(Path.Combine(snapshot, "analyzer-control", "control.sarif"))) then
        invalidArg "analyzer" "study negative control is missing"

    root, manifest, snapshot

let private bindStudy repositoryRoot study task style runDir roundNumber previous =
    let _, manifest, snapshot = loadStudy repositoryRoot study
    let results = Path.Combine(repositoryRoot, "eng", "evaluation", "results", study)
    let expectedRun = Path.GetFullPath(Path.Combine(results, task, style, pathName runDir))

    if not (String.Equals(Path.GetFullPath runDir, expectedRun, StringComparison.OrdinalIgnoreCase)) then
        invalidArg "run-dir" "study runs must use their separate results subtree"

    if
        not (
            (field manifest "cohort").AsArray()
            |> Seq.exists (fun row -> (requiredNode row).GetValue<string>() = task + "/" + style + "/" + pathName runDir)
        )
    then
        invalidArg "run-dir" "run is not preregistered"

    let producerPath = Path.Combine(runDir, "producer", sprintf "%04d.json" roundNumber)
    let producer = readJson producerPath
    if textField producer "study" <> study then invalidArg "producer" "wrong study binding"

    if textField producer "task" <> task || textField producer "style" <> style then
        invalidArg "producer" "wrong task/style binding"

    for name in [ "sessionId"; "invocationId"; "route"; "producerKind"; "requestedModel"; "startedUtc"; "finishedUtc"; "status" ] do
        textField producer name |> ignore

    if textField producer "producerKind" <> "ai" then
        invalidArg "producer" "cohort requires actual AI producers"

    let provider = field producer "providerModel"

    if isNull provider.["value"] then
        textField provider "unknownReason" |> ignore
    else
        textField provider "value" |> ignore

    if previous <> "" then
        let prior = readJson (Path.Combine(previous, "producer-receipt.json"))
        if textField prior "study" <> study then invalidArg "study" "predecessor used a different study"

        if textField prior "sessionId" <> textField producer "sessionId" then
            invalidArg "producer" "correction changed session"

    if Directory.Exists results then
        for path in Directory.GetFiles(results, "producer-receipt.json", SearchOption.AllDirectories) do
            let prior = readJson path

            if textField prior "invocationId" = textField producer "invocationId" then
                invalidArg "producer" "duplicate invocation"

            if
                textField prior "sessionId" = textField producer "sessionId"
                && not (
                    path.StartsWith(
                        Path.GetFullPath(runDir) + string Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
            then
                invalidArg "producer" "initial session was reused by another run"

    { TaskRoot = Path.Combine(snapshot, "tasks")
      Snapshot = snapshot
      ExpectedTests = (field (field manifest "expectedTests") task).GetValue<int>()
      ProducerPath = producerPath }

let private bindReplay repositoryRoot study task runDir =
    let _, manifest, snapshot = loadStudy repositoryRoot study

    let results =
        Path.GetFullPath(Path.Combine(repositoryRoot, "eng", "evaluation", "results"))
        + string Path.DirectorySeparatorChar

    if (Path.GetFullPath runDir).StartsWith(results, StringComparison.OrdinalIgnoreCase) then
        invalidArg "replay" "replays must be outside the historical and cohort results subtrees"

    { TaskRoot = Path.Combine(snapshot, "tasks")
      Snapshot = snapshot
      ExpectedTests = (field (field manifest "expectedTests") task).GetValue<int>()
      ProducerPath = "" }

let runVerify
    (repositoryRoot: string)
    (stdout: TextWriter)
    (stderr: TextWriter)
    (task: string)
    (style: string)
    (runDir: string)
    (roundNumber: int)
    (study: string option)
    (replay: bool)
    : int =
    let evaluationRoot = Path.Combine(repositoryRoot, "eng", "evaluation")

    let historical =
        Path.GetFullPath(Path.Combine(evaluationRoot, "results")) + string Path.DirectorySeparatorChar

    let fullRun = Path.GetFullPath runDir

    if
        study.IsNone
        && (fullRun.StartsWith(historical, StringComparison.OrdinalIgnoreCase)
            || File.Exists(Path.Combine(runDir, "record.json")))
    then
        invalidArg "run-dir" "historical results are read-only; select a fresh study"

    if roundNumber < 1 || roundNumber > 3 then
        invalidArg "round" "round must be 1..3"

    let rounds = Path.Combine(runDir, "rounds")
    let existing = if Directory.Exists rounds then Directory.GetDirectories rounds |> Array.sort else [||]

    if roundNumber <> existing.Length + 1 then
        invalidArg "round" "duplicate or missing predecessor round"

    for index in 0 .. existing.Length - 1 do
        let directory = existing.[index]

        if pathName directory <> sprintf "%04d" (index + 1) then
            invalidArg "rounds" "non-contiguous history"

        for name in [ "record.json"; "feedback.json"; "build.stdout.log"; "build.stderr.log" ] do
            if not (File.Exists(Path.Combine(directory, name))) then
                invalidArg "history" ("incomplete round: " + name)

        if sortedCsFiles (Path.Combine(directory, "solution")) |> List.isEmpty then
            invalidArg "history" "previous solution is missing"

        let priorRecord = readJson (Path.Combine(directory, "record.json"))

        if textField priorRecord "task" <> task || textField priorRecord "style" <> style then
            invalidArg "history" "previous round used another task or style"

        if (field priorRecord "round").GetValue<int>() <> index + 1 then
            invalidArg "history" "previous round number differs"

        match textField priorRecord "verdict" with
        | "RED" -> ()
        | "GREEN" -> invalidArg "round" "completed run cannot be corrected"
        | _ -> invalidArg "history" "previous verdict is invalid"

    let previous = if existing.Length = 0 then "" else Array.last existing

    let binding =
        study
        |> Option.map (fun value ->
            if replay then
                bindReplay repositoryRoot value task runDir
            else
                bindStudy repositoryRoot value task style runDir roundNumber previous)

    let taskRoot =
        binding
        |> Option.map (fun value -> value.TaskRoot)
        |> Option.defaultValue (Path.Combine(evaluationRoot, "tasks"))

    let taskDir = Path.Combine(taskRoot, task)
    let solutionDir = Path.Combine(runDir, "solution")
    let templateDir = Path.Combine(taskDir, "template-" + style)

    if not (Directory.Exists taskDir) then
        stderr.WriteLine(sprintf "unknown task %s" task)
        2
    elif not (Directory.Exists solutionDir) || (Directory.GetFiles(solutionDir, "*.cs").Length = 0) then
        stderr.WriteLine(sprintf "%s contains no solution files" solutionDir)
        2
    else
        let oracleFiles = sortedCsFiles (Path.Combine(taskDir, "tests"))
        let solutionFiles = sortedCsFiles solutionDir
        let reserved = System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)

        for file in oracleFiles @ (Directory.GetFiles templateDir |> List.ofArray) do
            reserved.Add(pathName file) |> ignore

        for file in solutionFiles do
            if not (reserved.Add(pathName file)) then
                invalidArg "solution" "solution filename collides with trusted input"

        let roundDir = Path.Combine(rounds, sprintf "%04d" roundNumber)
        Directory.CreateDirectory roundDir |> ignore
        writeNew (Path.Combine(roundDir, "attempt.json")) (sprintf "{\"round\":%d}\n" roundNumber)
        let snapshotSolution = Path.Combine(roundDir, "solution")
        Directory.CreateDirectory snapshotSolution |> ignore

        for file in solutionFiles do
            File.Copy(file, Path.Combine(snapshotSolution, pathName file), false)

        match binding with
        | Some value when value.ProducerPath <> "" ->
            File.Copy(value.ProducerPath, Path.Combine(roundDir, "producer-receipt.json"), false)
        | _ -> ()

        let buildRoot = Path.Combine(repositoryRoot, "artifacts", "evaluation", "builds")

        let buildDir =
            Path.Combine(buildRoot, sprintf "%s-%s-%s-%s" task style (pathName runDir) (Guid.NewGuid().ToString("N")))

        if Directory.Exists buildDir then
            Directory.Delete(buildDir, true)

        Directory.CreateDirectory buildDir |> ignore

        for item in Directory.GetFiles templateDir do
            File.Copy(item, Path.Combine(buildDir, Path.GetFileName item), true)

        for testFile in sortedCsFiles (Path.Combine(taskDir, "tests")) do
            File.Copy(testFile, Path.Combine(buildDir, pathName testFile), true)

        for solutionFile in sortedCsFiles snapshotSolution do
            File.Copy(solutionFile, Path.Combine(buildDir, pathName solutionFile), false)

        let upstreamFeed =
            study
            |> Option.bind (fun name -> readJson (Path.Combine(studyRoot repositoryRoot name, "plan.json")) |> upstreamPackageFeed)

        writeNugetConfig repositoryRoot buildDir upstreamFeed

        let environment =
            match binding with
            | None -> childEnvironment repositoryRoot
            | Some value ->
                let config = Path.Combine(buildDir, "NuGet.config")
                let xml = System.Xml.Linq.XDocument.Load config

                let add =
                    xml.Descendants(System.Xml.Linq.XName.Get "add")
                    |> Seq.find (fun node -> xmlAttribute node "key" = "evaluation-feed")

                add.SetAttributeValue(System.Xml.Linq.XName.Get "value", Path.Combine(value.Snapshot, "feed"))
                xml.Save config

                childEnvironment repositoryRoot
                |> List.map (fun (key, path) ->
                    if key = "NUGET_PACKAGES" || key = "NUGET_HTTP_CACHE_PATH" then
                        key, Path.Combine(buildDir, key.ToLowerInvariant())
                    else
                        key, path)

        match binding with
        | Some value ->
            for relative in [ "global.json"; "Directory.Build.props" ] do
                File.Copy(Path.Combine(value.Snapshot, "environment", relative), Path.Combine(buildDir, relative), true)
        | None -> ()

        let trustedInputs = Path.Combine(roundDir, "trusted-inputs")
        Directory.CreateDirectory trustedInputs |> ignore

        for file in Directory.GetFiles buildDir do
            File.Copy(file, Path.Combine(trustedInputs, pathName file), false)

        let capture name command =
            let result = childRunner buildDir environment command
            writeNew (Path.Combine(roundDir, name + ".stdout.log")) result.Stdout
            writeNew (Path.Combine(roundDir, name + ".stderr.log")) result.Stderr
            let receipt = JsonObject()
            receipt.["command"] <- JsonSerializer.SerializeToNode(command)
            receipt.["workingDirectory"] <- jstr buildDir
            receipt.["environment"] <- JsonSerializer.SerializeToNode(environment)
            receipt.["exitCode"] <- jint result.ExitCode
            writeNew (Path.Combine(roundDir, name + ".process.json")) (receipt.ToJsonString jsonOptions + "\n")
            result

        let started = clock ()

        let buildCommand =
            [ "dotnet"
              "build"
              "--configuration"
              "Release"
              "-bl:build.binlog"
              "-p:ErrorLog=diagnostics.sarif"
              "-p:RestorePackagesWithLockFile=true" ]
            @ (if binding.IsSome then [ "-p:RestoreLockedMode=true" ] else [])

        let build = capture "build" buildCommand
        let buildSeconds = clock () - started
        let buildOutput = build.Stdout + build.Stderr
        let compileErrors = errorLine.Matches(buildOutput).Count

        let fsDiagnostics =
            fsDiagnostic.Matches(buildOutput)
            |> Seq.map (fun matched -> matched.Groups.[2].Value)
            |> Seq.distinct
            |> Seq.sortWith (fun left right -> String.CompareOrdinal(left, right))
            |> List.ofSeq

        let mutable testOk: bool option = None
        let mutable testTotal = 0
        let mutable testFailed = 0
        let mutable testOutput = ""
        let mutable testSucceeded = 0
        let mutable testSkipped = 0

        if build.ExitCode = 0 then
            let test =
                capture "test" [ "dotnet"; "test"; "--configuration"; "Release"; "--no-build" ]

            testOutput <- test.Stdout + test.Stderr
            let summary = testSummary.Match testOutput
            let counts = testCounts.Match testOutput

            if counts.Success then
                let parsed =
                    [ for index in 1..4 ->
                          match Int32.TryParse counts.Groups.[index].Value with
                          | true, value -> Some value
                          | false, _ -> None ]

                match parsed with
                | [ Some total; Some failed; Some succeeded; Some skipped ] ->
                    testTotal <- total
                    testFailed <- failed
                    testSucceeded <- succeeded
                    testSkipped <- skipped
                | _ -> ()

            testOk <-
                Some(
                    test.ExitCode = 0
                    && testSummary.Matches(testOutput).Count = 1
                    && summary.Groups.[1].Value = "Passed"
                    && testCounts.Matches(testOutput).Count = 1
                    && testTotal > 0
                    && testFailed = 0
                    && testSkipped = 0
                    && testSucceeded = testTotal
                    && (binding |> Option.forall (fun value -> value.ExpectedTests = testTotal))
                )

        let loc = sortedCsFiles snapshotSolution |> List.sumBy countLoc

        let compilation = JsonObject()
        compilation.["ok"] <- jbool (build.ExitCode = 0)
        compilation.["errors"] <- jint compileErrors
        compilation.["buildSeconds"] <- jfloat (Math.Round(buildSeconds, 1))

        let semantic = JsonObject()

        semantic.["ok"] <-
            (match testOk with
             | Some value -> jbool value :> JsonNode
             | None -> jsonNull)

        semantic.["total"] <- jint testTotal
        semantic.["failed"] <- jint testFailed
        semantic.["succeeded"] <- jint testSucceeded
        semantic.["skipped"] <- jint testSkipped

        let apiMisuse = JsonObject()
        let diagnostics = JsonArray()

        for diagnostic in fsDiagnostics do
            diagnostics.Add(jstr diagnostic)

        apiMisuse.["fsDiagnostics"] <- diagnostics

        let record = JsonObject()
        record.["task"] <- jstr task
        record.["style"] <- jstr style
        record.["run"] <- jstr (pathName runDir)
        record.["round"] <- jint roundNumber
        record.["compilation"] <- compilation
        record.["semanticCorrectness"] <- semantic
        record.["apiMisuse"] <- apiMisuse
        record.["consumerLoc"] <- jint loc

        let outputs = Path.Combine(roundDir, "verification-assets")
        Directory.CreateDirectory outputs |> ignore

        for file in Directory.GetFiles(buildDir, "*", SearchOption.AllDirectories) do
            let relative = Path.GetRelativePath(buildDir, file)

            if
                file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                || file.EndsWith(".sarif", StringComparison.OrdinalIgnoreCase)
                || file.EndsWith(".binlog", StringComparison.OrdinalIgnoreCase)
                || file.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)
                || file.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                || file.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase)
                || file.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase)
                || pathName file = "project.assets.json"
                || pathName file = "packages.lock.json"
            then
                let target = Path.Combine(outputs, relative)
                Directory.CreateDirectory(parentDirectory target) |> ignore
                File.Copy(file, target, false)

        let diagnosticReceipt = JsonObject()
        let occurrences = JsonArray()

        for matched in
            Regex.Matches(
                buildOutput,
                @"^(?<location>.*?): (?<severity>warning|error) (?<id>[A-Z]+[0-9]+): (?<message>.*)$",
                RegexOptions.Multiline
            ) do
            let occurrence = JsonObject()

            for fieldName in [ "location"; "severity"; "id"; "message" ] do
                occurrence.[fieldName] <- jstr matched.Groups.[fieldName].Value

            occurrences.Add occurrence

        diagnosticReceipt.["occurrences"] <- occurrences
        diagnosticReceipt.["fsDiagnosticIds"] <- diagnostics.DeepClone()
        diagnosticReceipt.["assets"] <- fileNames outputs
        writeNew (Path.Combine(roundDir, "diagnostics.json")) (diagnosticReceipt.ToJsonString jsonOptions + "\n")
        let green = build.ExitCode = 0 && testOk = Some true
        record.["verdict"] <- jstr (if green then "GREEN" else "RED")
        record.["evidenceKind"] <- jstr (if replay || study.IsNone then "replay" else "generation-verification")

        let serialized = record.ToJsonString jsonOptions
        let recordPath = Path.Combine(roundDir, "record.json")
        writeNew recordPath (serialized + "\n")
        let feedback = JsonObject()
        feedback.["record"] <- record.DeepClone()
        feedback.["buildStdout"] <- jstr build.Stdout
        feedback.["buildStderr"] <- jstr build.Stderr
        feedback.["testOutput"] <- jstr testOutput
        writeNew (Path.Combine(roundDir, "feedback.json")) (feedback.ToJsonString jsonOptions + "\n")
        stdout.WriteLine serialized

        if not green then
            stdout.WriteLine("--- build output (tail) ---")
            stdout.WriteLine(tailLines 40 buildOutput)

            if build.ExitCode = 0 then
                stdout.WriteLine("--- test output (tail) ---")
                stdout.WriteLine(tailLines 40 testOutput)

        stdout.WriteLine("VERDICT: " + (if green then "GREEN" else "RED"))
        if green then 0 else 1
