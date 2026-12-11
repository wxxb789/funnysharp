module FunnySharp.Harness.Tests.InvocationTests

// End-to-end invocation & contract proofs for root build.fsx, Repo canonicalization,
// packaging exclusion (.nupkg), lockfile hygiene, and gitleaks secret scanning.

open System
open System.IO
open System.IO.Compression
open System.Runtime.InteropServices
open System.Text
open System.Text.Json
open Xunit
open FunnySharp.Harness
open FunnySharp.Harness.Proc
open FunnySharp.Harness.Tests.Support

[<DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)>]
extern uint32 private GetShortPathNameW(string longPath, StringBuilder shortPath, uint32 bufferLength)

let private shortPath (path: string) : string =
    if not (OperatingSystem.IsWindows()) then
        path
    else
        let buffer = StringBuilder(1024)
        let length = GetShortPathNameW(path, buffer, uint32 buffer.Capacity)
        if length > 0u && int length < buffer.Capacity then buffer.ToString() else path

let private samePath (expected: string) (actual: string) : bool =
    String.Equals(Repo.canonicalPath expected, Repo.canonicalPath actual, StringComparison.OrdinalIgnoreCase)

let private runDispatcher (workingDirectory: string) (args: string list) : ProcessResult =
    let script = Path.Combine(repositoryRoot (), "build.fsx")
    runCaptureBounded (Some workingDirectory) (InheritWith []) (TimeSpan.FromSeconds 120.0) "dotnet" ("fsi" :: script :: "--" :: args)

type RootResolutionAndDispatcherTests() =
    [<Fact>]
    member _.BuildScriptKeepsThinDispatcherCap() =
        let lines = File.ReadAllLines(Path.Combine(repositoryRoot (), "build.fsx"))
        Assert.True(lines.Length <= 30, sprintf "build.fsx has %d lines; the dispatcher cap is 30" lines.Length)

    [<Fact>]
    member _.CanonicalPathExpandsWindowsShortSegments() =
        let root = repositoryRoot ()
        let shortRoot = shortPath root
        Assert.True(samePath root shortRoot)

        match Repo.tryFindRootFrom shortRoot with
        | Some found -> Assert.True(samePath root found)
        | None -> Assert.Fail("Repo.tryFindRootFrom failed on short path " + shortRoot)

    [<Fact>]
    member _.RepoRootResolvesFromHarnessLocation() =
        Assert.True(samePath (repositoryRoot ()) (Repo.repoRoot ()))

    [<Fact>]
    member _.DispatcherRunsFromTempDirectory() =
        use temp = new TempDirectory()
        let help = runDispatcher temp.Path [ "--help" ]
        Assert.True(help.ExitCode = 0, "build.fsx --help from $TEMP failed: " + help.Stderr)
        Assert.Contains("FunnySharp pipelines:", help.Stdout)

        let listed = runDispatcher temp.Path [ "-p"; "check-tooling"; "--list" ]
        Assert.True(listed.ExitCode = 0, "check-tooling --list from $TEMP failed: " + listed.Stderr)
        Assert.Contains("harness-build", listed.Stdout)
        Assert.Contains("check-lockfiles", listed.Stdout)
        Assert.Contains("check-secrets", listed.Stdout)

        let fileSizes = runDispatcher temp.Path [ "-p"; "check-file-sizes" ]
        Assert.True(fileSizes.ExitCode = 0, "check-file-sizes from $TEMP failed: " + fileSizes.Stdout + fileSizes.Stderr)
        Assert.Contains("OK:", fileSizes.Stdout)

        let pins = runDispatcher temp.Path [ "-p"; "check-action-pins" ]
        Assert.True(pins.ExitCode = 0, "check-action-pins from $TEMP failed: " + pins.Stdout + pins.Stderr)
        Assert.Contains("OK:", pins.Stdout)

type PackagingExclusionTests() =
    [<Fact>]
    member _.ValidatePackageRejectsAnyHarnessEntryInNupkg() =
        use temp = new TempDirectory()
        let nupkg = Path.Combine(temp.Path, "FunnySharp.1.0.0.nupkg")

        do
            use archive = ZipFile.Open(nupkg, ZipArchiveMode.Create)
            let add name text =
                let entry = archive.CreateEntry name
                use writer = new StreamWriter(entry.Open())
                writer.Write(text: string)
            add "FunnySharp.nuspec" "<package><metadata><id>FunnySharp</id><version>1.0.0</version><readme>README.md</readme><license type=\"expression\">MIT</license><dependencies><group targetFramework=\"net10.0\"/><group targetFramework=\"net11.0\"/></dependencies></metadata></package>"
            add "README.md" "readme"
            add ".harness/README.md" "leaked harness file"

        let leaked = CompatibilitySpec.harnessEntriesInPackage nupkg
        Assert.Equal<string list>([ ".harness/README.md" ], leaked)
        let ex = Assert.Throws<InvalidOperationException>(fun () -> CompatibilitySpec.validatePackage nupkg "FunnySharp" "1.0.0" "1.0.0" |> ignore)
        Assert.Contains("forbidden harness entries", ex.Message)

    [<Fact>]
    member _.PackedShippingNupkgsContainZeroHarnessEntries() =
        use temp = new TempDirectory()
        let root = repositoryRoot ()

        for project in [ "src/FunnySharp/FunnySharp.csproj"; "src/FunnySharp.AspNetCore/FunnySharp.AspNetCore.csproj" ] do
            let result =
                runCaptureBounded
                    (Some root)
                    (InheritWith [])
                    (TimeSpan.FromSeconds 180.0)
                    "dotnet"
                    [ "pack"; project; "-c"; "Release"; "--no-restore"; "-o"; temp.Path ]

            Assert.True(result.ExitCode = 0, sprintf "dotnet pack %s failed: %s\n%s" project result.Stdout result.Stderr)

        let packages = Directory.GetFiles(temp.Path, "*.nupkg")
        Assert.True(packages.Length >= 2, sprintf "expected at least 2 packed .nupkg files, found %d" packages.Length)

        for package in packages do
            let leaked = CompatibilitySpec.harnessEntriesInPackage package
            Assert.True(leaked.IsEmpty, sprintf "package '%s' leaked harness entries: %s" (Path.GetFileName package) (String.concat ", " leaked))

type LockfileHygieneTests() =
    [<Fact>]
    member _.CleanLockfilePasses() =
        let findings = LockfileHygiene.scanText "packages.lock.json" "{\"version\": 1, \"dependencies\": {}}"
        Assert.Empty findings

    [<Fact>]
    member _.CorporateFeedAndSha1IntegrityFailClosed() =
        let dirty =
            String.concat
                "\n"
                [ "source = \"https://packagefeedproxy.microsoft.io/pypi/simple/\""
                  "url = \"https://ms-feed.pkgs.visualstudio.com/abc\""
                  "\"integrity\": \"sha1-abcdefghijklmnop==\"" ]

        let findings = LockfileHygiene.scanText "packages.lock.json" dirty
        Assert.Equal(4, findings.Length)

    [<Fact>]
    member _.RepositoryLockfilesAreClean() =
        match LockfileHygiene.checkRepository (repositoryRoot ()) with
        | Error message -> Assert.Fail message
        | Ok(count, findings) ->
            Assert.True(count > 0, "expected at least one lockfile")
            Assert.Equal<string list>([], findings |> List.map (fun f -> f.Format()))

type SecretsScanTests() =
    [<Fact>]
    member _.MissingConfigFailsClosed() =
        use temp = new TempDirectory()

        match Secrets.runScan temp.Path Map.empty (fun _ -> Some "gitleaks") (fun _ _ _ -> failwith "must not execute") with
        | Secrets.Fail(detail, _) -> Assert.Contains(".gitleaks.toml", detail)
        | other -> Assert.Fail(sprintf "expected Fail when config missing, got %A" other)

    [<Fact>]
    member _.MissingGitleaksSkipsLocallyAndFailsInCi() =
        use temp = new TempDirectory()
        File.WriteAllText(Path.Combine(temp.Path, Secrets.ConfigFileName), "[extend]\nuseDefault = true\n")

        match Secrets.runScan temp.Path Map.empty (fun _ -> None) (fun _ _ _ -> failwith "must not execute") with
        | Secrets.Skip reason -> Assert.Contains("gitleaks", reason)
        | other -> Assert.Fail(sprintf "expected Skip locally, got %A" other)

        match Secrets.runScan temp.Path (Map.ofList [ "CI", "true" ]) (fun _ -> None) (fun _ _ _ -> failwith "must not execute") with
        | Secrets.Fail(detail, _) -> Assert.Contains("CI=true", detail)
        | other -> Assert.Fail(sprintf "expected Fail under CI=true, got %A" other)

    [<Fact>]
    member _.CommittedGitleaksConfigExistsAtRepositoryRoot() =
        Assert.True(File.Exists(Path.Combine(repositoryRoot (), Secrets.ConfigFileName)))
