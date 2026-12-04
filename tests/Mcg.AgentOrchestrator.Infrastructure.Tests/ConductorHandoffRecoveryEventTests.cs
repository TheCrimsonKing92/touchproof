using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: the log and lease are isolated under a unique temp root and the process host is scripted.
public sealed class ConductorHandoffRecoveryEventTests
{
    [Fact]
    public async Task SchemaUpgradeFailure_UsesSameRecoveryAsFleetAttentionAndSetupGate()
    {
        using var fixture = new Fixture();
        var failure = await fixture.RunHandoffAsync(failDuringUpgrade: true);

        Assert.Contains("phase=schema-upgrade reason=detached-workers stores=state-migrations:1->2 ",
            failure, StringComparison.Ordinal);
        Assert.EndsWith("detail=Exited child's relaunch log does not prove quiescence. recovery=" +
            HandoffRecoverySequence.Text + " stagingDisabled=true", failure, StringComparison.Ordinal);
        Assert.Contains("$env:MCG_ORCHESTRATOR_LAUNCHER_INTREE = '1'", failure, StringComparison.Ordinal);
        Assert.Contains("conductor stop --drain, wait for LOOP_DRAINED", failure, StringComparison.Ordinal);
        Assert.Contains(@"In the same shell, run .\mcg-orchestrator.cmd conductor setup --plan", failure,
            StringComparison.Ordinal);
        Assert.Contains(@"conductor setup, remove the drain file at the path printed by the stop command, and run .\mcg-orchestrator.cmd conductor start --clear-stop", failure,
            StringComparison.Ordinal);

        var workspace = fixture.Workspace;
        Directory.CreateDirectory(workspace.LogDirectory);
        File.WriteAllLines(workspace.ConductEventsLogPath,
            [JsonSerializer.Serialize(new
            {
                timestamp = DateTimeOffset.UnixEpoch, eventKind = "loop-handoff", detail = failure
            })]);
        var catalog = new AttentionWorkspaceCatalog([new("home", workspace)]);
        var attention = await FleetAttentionReader.ReadAsync(catalog, 50, DateTimeOffset.UnixEpoch,
            read: (_, _, _) => Task.FromResult(new AttentionJsonReadContext([], [], [], [], [])));

        var row = Assert.Single(attention.Items);
        Assert.Equal("handoff-failure", row.Source);
        Assert.Equal(HandoffRecoverySequence.Text, row.NextAction);
        Assert.EndsWith(HandoffRecoverySequence.Text, PendingStoreSetupGate.Describe([fixture.PendingStore], 100),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task NonSchemaStagingFailure_OmitsRecovery()
    {
        using var fixture = new Fixture();
        var failure = await fixture.RunHandoffAsync(failDuringUpgrade: false);

        Assert.EndsWith("phase=stage reason=InvalidOperationException:fixture stage failure stagingDisabled=true",
            failure, StringComparison.Ordinal);
        Assert.DoesNotContain(" recovery=", failure, StringComparison.Ordinal);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("handoff-recovery-").FullName;

        internal Fixture()
        {
            var registry = new OrchestratorProjectRegistry(Path.Combine(_root, "registry"), Path.Combine(_root, "data"));
            Workspace = OrchestratorWorkspace.ForDirectory(_root, null, null, registry);
            Directory.CreateDirectory(Workspace.OrchestratorDirectory);
        }

        internal OrchestratorWorkspace Workspace { get; }
        internal StoreSetupPlanEntry PendingStore => new("state-migrations", Workspace.SqliteStatePath, 1, 2);

        internal async Task<string> RunHandoffAsync(bool failDuringUpgrade)
        {
            var events = new List<string>();
            var host = new RelaunchThenStopHost();
            var successorDll = Path.Combine(_root, "successor", "Mcg.AgentOrchestrator.App.dll");
            var planCalls = new List<string[]>();
            var upgrade = new ConductorHandoffSchemaUpgrade(Workspace.OrchestratorDirectory, _root, (_, args, _) =>
            {
                planCalls.Add(args.Take(3).ToArray());
                var store = PendingStore;
                return new(0, $"{store.StoreName}: recorded 1; required 2; action migrate ({store.DatabasePath})", "");
            });
            var supervisor = new ConductorContinuitySupervisor(host, new FixtureEventStore(),
                appendConductEvent: (_, _, detail) => events.Add(detail),
                maxConsecutiveStagingFailures: 1,
                dotnetPath: "dotnet-fixture",
                inspectStores: () => [PendingStore with { RequiredVersion = 1 }],
                schemaUpgrade: upgrade,
                stageSuccessorWithHook: (hook, token) =>
                {
                    if (!failDuringUpgrade)
                        throw new InvalidOperationException("fixture stage failure");

                    hook(successorDll, "commit-b", token);
                    throw new InvalidOperationException("fixture continued staging after the failed upgrade");
                },
                verifyRunClosure: (folder, _, _) => new(true, folder, 0, 0, "none", "fixture"));

            var exitCode = await supervisor.RunAsync(["conduct", "--loop", "--repository-root", _root,
                    "--expected-state-directory", Workspace.OrchestratorDirectory, "--disposable-fixture"], _root,
                Path.Combine(Workspace.OrchestratorDirectory, "continuity"), Workspace.ProjectName, Workspace.TenantName);

            Assert.Equal(0, exitCode);
            Assert.Equal(2, host.Calls);
            if (failDuringUpgrade)
                Assert.Equal(new[] { "conductor", "setup", "--plan" }, Assert.Single(planCalls));
            else
                Assert.Empty(planCalls);
            return Assert.Single(events, line => line.StartsWith("LOOP_HANDOFF_FAILED ", StringComparison.Ordinal));
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }

    private sealed class RelaunchThenStopHost : IConductorSupervisorProcessHost
    {
        internal int Calls { get; private set; }

        public Task<ConductorSupervisorProcessResult> RunAsync(ConductorSupervisorProcessRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Null(request.CommandPrefix);
            Assert.InRange(++Calls, 1, 2);
            if (Calls == 1)
            {
                File.WriteAllText(request.StdoutPath, "LOOP_RELAUNCH_DETACH active=1");
                ConductorContinuityExitArtifact.Write(request.ExitArtifactPath, new("self-relaunch", 1, 1, true));
                return Task.FromResult(new ConductorSupervisorProcessResult(0, 100));
            }

            ConductorContinuityExitArtifact.Write(request.ExitArtifactPath, new("stop-file", 3, 1, false));
            return Task.FromResult(new ConductorSupervisorProcessResult(0, 101));
        }
    }

    private sealed class FixtureEventStore : IRunEventStore
    {
        public Task<RunEventRecord> AppendAsync(RunEventAppend evt, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RunEventRecord(1, evt.EventId ?? "fixture", evt.OccurredAt ?? DateTimeOffset.MinValue,
                evt.EventType, evt.GoalId, evt.Operation, evt.Status, evt.Detail, evt.PayloadJson));

        public Task<IReadOnlyList<RunEventRecord>> ReadSinceAsync(long afterSequence = 0, string? goalId = null,
            int maxCount = 500, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RunEventRecord>>([]);
    }
}
