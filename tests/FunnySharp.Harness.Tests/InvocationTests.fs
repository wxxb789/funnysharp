module FunnySharp.Harness.Tests.InvocationTests

// End-to-end invocation & contract proofs for root build.fsx, Repo canonicalization,
// packaging exclusion (.nupkg), lockfile hygiene, and gitleaks secret scanning.

open System
open System.Diagnostics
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
                  "url = \"https://contoso.visualstudio.com/DefaultCollection/_packaging/feed/nuget/v3/index.json\""
                  "url = \"https://pkgs.dev.azure.com/org/_packaging/feed/nuget/v3/index.json\""
                  "url = \"https://artifacts.dev.azure.com/org/feed\""
                  "url = \"https://dev.azure.com/org/proj/_packaging/feed/nuget/v3/index.json\""
                  "url = \"https://internal.microsoft.io/feed\""
                  "<add key=\"ms-feed\" value=\"https://example.invalid/nuget/v3/index.json\" />"
                  "\"integrity\": \"sha1-abcdefghijklmnop==\"" ]

        let findings = LockfileHygiene.scanText "packages.lock.json" dirty
        Assert.True(findings.Length >= 9, sprintf "expected findings across all corporate hosts + ms-feed + sha1, got %d" findings.Length)
        Assert.Contains(findings, fun f -> f.Match.Contains("visualstudio.com"))
        Assert.Contains(findings, fun f -> f.Match.Contains("pkgs.dev.azure.com"))
        Assert.Contains(findings, fun f -> f.Match.Contains("artifacts.dev.azure.com"))
        Assert.Contains(findings, fun f -> f.Match.Contains("dev.azure.com"))
        Assert.Contains(findings, fun f -> f.Match.Contains("packagefeedproxy"))
        Assert.Contains(findings, fun f -> f.Match.Contains("ms-feed"))
        Assert.Contains(findings, fun f -> f.Match.Contains("microsoft.io"))
        Assert.Contains(findings, fun f -> f.Match.Contains("sha1-"))

    [<Fact>]
    member _.NuGetConfigAndBunLockFixturesFailClosedOnCorporateFeeds() =
        Assert.True(LockfileHygiene.isLockfilePath "NuGet.config")
        Assert.True(LockfileHygiene.isLockfilePath "sub/NuGet.Config")
        Assert.True(LockfileHygiene.isLockfilePath "bun.lock")

        use temp = new TempDirectory()
        let git args = runCaptureBounded (Some temp.Path) (InheritWith []) (TimeSpan.FromSeconds 30.0) "git" args
        Assert.Equal(0, (git [ "init"; "-q" ]).ExitCode)
        File.WriteAllText(
            Path.Combine(temp.Path, "NuGet.config"),
            "<configuration><packageSources><add key=\"corp\" value=\"https://pkgs.dev.azure.com/org/_packaging/feed/nuget/v3/index.json\" /></packageSources></configuration>\n"
        )
        File.WriteAllText(
            Path.Combine(temp.Path, "bun.lock"),
            "\"integrity\": \"sha1-deadbeef12345678\"\n"
        )

        use stdout = new StringWriter()
        use stderr = new StringWriter()
        let code = LockfileHygiene.mainWith stdout stderr [ "--repository-root"; temp.Path ]
        Assert.Equal(1, code)
        let err = stderr.ToString()
        Assert.Contains("NuGet.config:1:", err)
        Assert.Contains("pkgs.dev.azure.com", err)
        Assert.Contains("bun.lock:1:", err)
        Assert.Contains("sha1-", err)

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

    [<Fact>]
    member _.StageWorkingTreeRejectsEscapingRelativePathsAndEmptyFileLists() =
        use temp = new TempDirectory()
        let stageDir = Path.Combine(temp.Path, "stage")

        match Secrets.stageWorkingTree temp.Path stageDir [ "../escape.txt" ] with
        | Error message -> Assert.Contains("escaping", message)
        | Ok count -> Assert.Fail(sprintf "expected rejection of traversal path, staged %d" count)

        match Secrets.stageWorkingTree temp.Path stageDir [ "missing-only.txt" ] with
        | Error message -> Assert.Contains("no tracked or non-ignored files", message)
        | Ok count -> Assert.Fail(sprintf "expected failure on 0 staged files, staged %d" count)

    [<Fact>]
    member _.StageWorkingTreeRejectsSymlinkEscapingRepositoryRoot() =
        use outside = new TempDirectory()
        use repo = new TempDirectory()
        let secretOutside = Path.Combine(outside.Path, "outside.txt")
        File.WriteAllText(secretOutside, "outside content\n")
        let linkPath = Path.Combine(repo.Path, "escape-link.txt")

        let createdLink =
            try
                File.CreateSymbolicLink(linkPath, secretOutside) |> ignore
                true
            with
            | :? UnauthorizedAccessException
            | :? IOException -> false

        if createdLink then
            let stageDir = Path.Combine(repo.Path, "stage")

            match Secrets.stageWorkingTree repo.Path stageDir [ "escape-link.txt" ] with
            | Error message -> Assert.Contains("escaping", message)
            | Ok count -> Assert.Fail(sprintf "expected symlink escape rejection, staged %d" count)

    [<Fact>]
    member _.RealStagingCatchesSyntheticSecretAndIgnoresGitignoredSecret() =
        let env = environmentMap ()

        match findExecutable "gitleaks" env with
        | None -> ()
        | Some _ ->
            use temp = new TempDirectory()
            let git args = runCaptureBounded (Some temp.Path) (InheritWith []) (TimeSpan.FromSeconds 30.0) "git" args
            Assert.Equal(0, (git [ "init"; "-q" ]).ExitCode)
            File.WriteAllText(Path.Combine(temp.Path, Secrets.ConfigFileName), "[extend]\nuseDefault = true\n")
            File.WriteAllText(Path.Combine(temp.Path, ".gitignore"), "ignored.txt\n")
            File.WriteAllText(Path.Combine(temp.Path, "clean.txt"), "hello world\n")
            // Construct a synthetic high-entropy GitHub PAT dynamically so this test file never triggers gitleaks.
            let syntheticSecret = "ghp_" + "A1b2C3d4E5f6G7h8I9j0K1l2M3n4O5p6Q7r8"
            File.WriteAllText(Path.Combine(temp.Path, "ignored.txt"), "token = " + syntheticSecret + "\n")
            Assert.Equal(0, (git [ "add"; ".gitleaks.toml"; ".gitignore"; "clean.txt" ]).ExitCode)

            let runReal cwd exe args =
                runCaptureBounded (Some cwd) (InheritWith []) (TimeSpan.FromSeconds 60.0) exe args

            // Ignored file contains a secret, but staged working tree omits it -> must PASS.
            match Secrets.runScan temp.Path env (findExecutable "gitleaks") runReal with
            | Secrets.Pass _ -> ()
            | other -> Assert.Fail(sprintf "expected Pass when secret is only in gitignored file, got %A" other)

            // Untracked non-ignored file contains a synthetic secret -> must FAIL closed and emit redacted finding.
            File.WriteAllText(Path.Combine(temp.Path, "leaked.txt"), "token = " + syntheticSecret + "\n")

            match Secrets.runScan temp.Path env (findExecutable "gitleaks") runReal with
            | Secrets.Fail(detail, lines) ->
                Assert.Contains("leak", detail)
                Assert.True(lines |> List.exists (fun l -> l.Contains("leaked.txt")), sprintf "expected leaked.txt in findings: %A" lines)
                Assert.False(lines |> List.exists (fun l -> l.Contains(syntheticSecret)), "secret value must never appear unredacted")
            | other -> Assert.Fail(sprintf "expected Fail on untracked synthetic secret, got %A" other)

type ProcGuardsTests() =
    [<Fact>]
    member _.TimeoutKillsProcessTreeAndReturnsTimeoutExitCode() =
        use temp = new TempDirectory()
        let pidFile = Path.Combine(temp.Path, "grandchild.pid")

        let exe, args =
            if OperatingSystem.IsWindows() then
                "powershell",
                [ "-NoProfile"
                  "-Command"
                  sprintf
                      "$p = Start-Process -FilePath powershell -ArgumentList '-NoProfile','-Command','Start-Sleep -Seconds 60' -PassThru -WindowStyle Hidden; Set-Content -Path '%s' -Value $p.Id; Start-Sleep -Seconds 60"
                      (pidFile.Replace("'", "''")) ]
            else
                "sh",
                [ "-c"
                  sprintf "sleep 60 & echo $! > '%s'; wait" (pidFile.Replace("'", "'\\''")) ]

        let result = runCaptureBounded (Some temp.Path) (InheritWith []) (TimeSpan.FromSeconds 2.0) exe args
        Assert.Equal(TimeoutExitCode, result.ExitCode)
        Assert.Contains("timed out", result.Stderr)

        if File.Exists pidFile then
            let mutable pid = 0

            if Int32.TryParse((File.ReadAllText pidFile).Trim(), &pid) && pid > 0 then
                // Give the OS a brief moment to reap the killed grandchild.
                let mutable alive = true
                let deadline = DateTime.UtcNow.AddSeconds 3.0

                while alive && DateTime.UtcNow < deadline do
                    try
                        use p = Process.GetProcessById pid
                        alive <- not p.HasExited
                    with _ ->
                        alive <- false

                    if alive then Threading.Thread.Sleep 50

                Assert.False(alive, sprintf "grandchild PID %d survived timeout tree-kill" pid)

    [<Fact>]
    member _.BoundedCaptureCapsRunawayOutputWithHeadTailElision() =
        use temp = new TempDirectory()
        let bigFile = Path.Combine(temp.Path, "big.txt")
        File.WriteAllText(bigFile, "HEAD" + String('x', 8000) + "TAIL\n")

        let exe, args =
            if OperatingSystem.IsWindows() then
                "cmd.exe", [ "/c"; "type"; bigFile ]
            else
                "cat", [ bigFile ]

        let result = runCaptureWithLimit None (InheritWith []) (TimeSpan.FromSeconds 15.0) 512 exe args
        Assert.Equal(0, result.ExitCode)
        Assert.Contains("HEAD", result.Stdout)
        Assert.Contains("TAIL", result.Stdout)
        Assert.Contains("elided", result.Stdout)
        Assert.True(result.Stdout.Length < 1024, sprintf "expected bounded stdout < 1024 chars, got %d" result.Stdout.Length)
    [<Fact>]
    member _.ToolingWorkflowProvisionsGitleaksViaLocalCompositeAction() =
        let workflow = File.ReadAllText(Path.Combine(repositoryRoot (), ".github", "workflows", "tooling.yml"))
        Assert.Contains("uses: ./.github/actions/install-gitleaks", workflow)
        let actionPath = Path.Combine(repositoryRoot (), ".github", "actions", "install-gitleaks", "action.yml")
        Assert.True(File.Exists actionPath, "missing .github/actions/install-gitleaks/action.yml")
        let actionText = File.ReadAllText actionPath
        Assert.Contains("sha256", actionText.ToLowerInvariant())
        Assert.Contains("/c/Windows/System32/tar.exe", actionText)
