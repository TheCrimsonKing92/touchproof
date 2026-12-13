using System.Diagnostics;
using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;
using static WorkerBuildNoBuildTestSupport;

[Xunit.Collection(TestCollections.ProcessSpawning)]
[Xunit.Trait("Isolation", "ProcessSpawningSerialized")]
public sealed class MtpTestRunnerScriptTestsWorkerBuildNoBuildBridge : IClassFixture<WorkerBuildBridgeSharedScopeToolCache>
{
    private readonly Xunit.ITestOutputHelper _output;
    private readonly WorkerBuildBridgeSharedScopeToolCache _scopeToolCache;

    public MtpTestRunnerScriptTestsWorkerBuildNoBuildBridge(
        Xunit.ITestOutputHelper output, WorkerBuildBridgeSharedScopeToolCache scopeToolCache)
    {
        _output = output;
        _scopeToolCache = scopeToolCache;
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public void RealHelpersReuseWorkerBuildWithoutCompilation(bool fallbackSlot)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new RealBridgeFixture(_output, sharedScopeToolCache: _scopeToolCache);
        // Obtain the repair command from the real no-build failure and execute it verbatim.
        var missing = fixture.Test("rejected-no-build");
        AssertRejected(missing);
        var repair = Assert.Single(missing.Stdout.Split('\n').Where(line => line.StartsWith("Sanctioned build: ", StringComparison.Ordinal)));
        var repairScript = Path.Combine(fixture.Root, "repair.ps1");
        File.WriteAllText(repairScript, repair["Sanctioned build: ".Length..] + "\nexit $LASTEXITCODE\n");

        var lockPath = Path.Combine(fixture.IsolatedRoot, "build-slots", "build-2.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        using var slot = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        if (fallbackSlot) slot.Lock(0, 1);
        TestChildProcessCapture.Result build;
        try { build = fixture.Repair(repairScript); }
        finally { if (fallbackSlot) slot.Unlock(0, 1); }
        Assert.True(build.ExitCode == 0, build.Stdout + build.Stderr);
        Assert.True(build.Stdout.Contains("PASS build:", StringComparison.Ordinal), build.Stdout + build.Stderr);
        Assert.True(WorkerBuildReceipt.Evaluate(fixture.ReceiptPath, fixture.Root).Matches,
            "The additive receipt must remain usable by dispatch without a worker start.");
        using var receipt = JsonDocument.Parse(File.ReadAllText(fixture.ReceiptPath));
        var artifacts = receipt.RootElement.GetProperty("artifactsPath").GetString()!;
        Assert.EndsWith(fallbackSlot ? "artifacts-build-0" : "artifacts", artifacts, StringComparison.Ordinal);
        var logs = Directory.GetFiles(artifacts, "*.log", SearchOption.AllDirectories);
        Assert.NotEmpty(logs);
        var logHashes = logs.ToDictionary(path => path, Sha256);

        var first = fixture.Test("first-canary-test");
        var second = fixture.Test("second-canary-test");
        var firstSummary = AssertRealPass(first);
        var secondSummary = AssertRealPass(second);
        Assert.NotEqual(firstSummary.GetProperty("resultsDirectory").GetString(), secondSummary.GetProperty("resultsDirectory").GetString());
        Assert.NotEqual(firstSummary.GetProperty("retainedEvidenceDirectory").GetString(), secondSummary.GetProperty("retainedEvidenceDirectory").GetString());
        foreach (var summary in new[] { firstSummary, secondSummary })
        {
            var directory = summary.GetProperty("resultsDirectory").GetString()!;
            var retained = summary.GetProperty("retainedEvidenceDirectory").GetString()!;
            Assert.All(summary.GetProperty("trxPaths").EnumerateArray(), trx => Assert.True(File.Exists(Path.Combine(retained, Path.GetFileName(trx.GetString()!)))));
            var evidencePath = Path.Combine(retained, "run-identity.json");
            using var evidence = JsonDocument.Parse(File.ReadAllText(evidencePath));
            var selection = Assert.Single(evidence.RootElement.GetProperty("selections").EnumerateArray());
            Assert.All(evidence.RootElement.GetProperty("trx").EnumerateArray(), trx => Assert.True(trx.GetProperty("total").GetInt32() > 0));
            var assembly = selection.GetProperty("launchedAssembly").GetString()!;
            Assert.StartsWith(directory + Path.DirectorySeparatorChar, assembly, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith(".dll", assembly, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(artifacts + Path.DirectorySeparatorChar, selection.GetProperty("selectedDirectory").GetString(), StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(logs.Order(), Directory.GetFiles(artifacts, "*.log", SearchOption.AllDirectories).Order());
        foreach (var pair in logHashes) Assert.Equal(pair.Value, Sha256(pair.Key));
        fixture.VerifyHostUnchanged();
    }

    [Xunit.Fact]
    public void InvalidScopeSourceRejectsBootstrap() => AssertBootstrapRejected(invalidSource: true);

    [Xunit.Fact]
    public void MissingCandidateDependencyRejectsBootstrap() => AssertBootstrapRejected(invalidSource: false);

    private void AssertBootstrapRejected(bool invalidSource)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new RealBridgeFixture(_output, invalidSource: invalidSource, omitDependency: !invalidSource);
        var missing = fixture.Test("rejected-no-build");
        AssertRejected(missing);
        var repair = Assert.Single(missing.Stdout.Split('\n').Where(line => line.StartsWith("Sanctioned build: ", StringComparison.Ordinal)));
        var script = Path.Combine(fixture.Root, "repair.ps1");
        File.WriteAllText(script, repair["Sanctioned build: ".Length..] + "\nexit $LASTEXITCODE\n");
        var result = fixture.Repair(script, expectSuccess: false);
        Assert.NotEqual(0, result.ExitCode);
        using var receipt = JsonDocument.Parse(File.ReadAllText(fixture.ReceiptPath));
        Assert.Equal("failure", receipt.RootElement.GetProperty("buildOutcome").GetString());
        var evaluation = WorkerBuildReceipt.Evaluate(fixture.ReceiptPath, fixture.Root);
        Assert.False(evaluation.Matches, "Rejected bootstrap must not publish a successful receipt.");
        Assert.Equal("build-failed", evaluation.Reason);
        var log = fixture.BootstrapLog();
        // These prove a compiler rejection, rather than a slot/capacity/launcher failure.
        Assert.Contains(invalidSource ? "error CS1029" : "error CS0103", log, StringComparison.Ordinal);
        Assert.Contains(invalidSource ? "BRIDGE_INVALID_SCOPE_SOURCE" : "WorkerBuildProjectScope", log, StringComparison.Ordinal);
        fixture.VerifyHostUnchanged();
    }

    private static JsonElement AssertRealPass(TestChildProcessCapture.Result result)
    {
        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        Assert.Contains("NO-BUILD BUILD RECEIPT SELECTED - sanctioned worker output", result.Stdout, StringComparison.Ordinal);
        var summary = Summary(result);
        Assert.NotEmpty(summary.GetProperty("executedTestNames").EnumerateArray());
        Assert.NotEmpty(summary.GetProperty("trxPaths").EnumerateArray());
        return summary;
    }

    private sealed class RealBridgeFixture : IDisposable
    {
        private const string ScopeToolLinePrefix = "scope-tool: ";
        private readonly string _parent;
        private readonly string _resultsRoot;
        private readonly WorkerBuildBridgeCandidateBindings _bindings;
        private readonly Xunit.ITestOutputHelper _output;
        private readonly WorkerBuildBridgeSharedScopeToolCache? _sharedScopeToolCache;
        public string Root { get; }
        public string IsolatedRoot { get; }
        public string ReceiptPath => Path.Combine(IsolatedRoot, "goals", "manual", "artifacts", "worker-build-receipt.json");

        public RealBridgeFixture(Xunit.ITestOutputHelper output, bool invalidSource = false, bool omitDependency = false,
            WorkerBuildBridgeSharedScopeToolCache? sharedScopeToolCache = null)
        {
            var timing = Stopwatch.StartNew();
            _output = output;
            _sharedScopeToolCache = sharedScopeToolCache;
            // A private Git repo outside the goal worktree makes 'manual' slot choice explicit.
            _parent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp", "mcg-bridge-" + Guid.NewGuid().ToString("N"));
            var localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (string.IsNullOrWhiteSpace(localAppData))
                localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            // Use the same required Low results boundary as the real managed helper.
            _resultsRoot = Path.Combine(localAppData, "Temp", "Low", "mcg-tests", "bridge-" + Guid.NewGuid().ToString("N"));
            Root = Path.Combine(_parent, "repo");
            IsolatedRoot = Path.Combine(_parent, "outputs");
            Directory.CreateDirectory(Path.Combine(Root, "scripts"));
            Directory.CreateDirectory(Path.Combine(Root, Path.GetDirectoryName(Project)!));
            Directory.CreateDirectory(Path.Combine(Root, "config"));
            var candidate = MtpTestRunnerScriptTests.RepositoryRoot();
            _bindings = new WorkerBuildBridgeCandidateBindings(candidate);
            foreach (var file in new[] { "Invoke-WorkerBuildCheck.ps1", "WorkerBuildScopeToolCache.ps1", "WorkerBuildReceipt.psm1", "MtpTestRunner.psm1", "Invoke-TestSummary.ps1" })
                File.Copy(Path.Combine(candidate, "scripts", file), Path.Combine(Root, "scripts", file));
            WorkerBuildAnalyzerPropertiesTests.CopyAnalyzerArgumentSource(candidate, Root);
            var omitted = omitDependency ? typeof(WorkerBuildProjectScope).Assembly.GetName().Name : null;
            _bindings.WriteFixture(Root, omitted, invalidSource);
            var manager = "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/DotnetBuildEnvironmentManager.cs";
            Directory.CreateDirectory(Path.Combine(Root, Path.GetDirectoryName(manager)!));
            File.Copy(Path.Combine(candidate, manager), Path.Combine(Root, manager));
            File.WriteAllText(Path.Combine(Root, Project), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject><OutputType>Exe</OutputType><UseMicrosoftTestingPlatformRunner>true</UseMicrosoftTestingPlatformRunner></PropertyGroup>
                  <ItemGroup><PackageReference Include="xunit.v3.mtp-v2" Version="3.2.2" /><PackageReference Include="Microsoft.Testing.Extensions.TrxReport" Version="2.3.2" /></ItemGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(Root, Path.GetDirectoryName(Project)!, "BridgeCanary.cs"), "public class BridgeCanary { [Xunit.Fact] public void Executes() { Xunit.Assert.True(true); } }");
            File.WriteAllText(Path.Combine(Root, ".gitignore"), "**/bin/\n**/obj/\nrepair.ps1\n");
            File.WriteAllText(Path.Combine(Root, "config", "acceptance-manifest.json"), JsonSerializer.Serialize(new
            {
                engine = new
                {
                    infrastructureTestLanes = Array.Empty<object>(),
                    localTestPartitions = Array.Empty<object>(),
                    mtpInvocations = new[] { new
                    {
                        project = Project, executablePathTemplate = "bin/{projectName}/{configuration}/{projectName}{executableExtension}",
                        firewallExecutablePathTemplate = "bin/{projectName}/{configuration}/{projectName}.exe",
                        arguments = new[] { "{executable}", "--no-ansi", "--progress", "off", "--results-directory", "{resultsDirectory}", "--report-trx", "--report-trx-filename", "{trxFileName}" }
                    } }
                }
            }));
            InitializeGit(Root);
            ReportPhase("fixture-setup", timing);
        }

        public TestChildProcessCapture.Result Repair(string script, bool expectSuccess = true)
        {
            if (_sharedScopeToolCache is null)
                return RunRepair(script, expectSuccess, publishedBefore: null);

            // Keep the cache snapshot, bootstrap and file assertions together for the shared consumers.
            lock (_sharedScopeToolCache.RepairLock)
            {
                var publishedBefore = _sharedScopeToolCache.PublishedEntries().SingleOrDefault();
                return RunRepair(script, expectSuccess, publishedBefore);
            }
        }

        private TestChildProcessCapture.Result RunRepair(string script, bool expectSuccess, string? publishedBefore)
        {
            var timing = Stopwatch.StartNew();
            WorkerBuildBridgeBootstrapCapture? observation = null;
            try
            {
                var start = ShellStart("-File", script);
                Process? child = null;
                // Establish stream drains and bounded ownership before observer setup can fail.
                using var capture = TestChildProcessCapture.Start(start, start: info => child = Process.Start(info));
                observation = new WorkerBuildBridgeBootstrapCapture(Root, child!, _bindings);
                var result = capture.Complete(TimeSpan.FromMinutes(2));
                ReportPhase("repair", timing);
                var lines = result.Stdout.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
                var scopeToolLines = lines.Where(line => line.StartsWith(ScopeToolLinePrefix, StringComparison.Ordinal)).ToArray();
                foreach (var line in scopeToolLines)
                    _output.WriteLine(line);
                foreach (var line in lines.Where(line => line.StartsWith("PASS build:", StringComparison.Ordinal) ||
                                                         line.StartsWith("FAIL build:", StringComparison.Ordinal)))
                    _output.WriteLine(line);

                if (expectSuccess && result.ExitCode == 0)
                {
                    if (_sharedScopeToolCache is not null)
                        _sharedScopeToolCache.VerifyRepair(publishedBefore, Assert.Single(scopeToolLines), BootstrapLogs(), _bindings);
                    if (publishedBefore is null)
                        observation.Verify();
                }
                return result;
            }
            finally
            {
                try { _bindings.VerifyHostUnchanged(); }
                finally
                {
                    if (observation is not null)
                    {
                        _output.WriteLine("BRIDGE_BOOTSTRAP_IDENTITY " + observation.Evidence());
                        observation.Dispose();
                    }
                    foreach (var log in BootstrapLogs())
                        _output.WriteLine("BRIDGE_BOOTSTRAP_LOG " + log + "\n" + File.ReadAllText(log));
                }
            }
        }

        private string[] BootstrapLogs() => Directory.Exists(IsolatedRoot)
            ? Directory.GetFiles(IsolatedRoot, "scope-bootstrap.txt", SearchOption.AllDirectories)
            : [];

        public string BootstrapLog() => File.ReadAllText(Assert.Single(BootstrapLogs()));
        public void VerifyHostUnchanged() => _bindings.VerifyHostUnchanged();

        private ProcessStartInfo ShellStart(params string[] args)
        {
            var start = StartInfo(Root, WorkerShell.Executable, ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", .. args]);
            start.Environment["MCG_DOTNET_ISOLATED_ROOT"] = IsolatedRoot;
            start.Environment["MCG_WORKER_BUILD_SCOPE_TOOL_CACHE"] = _sharedScopeToolCache?.Root ?? Path.Combine(_parent, "scope-cache");
            return start;
        }

        public TestChildProcessCapture.Result Test(string phase)
        {
            var timing = Stopwatch.StartNew();
            var start = ShellStart("-File", Path.Combine(Root, "scripts", "Invoke-TestSummary.ps1"),
                "-Target", Project, "-NoBuild", "-Filter", "FullyQualifiedName~BridgeCanary", "-ResultsRoot", _resultsRoot);
            // The fixture runner supplies its own fault-dialog startup hook to the canary.
            start.Environment.Remove("DOTNET_STARTUP_HOOKS");
            // Hang-only guard names process termination, never a performance verdict.
            var result = TestChildProcessCapture.Run(start, hangBound: TimeSpan.FromMinutes(2));
            ReportPhase(phase, timing);
            return result;
        }

        private void ReportPhase(string phase, Stopwatch timing) =>
            _output.WriteLine($"BRIDGE_PHASE {phase} ms={timing.ElapsedMilliseconds}");

        public void Dispose() => ScriptSandboxCleanup.DeleteOrThrow([_parent, _resultsRoot]);
    }
}
