module FunnySharp.Harness.MsBuild

// MSBuild and the Roslyn compiler server keep persistent nodes after a build.
// A captured invocation that enforces a timeout can then wait on the inherited
// stdout/stderr handles for as long as a node lives. Every captured
// `dotnet build|test|publish` invocation therefore carries the node-reuse
// environment guard, and the verbs that accept MSBuild switches also carry both
// switches on their argument list.

open System
open System.IO

[<Literal>]
let NodeReuseArgument = "-nr:false"

[<Literal>]
let SharedCompilationArgument = "-p:UseSharedCompilation=false"

[<Literal>]
let NodeReuseEnvironmentVariable = "MSBUILDDISABLENODEREUSE"

// The guarded verbs are the captured ones that compile code or produce
// packages; restore, clean and format start no reusable compile server.
let private capturedVerbs = Set.ofList [ "build"; "test"; "publish"; "pack" ]

// `dotnet test` (Microsoft.Testing.Platform) forwards unrecognized switches to
// the test application, so the argument guards would fail the run as invalid
// test-platform options. Its persistent build nodes are disabled by the
// environment guard; the commands that run tests pass --no-build anyway.
let private switchedVerbs = Set.ofList [ "build"; "publish"; "pack" ]

let private isDotnet (exe: string) : bool =
    String.Equals(Path.GetFileNameWithoutExtension exe, "dotnet", StringComparison.OrdinalIgnoreCase)

/// True when a captured child can leave an MSBuild node holding the pipes.
let needsGuards (exe: string) (arguments: string list) : bool =
    isDotnet exe
    && (match arguments with
        | verb :: _ -> capturedVerbs.Contains verb
        | [] -> false)

let private acceptsSwitches (exe: string) (arguments: string list) : bool =
    isDotnet exe
    && (match arguments with
        | verb :: _ -> switchedVerbs.Contains verb
        | [] -> false)

let private isSharedCompilationSwitch (argument: string) : bool =
    argument.StartsWith("-p:UseSharedCompilation=", StringComparison.OrdinalIgnoreCase)
    || argument.StartsWith("/p:UseSharedCompilation=", StringComparison.OrdinalIgnoreCase)

/// Insert the two pipe guards after the verb unless the caller already passed them.
let argumentsFor (exe: string) (arguments: string list) : string list =
    if not (acceptsSwitches exe arguments) then
        arguments
    else
        match arguments with
        | verb :: rest ->
            let missing =
                [ if not (List.contains NodeReuseArgument rest) then
                      NodeReuseArgument
                  if not (List.exists isSharedCompilationSwitch rest) then
                      SharedCompilationArgument ]

            verb :: missing @ rest
        | [] -> arguments

/// Add the node-reuse environment guard to a captured child's environment.
let environmentFor (exe: string) (arguments: string list) (environment: Map<string, string>) : Map<string, string> =
    if needsGuards exe arguments then
        Map.add NodeReuseEnvironmentVariable "1" environment
    else
        environment

/// The ordered environment form used by runners that pass key/value pairs.
let listEnvironmentFor
    (exe: string)
    (arguments: string list)
    (environment: (string * string) list)
    : (string * string) list =
    if needsGuards exe arguments then
        (NodeReuseEnvironmentVariable, "1") :: environment
    else
        environment
