module FunnySharp.Harness.Proc

// Process helpers over System.Diagnostics.Process. Every child is started with
// ArgumentList so no caller ever builds a shell string. Captured and streaming
// dotnet builds receive MSBuild node-reuse guards, Windows children suppress
// console windows (CreateNoWindow), and timed-out children kill their process
// tree before draining pipes with a hard bound.

open System
open System.Collections
open System.Diagnostics
open System.IO
open System.Text
open System.Threading.Tasks
open FunnySharp.Harness
open FunnySharp.Harness.Output

let private defaultCaptureTimeout = TimeSpan.FromSeconds 600.0
let private pipeDrainTimeout = TimeSpan.FromSeconds 5.0

/// Exit code reported when a bounded child exceeds its timeout.
[<Literal>]
let TimeoutExitCode = 124

/// Captured process outcome: exit code plus the decoded stdout and stderr.
type ProcessResult =
    { ExitCode: int
      Stdout: string
      Stderr: string }

/// Captured process outcome with raw stdout and stderr bytes.
type RawProcessResult =
    { RawExitCode: int
      RawStdout: byte array
      RawStderr: byte array }

/// How a child process's environment should be constructed.
type EnvironmentMode =
    | InheritWith of (string * string option) list
    | ReplaceWith of Map<string, string>

/// The current process environment as a map, for child environments built from it.
let environmentMap () : Map<string, string> =
    Environment.GetEnvironmentVariables()
    |> Seq.cast<DictionaryEntry>
    |> Seq.map (fun entry -> string entry.Key, string entry.Value)
    |> Map.ofSeq

/// Resolve a command on PATH (honouring PATHEXT on Windows and execute bits on POSIX).
let findExecutable (name: string) (env: Map<string, string>) : string option =
    let path =
        match Map.tryFind "PATH" env with
        | Some value -> value
        | None -> Map.tryFind "Path" env |> Option.defaultValue ""

    let extensions =
        if OperatingSystem.IsWindows() then
            let pathext =
                match Map.tryFind "PATHEXT" env with
                | Some value when not (String.IsNullOrEmpty value) -> value
                | _ ->
                    defaultArg (Option.ofObj (Environment.GetEnvironmentVariable "PATHEXT")) ".EXE;.CMD;.BAT;.COM"

            (if String.IsNullOrEmpty pathext then ".EXE;.CMD;.BAT;.COM" else pathext).Split(';')
        else
            [||]

    let isExecutable (candidate: string) =
        if not (File.Exists candidate) then
            false
        elif OperatingSystem.IsWindows() then
            true
        else
            try
                let mode = File.GetUnixFileMode candidate

                mode.HasFlag UnixFileMode.UserExecute
                || mode.HasFlag UnixFileMode.GroupExecute
                || mode.HasFlag UnixFileMode.OtherExecute
            with _ ->
                true

    let tryDirectory (directory: string) =
        let baseDirectory = if directory = "" then "." else directory

        let candidates =
            if OperatingSystem.IsWindows() then
                if Path.HasExtension name then
                    [ Path.Combine(baseDirectory, name) ]
                else
                    [ for extension in extensions -> Path.Combine(baseDirectory, name + extension) ]
            else
                [ Path.Combine(baseDirectory, name) ]

        candidates |> List.tryFind isExecutable

    path.Split(Path.PathSeparator) |> Array.tryPick tryDirectory

let private resolveExecutable (exe: string) (envMode: EnvironmentMode) : string =
    if exe.Contains(Path.DirectorySeparatorChar) || exe.Contains(Path.AltDirectorySeparatorChar) then
        exe
    else
        match envMode with
        | ReplaceWith env -> findExecutable exe env |> Option.defaultValue exe
        | InheritWith _ -> exe

let private createStartInfo
    (exe: string)
    (args: string list)
    (workingDirectory: string option)
    (redirect: bool)
    (envMode: EnvironmentMode)
    =
    let resolvedExe = resolveExecutable exe envMode
    let guardedArgs = MsBuild.argumentsFor resolvedExe args
    let info = ProcessStartInfo(resolvedExe)
    info.UseShellExecute <- false
    info.CreateNoWindow <- true
    info.RedirectStandardOutput <- redirect
    info.RedirectStandardError <- redirect

    if redirect then
        // Git and the .NET CLI emit UTF-8 on every host; without this the
        // Windows console code page would garble non-ASCII paths and output.
        info.StandardOutputEncoding <- Encoding.UTF8
        info.StandardErrorEncoding <- Encoding.UTF8

    workingDirectory |> Option.iter (fun dir -> info.WorkingDirectory <- dir)

    for arg in guardedArgs do
        info.ArgumentList.Add arg

    match envMode with
    | InheritWith overrides ->
        for key, value in overrides do
            match value with
            | Some text -> info.Environment.[key] <- text
            | None -> info.Environment.Remove key |> ignore

        for key, value in MsBuild.listEnvironmentFor resolvedExe guardedArgs [] do
            info.Environment.[key] <- value
    | ReplaceWith env ->
        let guardedEnv = MsBuild.environmentFor resolvedExe guardedArgs env
        info.Environment.Clear()

        for KeyValue(key, value) in guardedEnv do
            info.Environment.[key] <- value

    info

let private killTree (proc: Process) : unit =
    try
        proc.Kill true
    with _ ->
        ()

    try
        proc.WaitForExit 5000 |> ignore
    with _ ->
        ()

let private drainBounded (fallback: 'T) (task: Task<'T>) : 'T =
    try
        if task.Wait pipeDrainTimeout then task.Result else fallback
    with _ ->
        fallback

/// Run a child process with stdout/stderr captured, explicit environment mode,
/// MSBuild guards, and a hard timeout that kills the entire process tree.
let runCaptureBounded
    (workingDirectory: string option)
    (envMode: EnvironmentMode)
    (timeout: TimeSpan)
    (exe: string)
    (args: string list)
    : ProcessResult =
    use proc = new Process()
    proc.StartInfo <- createStartInfo exe args workingDirectory true envMode

    if not (proc.Start()) then
        invalidOp (sprintf "failed to start process '%s'" exe)

    let stdoutTask = proc.StandardOutput.ReadToEndAsync()
    let stderrTask = proc.StandardError.ReadToEndAsync()

    let timeoutMs =
        let ms = int64 timeout.TotalMilliseconds
        if ms <= 0L then 1 elif ms > int64 Int32.MaxValue then Int32.MaxValue else int ms

    if proc.WaitForExit timeoutMs then
        { ExitCode = proc.ExitCode
          Stdout = drainBounded "" stdoutTask
          Stderr = drainBounded "" stderrTask }
    else
        killTree proc

        let partialStderr = drainBounded "" stderrTask
        let timeoutNotice = sprintf "step timed out after %ds" (max 1 (int timeout.TotalSeconds))

        let combinedStderr =
            if String.IsNullOrWhiteSpace partialStderr then
                timeoutNotice
            else
                partialStderr.TrimEnd() + "\n" + timeoutNotice

        { ExitCode = TimeoutExitCode
          Stdout = drainBounded "" stdoutTask
          Stderr = combinedStderr }

let private readAllBytes (stream: Stream) : byte array =
    use buffer = new MemoryStream()
    stream.CopyTo buffer
    buffer.ToArray()

/// Run a child process capturing raw stdout/stderr bytes, with MSBuild guards
/// and a hard timeout that kills the process tree.
let runCaptureBytesBounded
    (workingDirectory: string option)
    (envMode: EnvironmentMode)
    (timeout: TimeSpan)
    (exe: string)
    (args: string list)
    : RawProcessResult =
    use proc = new Process()
    proc.StartInfo <- createStartInfo exe args workingDirectory true envMode

    if not (proc.Start()) then
        invalidOp (sprintf "failed to start process '%s'" exe)

    let stdoutTask = Task.Run(fun () -> readAllBytes proc.StandardOutput.BaseStream)
    let stderrTask = Task.Run(fun () -> readAllBytes proc.StandardError.BaseStream)

    let timeoutMs =
        let ms = int64 timeout.TotalMilliseconds
        if ms <= 0L then 1 elif ms > int64 Int32.MaxValue then Int32.MaxValue else int ms

    if proc.WaitForExit timeoutMs then
        { RawExitCode = proc.ExitCode
          RawStdout = drainBounded [||] stdoutTask
          RawStderr = drainBounded [||] stderrTask }
    else
        killTree proc

        { RawExitCode = TimeoutExitCode
          RawStdout = drainBounded [||] stdoutTask
          RawStderr = Encoding.UTF8.GetBytes(sprintf "process timed out after %ds" (max 1 (int timeout.TotalSeconds))) }

/// Run a child process with stdout and stderr captured, returning them with the
/// exit code whatever that code is.
let runCaptureIn (workingDirectory: string option) (exe: string) (args: string list) : Async<ProcessResult> =
    async { return runCaptureBounded workingDirectory (InheritWith []) defaultCaptureTimeout exe args }

/// Capturing run in the current directory.
let runCapture (exe: string) (args: string list) : Async<ProcessResult> =
    runCaptureIn None exe args

// ---- Synchronous conveniences for fsi call sites ----

let runCaptureSync (exe: string) (args: string list) : ProcessResult =
    runCapture exe args |> Async.RunSynchronously

/// Run a command with its output streamed directly to the terminal, optional
/// environment overrides, MSBuild guards, and an optional hard timeout.
let runStreamingIn
    (workingDirectory: string)
    (environment: (string * string) list)
    (timeout: TimeSpan option)
    (exe: string)
    (args: string list)
    : int =
    use proc = new Process()
    let overrides = environment |> List.map (fun (k, v) -> k, Some v)
    proc.StartInfo <- createStartInfo exe args (Some workingDirectory) false (InheritWith overrides)

    if not (proc.Start()) then
        invalidOp (sprintf "failed to start process '%s'" exe)

    match timeout with
    | None ->
        proc.WaitForExit()
        proc.ExitCode
    | Some limit ->
        let timeoutMs =
            let ms = int64 limit.TotalMilliseconds
            if ms <= 0L then 1 elif ms > int64 Int32.MaxValue then Int32.MaxValue else int ms

        if proc.WaitForExit timeoutMs then
            proc.ExitCode
        else
            killTree proc
            TimeoutExitCode

/// Run a command with its output streamed directly to the terminal.
let runIn (workingDirectory: string) (exe: string) (args: string list) : int =
    runStreamingIn workingDirectory [] None exe args
