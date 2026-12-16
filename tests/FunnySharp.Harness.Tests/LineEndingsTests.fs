module FunnySharp.Harness.Tests.LineEndingsTests

open System
open System.IO
open System.Text
open Xunit
open FunnySharp.Harness
open FunnySharp.Harness.Proc
open FunnySharp.Harness.Tests.Support

let private runMain (argv: string list) : int * string * string =
    use stdout = new StringWriter()
    use stderr = new StringWriter()
    let exitCode = LineEndings.mainWith stdout stderr argv
    exitCode, stdout.ToString(), stderr.ToString()

let private runGit (root: string) (arguments: string list) =
    let result =
        runCaptureBounded (Some root) (InheritWith []) (TimeSpan.FromSeconds 30.0) "git" arguments

    if result.ExitCode <> 0 then
        failwithf "git %s failed: %s%s" (String.concat " " arguments) result.Stdout result.Stderr

type LineEndingsTests() =

    [<Fact>]
    member _.TrackedEolProblemsFlagsCrlfAndMixedAndSkipsLfBinaryAndFrozenArchives() =
        let lines =
            [ "i/lf    w/lf    attr/text eol=lf      \tsrc/Good.cs"
              "i/none  w/none  attr/                 \tsrc/Empty.cs"
              "i/-text w/-text attr/                 \tdocs/assets/logo.webp"
              "i/crlf  w/crlf  attr/                 \tsrc/BadCrlf.cs"
              "i/mixed w/mixed attr/                 \tsrc/BadMixed.cs"
              "i/crlf  w/crlf  attr/-text            \teng/evaluation/results/r1/build.stdout.log"
              "i/mixed w/mixed attr/-text            \teng/evaluation/studies/s1/record.json"
              "i/mixed w/mixed attr/-text            \tdocs/audits/goal-24-resolution/evidence/env.log" ]

        let problems = LineEndings.trackedEolProblems lines
        Assert.Equal(2, problems.Length)
        Assert.Contains(problems, fun l -> l.Contains("src/BadCrlf.cs"))
        Assert.Contains(problems, fun l -> l.Contains("src/BadMixed.cs"))

    [<Fact>]
    member _.CrTextFilesFlagsCrlfTextAndSkipsBinaryAndFrozenArchives() =
        use temp = new TempDirectory()
        File.WriteAllText(Path.Combine(temp.Path, "lf.txt"), "line1\nline2\n", Encoding.UTF8)
        File.WriteAllText(Path.Combine(temp.Path, "crlf.txt"), "line1\r\nline2\r\n", Encoding.UTF8)
        File.WriteAllBytes(Path.Combine(temp.Path, "binary.bin"), [| 0uy; 13uy; 10uy; 65uy |])

        let frozenDir = Path.Combine(temp.Path, "eng", "evaluation", "results", "run-1")
        Directory.CreateDirectory frozenDir |> ignore
        File.WriteAllText(Path.Combine(frozenDir, "log.txt"), "frozen\r\n", Encoding.UTF8)

        let bad =
            LineEndings.crTextFiles
                temp.Path
                [ "lf.txt"; "crlf.txt"; "binary.bin"; "eng/evaluation/results/run-1/log.txt" ]

        Assert.Equal<string list>([ "crlf.txt" ], bad)

    [<Fact>]
    member _.RepositoryWithLfOnlyPassesAndCrlfFails() =
        use temp = new TempDirectory()
        runGit temp.Path [ "init"; "-q" ]
        runGit temp.Path [ "config"; "core.autocrlf"; "false" ]
        File.WriteAllText(Path.Combine(temp.Path, "good.fs"), "let x = 1\n", Encoding.UTF8)
        runGit temp.Path [ "add"; "good.fs" ]

        let passCode, passOut, _ = runMain [ "--repository-root"; temp.Path ]
        Assert.Equal(0, passCode)
        Assert.Contains("OK:", passOut)

        File.WriteAllText(Path.Combine(temp.Path, "bad.fs"), "let y = 2\r\n", Encoding.UTF8)
        runGit temp.Path [ "add"; "bad.fs" ]

        let failCode, _, failErr = runMain [ "--repository-root"; temp.Path ]
        Assert.Equal(1, failCode)
        Assert.Contains("bad.fs", failErr)
        Assert.Contains("FAIL:", failErr)

    [<Fact>]
    member _.RepositoryPassesLineEndingsGuard() =
        match LineEndings.checkRepository (repositoryRoot ()) with
        | Error message -> Assert.Fail message
        | Ok summary ->
            Assert.True(summary.TrackedCount > 50, sprintf "expected > 50 tracked files, got %d" summary.TrackedCount)
            Assert.Equal<string list>([], summary.BadTrackedEol)
            Assert.Equal<string list>([], summary.CrFiles)
