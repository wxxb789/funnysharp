module FunnySharp.Harness.Tests.MsBuildTests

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
        let arguments = argumentsFor @"C:\Program Files\dotnet\dotnet.exe" [ "build"; "FunnySharp.slnx" ]
        Assert.Equal<string list>([ "build"; NodeReuseArgument; SharedCompilationArgument; "FunnySharp.slnx" ], arguments)

    [<Theory>]
    [<InlineData("test")>]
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
    member _.DotnetTestKeepsItsArgumentsBecauseMtpForwardsUnknownSwitches() =
        let arguments = [ "test"; "FunnySharp.slnx"; "--no-build"; "--no-restore" ]
        Assert.Equal<string list>(arguments, argumentsFor "dotnet" arguments)

    [<Fact>]
    member _.CallerSuppliedGuardsAreNotDuplicated() =
        let arguments = [ "build"; NodeReuseArgument; "/p:UseSharedCompilation=false"; "FunnySharp.slnx" ]
        Assert.Equal<string list>(arguments, argumentsFor "dotnet" arguments)

    [<Fact>]
    member _.EnvironmentGuardAppliesOnlyToGuardedInvocations() =
        Assert.Equal(
            Some "1",
            environmentFor "dotnet" [ "build"; "FunnySharp.slnx" ] Map.empty
            |> Map.tryFind NodeReuseEnvironmentVariable
        )

        Assert.True(environmentFor "dotnet" [ "restore"; "FunnySharp.slnx" ] Map.empty |> Map.isEmpty)

        let listed =
            listEnvironmentFor "dotnet" [ "test"; "FunnySharp.slnx" ] [ "DOTNET_CLI_UI_LANGUAGE", "en" ]
            |> List.tryFind (fun (key, _) -> key = NodeReuseEnvironmentVariable)
            |> Option.map snd

        Assert.Equal(Some "1", listed)
