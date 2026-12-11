module FunnySharp.Harness.MsBuild

// MSBuild and the Roslyn compiler server keep persistent nodes after a build.
// A captured invocation that enforces a timeout can then wait on the inherited
// stdout/stderr handles for as long as a node lives. Every captured
// `dotnet build|test|publish` invocation therefore carries both environment
// guards, and the verb's argument list gets the switches it accepts.

open System
open System.IO

[<Literal>]
let NodeReuseArgument = "-nr:false"

[<Literal>]
let SharedCompilationArgument = "-p:UseSharedCompilation=false"

[<Literal>]
let NodeReuseEnvironmentVariable = "MSBUILDDISABLENODEREUSE"

[<Literal>]
let ServerEnvironmentVariable = "DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"

// The guarded verbs are the captured ones that compile code or produce
// packages; restore, clean and format start no reusable compile server.
let private capturedVerbs = Set.ofList [ "build"; "test"; "publish"; "pack" ]

// `dotnet test` (Microsoft.Testing.Platform) forwards unrecognized switches to
// the test application, so `-nr:false` would fail the run as an invalid
// test-platform option. It accepts the shared-compilation property while it
// builds; with --no-build it starts no compile server at all.
let private switchedVerbs = Set.ofList [ "build"; "publish"; "pack" ]

let private isDotnet (exe: string) : bool =
    String.Equals(Path.GetFileNameWithoutExtension exe, "dotnet", StringComparison.OrdinalIgnoreCase)

/// True when a captured child can leave an MSBuild node holding the pipes.
let needsGuards (exe: string) (arguments: string list) : bool =
    isDotnet exe
    && (match arguments with
        | verb :: _ -> capturedVerbs.Contains verb
        | [] -> false)

let private isSharedCompilationSwitch (argument: string) : bool =
    argument.StartsWith("-p:UseSharedCompilation=", StringComparison.OrdinalIgnoreCase)
    || argument.StartsWith("/p:UseSharedCompilation=", StringComparison.OrdinalIgnoreCase)

let private switchesFor (exe: string) (arguments: string list) : string list =
    if not (isDotnet exe) then
        []
    else
        match arguments with
        | verb :: rest when switchedVerbs.Contains verb ->
            [ if not (List.contains NodeReuseArgument rest) then
                  NodeReuseArgument
              if not (List.exists isSharedCompilationSwitch rest) then
                  SharedCompilationArgument ]
        | "test" :: rest when not (List.contains "--no-build" rest) ->
            [ if not (List.exists isSharedCompilationSwitch rest) then
                  SharedCompilationArgument ]
        | _ -> []

/// Insert the guards after the verb unless the caller already passed them.
let argumentsFor (exe: string) (arguments: string list) : string list =
    match switchesFor exe arguments, arguments with
    | [], _ -> arguments
    | switches, verb :: rest -> verb :: switches @ rest
    | _, [] -> arguments

/// Add the server-node environment guards to a captured child's environment.
let environmentFor (exe: string) (arguments: string list) (environment: Map<string, string>) : Map<string, string> =
    if needsGuards exe arguments then
        environment
        |> Map.add NodeReuseEnvironmentVariable "1"
        |> Map.add ServerEnvironmentVariable "1"
    else
        environment

/// The ordered environment form used by runners that pass key/value pairs.
let listEnvironmentFor
    (exe: string)
    (arguments: string list)
    (environment: (string * string) list)
    : (string * string) list =
    if needsGuards exe arguments then
        (NodeReuseEnvironmentVariable, "1") :: (ServerEnvironmentVariable, "1") :: environment
    else
        environment
