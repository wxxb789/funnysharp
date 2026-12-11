module FunnySharp.Harness.InventorySpec

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json

[<Literal>]
let TYPE_LIST_NAME = "types-languageext-4.4.9"

let private rootBaseline = "baseline"
let private rootRef = "ref"
let private rootFunnySharpBin = "funny_sharp_bin"
let private rootFunnySharpAspnetBin = "funny_sharp_aspnet_bin"
let private rootAspnetFramework = "aspnet_framework"
let private rootRoslyn = "roslyn"

let private remediation =
    "Remediation: acquire and extract the pinned inputs described in "
    + "docs/next-stage/baselines.md; nothing is downloaded automatically."

let private fsharpInclude =
    @"^Microsoft\.FSharp\.(Core\.(FSharpOption|FSharpValueOption|FSharpResult|FSharpChoice|FSharpFunc|FSharpType|FSharpValue|Unit|OptionModule|ValueOptionModule|ResultModule|Choice|Nullable|LanguagePrimitives|Operators|ExtraTopLevelOperators|FuncConvert|OptimizedClosures|Lazy|MatchFailureException|Printf)|Collections\.(SeqModule|ListModule|ArrayModule|SetModule|MapModule|FSharpList|FSharpSet|FSharpMap|ResizeArray|Seq)|Control\.(FSharpAsync|FSharpMailboxProcessor|TaskBuilder|EventModule|FSharpEvent|IEvent|LazyExtensions))"

let private languageExtInclude = @"^LanguageExt\.[A-Za-z]+$"

let private bclSequencesLinqIncludes =
    [ @"^System\.Linq\.(Enumerable|AsyncEnumerable|Lookup|IGrouping|IOrderedEnumerable|OrderedEnumerable)"
      @"^System\.Collections\.Generic\.(IEnumerable|IAsyncEnumerable|IReadOnlyList|IReadOnlyCollection|IReadOnlyDictionary|IList|IDictionary|List|Dictionary|HashSet|SortedSet|SortedDictionary|KeyValuePair|IEqualityComparer|IEnumerator|IAsyncEnumerator)"
      @"^System\.Span|^System\.ReadOnlySpan|^System\.Memory$|^System\.ReadOnlyMemory|^System\.MemoryExtensions|^System\.Array$|^System\.ArraySegment|^System\.Buffers\." ]

let private bclCollectionsImmutableIncludes =
    [ @"^System\.Collections\.Immutable\.|^System\.Collections\.Frozen\.|^System\.Collections\.Concurrent\.|^System\.Collections\.ObjectModel\." ]

let private bclAsyncConcurrencyIncludes =
    [ @"^System\.Threading\.Tasks\.(Task|ValueTask|TaskCompletionSource|TaskFactory|TaskScheduler|Parallel|ParallelOptions|TaskCreationOptions|TaskContinuationOptions|TaskStatus|TaskCanceledException|ValueTaskSourceStatus|IValueTaskSource|TaskExtensions|TaskAsyncEnumerableExtensions|ParallelEnumerable)"
      @"^System\.Threading\.(Channels\.|CancellationToken|CancellationTokenSource|CancellationTokenRegistration|TimeProvider|ITimer|Timer|PeriodicTimer|Lock|Interlocked|Volatile|LazyInitializer|Timeout|WaitHandle|ManualResetEventSlim|SemaphoreSlim|CountdownEvent|Barrier|ReaderWriterLockSlim)"
      @"^System\.(IAsyncDisposable|IDisposable|IAsyncEnumerable|TimeProvider|TimeoutException|OperationCanceledException)"
      @"^System\.Runtime\.CompilerServices\.(AsyncTaskMethodBuilder|AsyncValueTaskMethodBuilder|ConfiguredTaskAwaitable|ConfiguredValueTaskAwaitable|IAsyncStateMachine|AsyncIteratorMethodBuilder|TaskAwaiter|ValueTaskAwaiter|PoolingAsyncValueTaskMethodBuilder|EnumeratorCancellationAttribute|AsyncMethodBuilderAttribute|INotifyCompletion|ICriticalNotifyCompletion)" ]

let private bclLanguageErrorsIncludes =
    [ @"^System\.(Nullable|Nullable`1|Func|Action|Predicate|Comparison|Converter|Lazy|Tuple|ValueTuple|Exception|AggregateException|SystemException|InvalidOperationException|ArgumentNullException|ArgumentException|ArgumentOutOfRangeException|OperationCanceledException|TimeoutException|ObjectDisposedException|NotSupportedException|NotImplementedException|FormatException|Environment|Math|Convert|String|StringComparison|DateTime|DateTimeOffset|TimeSpan|Guid|Uri|Random|Version|IEquatable|IComparable|IFormattable|ISpanFormattable|Comparison`1)"
      @"^System\.Diagnostics\.CodeAnalysis\.(MaybeNull|NotNull|AllowNull|DisallowNull|MaybeNullWhen|NotNullWhen|NotNullIfNotNull|MemberNotNull|DoesNotReturn|DoesNotReturnIf|SetsRequiredMembers|StringSyntax)"
      @"^System\.Runtime\.CompilerServices\.(NullableAttribute|NullableContextAttribute|IsReadOnlyAttribute|IsByRefLikeAttribute|RequiredMemberAttribute|CompilerFeatureRequiredAttribute)" ]

/// A path expressed as a root key plus a relative suffix.
type PathSpec =
    { Root: string
      Rel: string
      Kind: string }

/// One dumper invocation; `ListTypes` selects the type-list target shape.
type Target =
    { Name: string
      Title: string
      Mode: string
      Assemblies: PathSpec list
      CoreDir: PathSpec option
      ResolveDirs: PathSpec list
      Includes: string list
      ListTypes: bool }

let private fileSpec (root: string) (rel: string) : PathSpec =
    { Root = root; Rel = rel; Kind = "file" }

let private dirSpec (root: string) : PathSpec =
    { Root = root; Rel = ""; Kind = "dir" }

let private target
    (name: string)
    (title: string)
    (mode: string)
    (assemblies: PathSpec list)
    : Target =
    { Name = name
      Title = title
      Mode = mode
      Assemblies = assemblies
      CoreDir = None
      ResolveDirs = []
      Includes = []
      ListTypes = false }

// The FunnySharp self-dump labels are commit-bound and recorded deliberately in
// this table (they match the committed dumps); third-party survey titles stay
// pinned to their recorded baseline. Order is fixed: 11 generation targets then
// the language-ext type list.
let TARGETS : Target list =
    [ { (target "funny-sharp-core" "FunnySharp core public API (Goal 16 completion, 0.1.0)" "runtime" [ fileSpec rootFunnySharpBin "FunnySharp.dll" ]) with
          CoreDir = None
          ResolveDirs = []
          Includes = []
          ListTypes = false }
      { (target
             "funny-sharp-aspnetcore"
             "FunnySharp.AspNetCore public API (Goal 16 completion, 0.1.0)"
             "runtime"
             [ fileSpec rootFunnySharpAspnetBin "FunnySharp.AspNetCore.dll" ]) with
          ResolveDirs = [ dirSpec rootFunnySharpBin; dirSpec rootAspnetFramework ] }
      target "funcky" "Public API inventory: funcky" "runtime" [ fileSpec rootBaseline "funcky.3.6.0/lib/net10.0/Funcky.dll" ]
      { (target
             "funcky-analyzers"
             "Funcky built-in analyzers (metadata mode)"
             "metadata"
             [ fileSpec rootBaseline "funcky.3.6.0/analyzers/dotnet/cs/Funcky.BuiltinAnalyzers.dll" ]) with
          CoreDir = Some(dirSpec rootRef)
          ResolveDirs = [ dirSpec rootRoslyn ] }
      target
          "csharpfunctionalextensions"
          "Public API inventory: csharpfunctionalextensions"
          "runtime"
          [ fileSpec rootBaseline "csharpfunctionalextensions.3.7.0/lib/net8.0/CSharpFunctionalExtensions.dll" ]
      { (target
             "fsharp-core"
             "Public API inventory: fsharp-core"
             "runtime"
             [ fileSpec rootBaseline "fsharp.core.10.1.401/lib/netstandard2.1/FSharp.Core.dll" ]) with
          Includes = [ fsharpInclude ] }
      { (target
             "language-ext"
             "Public API inventory: language-ext"
             "metadata"
             [ fileSpec rootBaseline "languageext.core.4.4.9/lib/netstandard2.0/LanguageExt.Core.dll" ]) with
          CoreDir = Some(dirSpec rootRef)
          Includes = [ languageExtInclude ] }
      { (target
             "bcl-sequences-linq"
             "Public API inventory: bcl-sequences-linq"
             "metadata"
             [ fileSpec rootRef "System.Linq.dll"
               fileSpec rootRef "System.Linq.AsyncEnumerable.dll"
               fileSpec rootRef "System.Runtime.dll"
               fileSpec rootRef "System.Collections.dll"
               fileSpec rootRef "System.Memory.dll"
               fileSpec rootRef "System.Buffers.dll"
               fileSpec rootRef "System.Threading.Tasks.Extensions.dll" ]) with
          CoreDir = Some(dirSpec rootRef)
          Includes = bclSequencesLinqIncludes }
      { (target
             "bcl-collections-immutable"
             "Public API inventory: bcl-collections-immutable"
             "metadata"
             [ fileSpec rootRef "System.Collections.Immutable.dll"
               fileSpec rootRef "System.Collections.dll"
               fileSpec rootRef "System.Collections.Concurrent.dll"
               fileSpec rootRef "System.Linq.dll" ]) with
          CoreDir = Some(dirSpec rootRef)
          Includes = bclCollectionsImmutableIncludes }
      { (target
             "bcl-async-concurrency"
             "Public API inventory: bcl-async-concurrency"
             "metadata"
             [ fileSpec rootRef "System.Runtime.dll"
               fileSpec rootRef "System.Threading.Channels.dll"
               fileSpec rootRef "System.Threading.Tasks.Parallel.dll"
               fileSpec rootRef "System.Threading.Tasks.dll"
               fileSpec rootRef "System.Threading.dll" ]) with
          CoreDir = Some(dirSpec rootRef)
          Includes = bclAsyncConcurrencyIncludes }
      { (target
             "bcl-language-errors"
             "Public API inventory: bcl-language-errors"
             "metadata"
             [ fileSpec rootRef "System.Runtime.dll"
               fileSpec rootRef "System.Runtime.Extensions.dll"
               fileSpec rootRef "System.Linq.Expressions.dll" ]) with
          CoreDir = Some(dirSpec rootRef)
          Includes = bclLanguageErrorsIncludes }
      { (target
             TYPE_LIST_NAME
             ""
             "metadata"
             [ fileSpec rootBaseline "languageext.core.4.4.9/lib/netstandard2.0/LanguageExt.Core.dll" ]) with
          CoreDir = Some(dirSpec rootRef)
          ListTypes = true } ]

/// The resolved environment inputs the orchestrator works from.
type Inputs =
    { BaselineRoot: string option
      RefPackDir: string option
      FunnySharpBin: string
      FunnySharpAspnetBin: string
      DotnetRoot: string
      AspnetFrameworkDir: string option
      RoslynDir: string option
      Csproj: string }

/// One required path with the purpose shown in preflight reports.
type RequiredInput =
    { Display: string
      Path: string option
      Kind: string
      Purpose: string }

    member this.Present =
        match this.Path with
        | None -> false
        | Some path -> if this.Kind = "dir" then Directory.Exists path else File.Exists path

// Natural version sort ("10.0.9" < "10.0.11"), matching Python's
// re.split(r"(\d+)", name) key of (0, text) / (1, int) pairs. The union case
// order (Text before Number) reproduces the 0/1 tuple ordering.
type private VersionPart =
    | Text of string
    | Number of int

let private versionKey (name: string) : VersionPart list =
    let parts = ResizeArray<VersionPart>()
    let buffer = StringBuilder()

    let flushText () =
        parts.Add(Text(buffer.ToString()))
        buffer.Clear() |> ignore

    let mutable index = 0

    while index < name.Length do
        let ch = name.[index]

        if Char.IsAsciiDigit ch then
            flushText ()
            let start = index

            while index < name.Length && Char.IsAsciiDigit name.[index] do
                index <- index + 1

            parts.Add(Number(int (name.Substring(start, index - start))))
        else
            buffer.Append ch |> ignore
            index <- index + 1

    flushText ()
    List.ofSeq parts

let private fileNameOf (path: string) : string = Path.GetFileName path

let private newestVersionDir (parent: string) : string option =
    if not (Directory.Exists parent) then
        None
    else
        let candidates = Directory.GetDirectories parent |> Array.toList

        match candidates with
        | [] -> None
        | _ -> Some(candidates |> List.maxBy (fun directory -> versionKey (fileNameOf directory)))

let private globalJsonSdkVersion (repoRoot: string) : string option =
    try
        let path = Path.Combine(repoRoot, "global.json")

        if not (File.Exists path) then
            None
        else
            use document = JsonDocument.Parse(File.ReadAllText path)

            match document.RootElement.TryGetProperty "sdk" with
            | true, sdk ->
                match sdk.TryGetProperty "version" with
                | true, version when version.ValueKind = JsonValueKind.String ->
                    match version.GetString() with
                    | null -> None
                    | text when text = "" -> None
                    | text -> Some text
                | _ -> None
            | _ -> None
    with _ ->
        None

let private defaultRoslynDir (repoRoot: string) (dotnetRoot: string) : string option =
    let sdkParent = Path.Combine(dotnetRoot, "sdk")
    let pinned = globalJsonSdkVersion repoRoot

    let sdk =
        match pinned with
        | Some version when Directory.Exists(Path.Combine(sdkParent, version)) -> Some(Path.Combine(sdkParent, version))
        | _ -> newestVersionDir sdkParent

    sdk |> Option.map (fun directory -> Path.Combine(directory, "Roslyn", "bincore"))

let internal homeDirectory () : string =
    match Environment.GetEnvironmentVariable "HOME" with
    | null | "" -> Environment.GetFolderPath Environment.SpecialFolder.UserProfile
    | home -> home

/// Resolve the environment inputs the way inventory.py does, honouring the
/// injected environment map (HOME, DOTNET_ROOT, FUNNY_SHARP_BIN, ...).
let resolveInputs
    (repoRoot: string)
    (env: Map<string, string>)
    (baselineRoot: string option)
    (refPackDir: string option)
    : Inputs =
    let envValue key =
        match Map.tryFind key env with
        | Some value when value <> "" -> Some value
        | _ -> None

    let home =
        match envValue "HOME" with
        | Some value -> value
        | None -> homeDirectory ()

    let dotnetRoot =
        match envValue "DOTNET_ROOT" with
        | Some value -> value
        | None -> Path.Combine(home, ".dotnet")

    let funnySharpBin =
        match envValue "FUNNY_SHARP_BIN" with
        | Some value -> value
        | None -> Path.Combine(repoRoot, "src", "FunnySharp", "bin", "Release", "net10.0")

    let funnySharpAspnetBin =
        match envValue "FUNNY_SHARP_ASPNET_BIN" with
        | Some value -> value
        | None -> Path.Combine(repoRoot, "src", "FunnySharp.AspNetCore", "bin", "Release", "net10.0")

    let aspnetFrameworkDir =
        match envValue "ASPNET_FRAMEWORK_DIR" with
        | Some value -> Some value
        | None -> newestVersionDir (Path.Combine(dotnetRoot, "shared", "Microsoft.AspNetCore.App"))

    let roslynDir =
        match envValue "ROSLYN_DIR" with
        | Some value -> Some value
        | None -> defaultRoslynDir repoRoot dotnetRoot

    let nonEmpty value =
        match value with
        | Some text when text <> "" -> Some text
        | _ -> None

    { BaselineRoot = nonEmpty baselineRoot
      RefPackDir = nonEmpty refPackDir
      FunnySharpBin = funnySharpBin
      FunnySharpAspnetBin = funnySharpAspnetBin
      DotnetRoot = dotnetRoot
      AspnetFrameworkDir = aspnetFrameworkDir
      RoslynDir = roslynDir
      Csproj = Path.Combine(repoRoot, "eng", "next-stage-inventory", "api-inventory.csproj") }

let private rootFor (inputs: Inputs) (key: string) : string option =
    match key with
    | "baseline" -> inputs.BaselineRoot
    | "ref" -> inputs.RefPackDir
    | "funny_sharp_bin" -> Some inputs.FunnySharpBin
    | "funny_sharp_aspnet_bin" -> Some inputs.FunnySharpAspnetBin
    | "aspnet_framework" -> inputs.AspnetFrameworkDir
    | "roslyn" -> inputs.RoslynDir
    | _ -> None

let private combineRel (baseDirectory: string) (rel: string) : string =
    if rel = "" then
        baseDirectory
    else
        Path.Combine(baseDirectory, rel.Replace('/', Path.DirectorySeparatorChar))

/// The absolute-or-rooted path a spec resolves to, or None when its root is absent.
let resolveSpec (inputs: Inputs) (spec: PathSpec) : string option =
    rootFor inputs spec.Root |> Option.map (fun baseDirectory -> combineRel baseDirectory spec.Rel)

let private missingRootDisplay (key: string) : string =
    match key with
    | "baseline" -> "<baseline-root>"
    | "ref" -> "<ref-pack-dir>"
    | "aspnet_framework" -> "<DOTNET_ROOT>/shared/Microsoft.AspNetCore.App/<version>"
    | "roslyn" -> "<DOTNET_ROOT>/sdk/<version>/Roslyn/bincore"
    | other -> sprintf "<%s>" other

let private displaySpec (inputs: Inputs) (spec: PathSpec) : string =
    match rootFor inputs spec.Root with
    | Some baseDirectory -> combineRel baseDirectory spec.Rel
    | None ->
        let prefix = missingRootDisplay spec.Root
        if spec.Rel = "" then prefix else prefix + "/" + spec.Rel

/// Every required input in first-seen order, de-duplicated by (display, kind).
let requiredInputs (inputs: Inputs) : RequiredInput list =
    let required = ResizeArray<RequiredInput>()
    let seen = HashSet<string * string>()

    let add (display: string) (path: string option) (kind: string) (purpose: string) =
        if seen.Add(display, kind) then
            required.Add
                { Display = display
                  Path = path
                  Kind = kind
                  Purpose = purpose }

    add inputs.Csproj (Some inputs.Csproj) "file" "inventory dumper project"

    for target in TARGETS do
        for spec in target.Assemblies do
            add
                (displaySpec inputs spec)
                (resolveSpec inputs spec)
                spec.Kind
                (sprintf "required by target %s" target.Name)

        for spec in target.ResolveDirs do
            add
                (displaySpec inputs spec)
                (resolveSpec inputs spec)
                spec.Kind
                (sprintf "resolve directory for target %s" target.Name)

        match target.CoreDir with
        | Some spec ->
            add
                (displaySpec inputs spec)
                (resolveSpec inputs spec)
                spec.Kind
                (sprintf "core directory for target %s" target.Name)
        | None -> ()

    List.ofSeq required

let missingInputs (inputs: Inputs) : RequiredInput list =
    requiredInputs inputs |> List.filter (fun item -> not item.Present)

let printMissingInputs (stderr: TextWriter) (missing: RequiredInput list) : unit =
    for item in missing do
        stderr.WriteLine(sprintf "MISSING: %s (%s)" item.Display item.Purpose)

    stderr.WriteLine remediation

/// Report-only input status. Returns 0 when every input is present else 2.
let checkInputs (stdout: TextWriter) (stderr: TextWriter) (inputs: Inputs) : int =
    let items = requiredInputs inputs
    let presence = items |> List.map (fun item -> item, item.Present)

    for item, present in presence do
        let state = if present then "OK" else "MISSING"
        stdout.WriteLine(sprintf "%s: %s (%s)" state item.Display item.Purpose)

    let missing = presence |> List.filter (fun (_, present) -> not present) |> List.map fst

    if not missing.IsEmpty then
        stderr.WriteLine(
            sprintf "INPUT CHECK FAILED: %d of %d required inputs are missing." missing.Length items.Length
        )

        stderr.WriteLine remediation
        2
    else
        stdout.WriteLine(sprintf "INPUT CHECK OK: all %d required inputs present." items.Length)
        0
