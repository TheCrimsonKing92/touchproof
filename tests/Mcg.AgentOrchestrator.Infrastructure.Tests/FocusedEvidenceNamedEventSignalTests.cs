using System.Runtime.InteropServices;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class FocusedEvidenceNamedEventSignalTests : GoalAcceptanceVerifierTestBase
{
    private const string ProbeProject = "Mcg.AgentOrchestrator.NativeArgumentProbe";
    private const string ProbeExe = ProbeProject + ".exe";

    // The event, probe output and build storage are owned by this invocation.
    [Fact]
    public async Task LocalFallback_LowApphostInstalledAfterPreparation_SignalsNamedEvent()
    {
        AcceptanceGateIntegrityTestSupport.RequireWindows();
        using var integrity = new AcceptanceGateIntegrityTestSupport();
        await integrity.AssertMediumHostAsync();
        var root = CreateManifestWorkspace("""{"version":1,"checks":[],"forbiddenChangedPathGlobs":[]}""");
        var goalId = new GoalId(Guid.NewGuid().ToString("N"));
        var eventName = "Local\\mcg-focused-evidence-ready-" + Guid.NewGuid().ToString("N");
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, eventName);
        var probe = string.Empty;
        try
        {
            var testSources = Directory.CreateDirectory(
                Path.Combine(root, "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests"));
            File.WriteAllText(Path.Combine(testSources.FullName, "SelectionProbeTests.cs"),
                "public sealed class SelectionProbeTests { [Xunit.Fact] public void Executed() { } }");

            var options = new GoalAcceptanceVerifierTestOverrides
            {
                BuildStorageRootForTests = new DotnetBuildStorageRoot(Path.Combine(integrity.Root, "build-storage")),
                RemoteLaneExecutorConfigurationPathForTests = Path.Combine(root, "no-remote-executors.json"),
            };
            var verifier = new GoalAcceptanceVerifier(options, async (args, worktree, token) =>
            {
                if (args.Length > 1 && args[0] == "dotnet" &&
                    Path.GetFileName(args[1]) == "Mcg.AgentOrchestrator.Infrastructure.Tests.dll")
                {
                    Assert.NotEmpty(probe);
                    var child = await RunProbeAsync(probe, worktree, eventName, token);
                    Assert.False(child.TimedOut, "The probe did not exit after opening the ready event.");
                    Assert.True(child.ExitCode == 0, child.Stderr);
                    Assert.True(ready.WaitOne(TimeSpan.FromSeconds(10)), "The child did not signal the ready event.");
                    var resultsIndex = Array.IndexOf(args, "--results-directory");
                    var trxIndex = Array.IndexOf(args, "--report-trx-filename");
                    Assert.InRange(resultsIndex, 0, args.Length - 2);
                    Assert.InRange(trxIndex, 0, args.Length - 2);
                    var resultsDirectory = Directory.CreateDirectory(args[resultsIndex + 1]);
                    SoloAttributedFailureRouteFixture.WriteTrx(
                        Path.Combine(resultsDirectory.FullName, args[trxIndex + 1]),
                        passed: true, "SelectionProbeTests.Executed");
                    return child;
                }

                Assert.Equal("build", args[1]);
                var artifactsIndex = Array.IndexOf(args, "--artifacts-path");
                Assert.True(artifactsIndex >= 0);
                var artifacts = args[artifactsIndex + 1];
                Assert.True(integrity.Labels.Query(artifacts).Medium);
                probe = InstallLowProbe(artifacts, integrity.Labels);

                var control = await RunProbeAsync(probe, worktree, eventName, token);
                Assert.False(control.TimedOut, "The Low probe did not exit after attempting to open the ready event.");
                Assert.Equal(1, control.ExitCode);
                Assert.Contains(nameof(UnauthorizedAccessException), control.Stderr);
                Assert.Contains(eventName, control.Stderr);
                Assert.False(ready.WaitOne(0));
                return new GoalAcceptanceVerifier.CommandResult(0, "Build succeeded.");
            });

            var result = await verifier.RunFocusedEvidenceAsync(
                root, goalId, "Infrastructure.Tests: SelectionProbeTests",
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(result.Passed, result.Summary);
            Assert.NotEmpty(probe);
            Assert.True(ready.WaitOne(0), "The focused evidence launch did not signal the ready event.");
        }
        finally
        {
            DeleteDirectoryWithRetry(root);
        }
    }

    private static string InstallLowProbe(string artifacts, IcaclsIntegrityLabeler labels)
    {
        string[] closure = [ProbeExe, ProbeProject + ".dll", ProbeProject + ".deps.json", ProbeProject + ".runtimeconfig.json"];
        var source = FixtureProbeLocator.FindDirectory(typeof(FocusedEvidenceNamedEventSignalTests), ProbeProject, closure);
        Assert.NotNull(source);
        var target = Directory.CreateDirectory(Path.Combine(artifacts, "bin", ProbeProject, "debug")).FullName;
        Assert.True(labels.SetIntegrity(target, "(OI)(CI)L", recursive: false));
        foreach (var file in closure)
            File.Copy(Path.Combine(source, file), Path.Combine(target, file));
        var probe = Path.Combine(target, ProbeExe);
        Assert.True(labels.Query(probe).Low);
        return probe;
    }

    private static Task<GoalAcceptanceVerifier.CommandResult> RunProbeAsync(
        string probe, string worktree, string eventName, CancellationToken token)
    {
        var runtimeRoot = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        var architecture = RuntimeInformation.ProcessArchitecture.ToString().ToUpperInvariant();
        return AcceptanceProcessTestContext.RunManifestCommandAsync(
            [probe], worktree, TimeSpan.FromSeconds(60),
            new Dictionary<string, string?>
            {
                ["DOTNET_ROOT"] = runtimeRoot,
                [$"DOTNET_ROOT_{architecture}"] = runtimeRoot,
                ["NATIVE_ARGUMENT_PROBE_READY"] = eventName,
            },
            resolveBareCommand: false, token);
    }
}
