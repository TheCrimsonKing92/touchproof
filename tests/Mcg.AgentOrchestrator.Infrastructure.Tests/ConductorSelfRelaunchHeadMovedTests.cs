using Mcg.AgentOrchestrator.App.Orchestration;

// The Git repository, build store, run cache and probe observations are owned by each test.
public sealed class ConductorSelfRelaunchHeadMovedTests
{
    [Fact]
    public void PrepareSuccessor_HeadMoves_RestagesAndChecksTheNewHead()
    {
        using var fixture = new StagingFixture();
        var options = fixture.CreateOptions(headMoves: 1);
        var initialHead = fixture.Git("rev-parse", "HEAD");

        var successor = fixture.Prepare(options);
        using var lease = successor.RunDirectoryLease;

        var newHead = fixture.Git("rev-parse", "HEAD");
        Assert.NotEqual(initialHead, newHead);
        Assert.Equal(initialHead, fixture.Git("rev-parse", "HEAD^"));
        Assert.Equal(newHead, successor.RepositoryHead);
        Assert.Equal(newHead, successor.StagedSourceCommit);
        Assert.Equal(newHead, File.ReadAllText(Path.Combine(successor.RunDirectory, "build-head.txt")));
        Assert.Equal(new[] { newHead, newHead }, fixture.HeadsAtMarkerWrite);
        Assert.Equal(new[] { initialHead, newHead }, fixture.BuildHeads);
        Assert.Equal(newHead, Assert.Single(fixture.BeforeCheckHeads));
        Assert.Equal(newHead, Assert.Single(fixture.ProbeHeads));
        Assert.False(Directory.Exists(Path.GetDirectoryName(options.AppDllPath)));
    }

    [Fact]
    public void PrepareSuccessor_HeadKeepsMoving_ReportsAttemptCountAndLastTwoHeads()
    {
        using var fixture = new StagingFixture();
        const int expectedAttempts = 3;
        var options = fixture.CreateOptions(headMoves: expectedAttempts + 1, writeStaleMarker: true);
        var initialHead = fixture.Git("rev-parse", "HEAD");

        var failure = Assert.Throws<ConductorSelfRelaunchPreparationException>(() => fixture.Prepare(options));

        var observedHeads = fixture.HeadsAtMarkerWrite;
        Assert.Equal(expectedAttempts, observedHeads.Length);
        Assert.Equal(expectedAttempts, observedHeads.Distinct().Count());
        Assert.Equal(observedHeads[^2], fixture.Git("rev-parse", "HEAD^"));
        Assert.Equal(observedHeads[^1], fixture.Git("rev-parse", "HEAD"));
        Assert.Equal(observedHeads.SkipLast(1).Prepend(initialHead), fixture.BuildHeads);
        Assert.Equal("stage", failure.Phase);
        Assert.Equal(
            $"Repository HEAD kept moving during successor staging after {expectedAttempts} attempts. Last heads: {observedHeads[^2]} -> {observedHeads[^1]}.",
            failure.Message);
        Assert.Empty(fixture.BeforeCheckHeads);
        Assert.Empty(fixture.ProbeHeads);
        Assert.False(Directory.Exists(Path.GetDirectoryName(options.AppDllPath)));
    }

    [Fact]
    public void PrepareSuccessor_StableHeadWithMarkerMismatch_FailsWithoutRestaging()
    {
        using var fixture = new StagingFixture();
        var options = fixture.CreateOptions(headMoves: 0, writeStaleMarker: true);
        var head = fixture.Git("rev-parse", "HEAD");
        var staleHead = fixture.Git("rev-parse", "HEAD^");

        var failure = Assert.Throws<ConductorSelfRelaunchPreparationException>(() => fixture.Prepare(options));

        Assert.Equal("stage", failure.Phase);
        Assert.Equal($"Staged source commit {staleHead} did not match repository HEAD {head}.", failure.Message);
        Assert.Equal(head, fixture.Git("rev-parse", "HEAD"));
        Assert.Equal(head, Assert.Single(fixture.HeadsAtMarkerWrite));
        Assert.Equal(head, Assert.Single(fixture.BuildHeads));
        Assert.Empty(fixture.BeforeCheckHeads);
        Assert.Empty(fixture.ProbeHeads);
        Assert.False(Directory.Exists(Path.GetDirectoryName(options.AppDllPath)));
    }

    private sealed class StagingFixture : IDisposable
    {
        private string Root { get; } = Directory.CreateTempSubdirectory("relaunch-head-moved-").FullName;
        private string Repository => Path.Combine(Root, "repo");

        internal List<string> BuildHeads { get; } = [];
        internal List<string> BeforeCheckHeads { get; } = [];
        internal List<string> ProbeHeads { get; } = [];
        internal string[] HeadsAtMarkerWrite => File.ReadAllLines(Path.Combine(Root, "head-observations.txt"));

        internal ConductorSuccessorStagingOptions CreateOptions(int headMoves, bool writeStaleMarker = false)
        {
            Directory.CreateDirectory(Repository);
            Git("init", "-b", "main");
            Git("config", "user.email", "tests@example.invalid");
            Git("config", "user.name", "Tests");
            Git("config", "core.hooksPath", Path.Combine(Root, "git-hooks"));
            Git("commit", "--allow-empty", "--no-gpg-sign", "-m", "Prior HEAD");
            Git("commit", "--allow-empty", "--no-gpg-sign", "-m", "Initial HEAD");

            var marker = Path.Combine(Root, "write-marker.ps1");
            var markerValue = writeStaleMarker ? $"'{Git("rev-parse", "HEAD^")}'" : "$head";
            File.WriteAllText(marker, $$"""
                param([string]$Repository, [string]$Marker)
                $ErrorActionPreference = 'Stop'
                $observations = Join-Path $PSScriptRoot 'head-observations.txt'
                $attempts = 0
                if ([IO.File]::Exists($observations)) {
                    $attempts = [IO.File]::ReadAllLines($observations).Length
                }
                if ($attempts -lt {{headMoves}}) {
                    & git -C $Repository commit --allow-empty --no-gpg-sign --quiet -m "Move HEAD during staging attempt $($attempts + 1)"
                    if ($LASTEXITCODE -ne 0) { throw "Cannot move test HEAD (git exit $LASTEXITCODE)." }
                }
                $head = & git -C $Repository rev-parse HEAD
                if ($LASTEXITCODE -ne 0) { throw "Cannot resolve test HEAD (git exit $LASTEXITCODE)." }
                [IO.File]::AppendAllText($observations, $head + [Environment]::NewLine)
                [IO.File]::WriteAllText($Marker, {{markerValue}})
                """);

            var source = InfrastructureTestSupport.FindRepositoryRoot();
            var isolatedTemp = Directory.CreateDirectory(Path.Combine(Root, "temp")).FullName;
            var resolver = Path.Combine(Root, "resolve-test-run-dir.ps1");
            static string Quote(string value) => value.Replace("'", "''", StringComparison.Ordinal);
            File.WriteAllText(resolver, $"""
                param([string]$Dll)
                $ErrorActionPreference = 'Stop'
                $env:TEMP = '{Quote(isolatedTemp)}'
                $env:TMP = '{Quote(isolatedTemp)}'
                & '{Quote(Path.Combine(source, "scripts", "resolve-run-dir.ps1"))}' -Dll $Dll
                """);

            var store = new LandingAppBuildStore(Path.Combine(Root, "store"), build: (request, _) =>
            {
                var head = Git("rev-parse", "HEAD");
                BuildHeads.Add(head);
                ConductorSelfRelaunchSharedAppPayload.CreatePrivateCopy(request.OutputDirectory);
                File.WriteAllText(Path.Combine(request.OutputDirectory, "build-head.txt"), head);
                return new(0, "", "");
            });

            return new ConductorSuccessorStagingOptions(
                RepositoryRoot: Repository,
                AppProjectPath: Path.Combine(Repository, "App.csproj"),
                AppDllPath: Path.Combine(Root, "build-output", LandingAppBuildStore.AppDllName),
                UpdateHeadMarkerScriptPath: marker,
                ResolveRunDirectoryScriptPath: resolver,
                StateStorePath: Path.Combine(Root, "state.db"),
                AgentCatalogPath: Path.Combine(Root, "agents.json"),
                WorkerProfilePath: Path.Combine(Root, "workers.json"),
                ModelFunctionCatalogPath: Path.Combine(Root, "model-functions.json"),
                DotnetPath: "dotnet-fixture",
                PowerShellPath: "powershell",
                SelfCheckTimeout: TimeSpan.FromSeconds(30))
            {
                LandingAppBuildStore = store,
                RequiredCheckoutBranch = "main"
            };
        }

        internal ConductorPreparedSuccessor Prepare(ConductorSuccessorStagingOptions options) =>
            ConductorSelfRelaunch.PrepareSuccessor(
                options,
                beforeSelfCheck: (_, head, _) => BeforeCheckHeads.Add(head),
                probeRunner: (arguments, _, _, _) =>
                {
                    var head = arguments[4];
                    ProbeHeads.Add(head);
                    return new(0, $"LOOP_START gitHead={head} runDir={Path.GetDirectoryName(arguments[0])}", "", false);
                });

        internal string Git(params string[] arguments)
        {
            var result = InfrastructureTestSupport.RunGitProbe(Repository, ["-C", Repository, .. arguments]);
            InfrastructureTestSupport.RequireCompleteGitOutput(result);
            Assert.True(result.Succeeded, $"git probe failed: {result}");
            return result.StandardOutput.Trim();
        }

        public void Dispose() => ScriptSandboxCleanup.DeleteDirectoryTree(Root);
    }
}
