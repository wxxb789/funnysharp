open System
open System.Diagnostics
open System.IO

let private root = Path.GetFullPath __SOURCE_DIRECTORY__
let private project = Path.Combine(root, ".harness", "FunnySharp.Harness.fsproj")
let private dll = Path.Combine(root, ".harness", "bin", "Debug", "net10.0", "FunnySharp.Harness.dll")

let private runDotnet (args: string list) =
    let info = ProcessStartInfo("dotnet", UseShellExecute = false, WorkingDirectory = root, CreateNoWindow = true)
    for arg in args do info.ArgumentList.Add arg
    info.Environment.["MSBUILDDISABLENODEREUSE"] <- "1"
    info.Environment.["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] <- "1"
    use proc = Process.Start info
    proc.WaitForExit()
    proc.ExitCode

let private ensureBuilt () =
    let inputs =
        [| yield! Directory.GetFiles(Path.Combine(root, ".harness"), "*.fs")
           yield! Directory.GetFiles(Path.Combine(root, ".harness"), "*.fsproj")
           for f in [ ".harness/packages.lock.json"; "Directory.Build.props"; "global.json" ] do
               let p = Path.Combine(root, f) in if File.Exists p then yield p |]
    let latestInput = inputs |> Array.map File.GetLastWriteTimeUtc |> Array.fold max DateTime.MinValue
    if File.Exists dll && File.GetLastWriteTimeUtc dll > latestInput then 0
    else runDotnet [ "build"; "-nr:false"; "-p:UseSharedCompilation=false"; project; "-p:RestoreLockedMode=true"; "--nologo"; "-v"; "quiet" ]

let private argv = fsi.CommandLineArgs |> Array.skip 1 |> Array.toList
let code = match ensureBuilt () with 0 -> runDotnet (dll :: argv) | failed -> failed
exit code
