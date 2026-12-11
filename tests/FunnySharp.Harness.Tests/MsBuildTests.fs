module FunnySharp.Harness.Tests.MsBuildTests

open System
open System.IO
open Xunit
open FunnySharp.Harness.MsBuild

type MsBuildGuardTests() =
    [<Theory>]
    [<InlineData("build")>]
    [<InlineData("publish")>]
    [<InlineData("pack")>]
    member _.CapturedDotnetVerbsCarryBothGuards(verb: string) =
        Assert.Equal<string list>(
            [ verb; NodeReuseArgument; SharedCompilationArgument; "FunnySharp.slnx" ],
            argumentsFor "dotnet" [ verb; "FunnySharp.slnx" ]
        )

    [<Fact>]
    member _.ResolvedDotnetExecutableStillCarriesGuards() =
        let executable =
            Path.Combine("Program Files", "dotnet", if OperatingSystem.IsWindows() then "dotnet.exe" else "dotnet")

        let arguments = argumentsFor executable [ "build"; "FunnySharp.slnx" ]
        Assert.Equal<string list>([ "build"; NodeReuseArgument; SharedCompilationArgument; "FunnySharp.slnx" ], arguments)

    [<Theory>]
    [<InlineData("restore")>]
    [<InlineData("format")>]
    [<InlineData("run")>]
    [<InlineData("clean")>]
    member _.OtherDotnetVerbsAreLeftAlone(verb: string) =
        Assert.Equal<string list>([ verb; "FunnySharp.slnx" ], argumentsFor "dotnet" [ verb; "FunnySharp.slnx" ])

    [<Fact>]
    member _.NonDotnetExecutablesAreLeftAlone() =
        Assert.Equal<string list>([ "build"; "FunnySharp.slnx" ], argumentsFor "git" [ "build"; "FunnySharp.slnx" ])

    [<Fact>]
    member _.DotnetTestWithNoBuildKeepsItsArgumentsBecauseMtpForwardsUnknownSwitches() =
        let arguments = [ "test"; "FunnySharp.slnx"; "--no-build"; "--no-restore" ]
        Assert.Equal<string list>(arguments, argumentsFor "dotnet" arguments)

    [<Fact>]
    member _.DotnetTestWithoutNoBuildCarriesOnlyTheSharedCompilationSwitch() =
        Assert.Equal<string list>(
            [ "test"; SharedCompilationArgument; "FunnySharp.slnx"; "--no-restore" ],
            argumentsFor "dotnet" [ "test"; "FunnySharp.slnx"; "--no-restore" ]
        )

    [<Fact>]
    member _.CallerSuppliedGuardsAreNotDuplicated() =
        let arguments = [ "build"; NodeReuseArgument; "/p:UseSharedCompilation=false"; "FunnySharp.slnx" ]
        Assert.Equal<string list>(arguments, argumentsFor "dotnet" arguments)

    [<Fact>]
    member _.EnvironmentGuardAppliesOnlyToGuardedInvocations() =
        let guarded = environmentFor "dotnet" [ "test"; "FunnySharp.slnx" ] Map.empty
        Assert.Equal<string option>(Some "1", Map.tryFind NodeReuseEnvironmentVariable guarded)
        Assert.Equal<string option>(Some "1", Map.tryFind ServerEnvironmentVariable guarded)

        Assert.True(environmentFor "dotnet" [ "restore"; "FunnySharp.slnx" ] Map.empty |> Map.isEmpty)

        let listed =
            listEnvironmentFor "dotnet" [ "test"; "FunnySharp.slnx" ] [ "DOTNET_CLI_UI_LANGUAGE", "en" ]

        Assert.Equal<string option>(
            Some "1",
            listed |> List.tryFind (fun (key, _) -> key = NodeReuseEnvironmentVariable) |> Option.map snd
        )

        Assert.Equal<string option>(
            Some "1",
            listed |> List.tryFind (fun (key, _) -> key = ServerEnvironmentVariable) |> Option.map snd
        )
