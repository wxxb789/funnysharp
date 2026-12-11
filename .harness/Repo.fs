module FunnySharp.Harness.Repo

// Repository discovery and path helpers. The repository root is the nearest
// ancestor directory that holds FunnySharp.slnx.

open System
open System.IO
open System.Runtime.InteropServices
open System.Text
open FunnySharp.Harness.Output
open FunnySharp.Harness.Proc

[<Literal>]
let SolutionFileName = "FunnySharp.slnx"

[<DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)>]
extern uint32 private GetLongPathNameW(string shortPath, StringBuilder longPath, uint32 bufferLength)

let private windowsLongPath (path: string) : string =
    try
        let buffer = StringBuilder(1024)
        let length = GetLongPathNameW(path, buffer, uint32 buffer.Capacity)

        if length = 0u then
            path
        elif int length < buffer.Capacity then
            buffer.ToString()
        else
            let exact = StringBuilder(int length + 1)
            let exactLength = GetLongPathNameW(path, exact, uint32 exact.Capacity)
            if exactLength > 0u then exact.ToString() else path
    with _ ->
        path

/// Absolute path with Windows 8.3 short segments expanded to their long form.
let canonicalPath (path: string) : string =
    let full = Path.GetFullPath path
    if OperatingSystem.IsWindows() then windowsLongPath full else full

/// Walk up from a directory until the solution marker is found.
let tryFindRootFrom (startDirectory: string) : string option =
    let rec loop (directory: string) =
        if File.Exists(Path.Combine(directory, SolutionFileName)) then
            Some(canonicalPath directory)
        else
            match Directory.GetParent directory with
            | null -> None
            | parent -> loop parent.FullName

    loop (canonicalPath startDirectory)

/// Walk up from the current directory until the solution marker is found.
let tryFindRoot () : string option =
    tryFindRootFrom Environment.CurrentDirectory

/// The harness source directory while FSI loads these modules, or the assembly
/// directory once compiled. Never the caller's current directory.
let harnessLocation () : string =
    let sourceDirectory = canonicalPath __SOURCE_DIRECTORY__

    if Directory.Exists sourceDirectory then
        sourceDirectory
    else
        canonicalPath AppContext.BaseDirectory

/// Walk up from the harness location, then fall back to the current directory.
let tryFindRootFromHarnessLocation () : string option =
    match tryFindRootFrom (harnessLocation ()) with
    | Some root -> Some root
    | None -> tryFindRoot ()

/// The repository root, or a failure before any work runs.
let repoRoot () : string =
    match tryFindRootFromHarnessLocation () with
    | Some root -> root
    | None -> failwithf "could not locate '%s' above '%s'" SolutionFileName (harnessLocation ())
