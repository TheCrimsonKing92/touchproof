using System.Text.Json;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class GoalStatusTransitionEventTests
{
    [Fact]
    public void ActiveThroughVerifyingToVerifiedRecordsBothSites()
    {
        using var fixture = new Fixture();
        var start = fixture.ReadEvents().Length;

        fixture.Kernel.ConcludeInterruptedDispatchRecovery(
            fixture.Goal.Id, fixture.Task.Id, GoalStatus.Verifying, WorkTaskStatus.Completed);
        Assert.True(fixture.Kernel.ReconcileGoalAcceptanceVerified(fixture.Goal.Id, "Acceptance passed."));

        var transitions = Transitions(fixture.ReadEvents().Skip(start));
        Assert.Collection(transitions,
            entry => AssertTransition(entry, fixture.Goal.Id, "Active", "Verifying",
                "DefaultTasks.ConcludeInterruptedDispatchRecovery"),
            entry => AssertTransition(entry, fixture.Goal.Id, "Verifying", "Verified",
                "GoalLifecycle.ReconcileGoalAcceptanceVerified"));
        Assert.NotEqual(transitions[0].GetProperty("site").GetString(), transitions[1].GetProperty("site").GetString());
        Assert.Equal(GoalStatus.Verified, fixture.Goal.Status);
    }

    [Fact]
    public void TaskGraphRepairReopensVerifiedGoalAndRecordsItsSite()
    {
        using var fixture = new Fixture();
        fixture.Kernel.ConcludeInterruptedDispatchRecovery(
            fixture.Goal.Id, fixture.Task.Id, GoalStatus.Verifying, WorkTaskStatus.Completed);
        Assert.True(fixture.Kernel.ReconcileGoalAcceptanceVerified(fixture.Goal.Id, "Acceptance passed."));
        Assert.Equal(GoalStatus.Verified, fixture.Goal.Status);
        var start = fixture.ReadEvents().Length;
        var taskCount = fixture.Goal.Tasks.Count;

        TaskGraphRepair.Apply(fixture.Kernel, fixture.Goal.Id,
            new TaskGraphRepairOperatorIntentPayload([new TaskGraphInsertion(nameof(AgentRole.Tester), "Repair insertion.")]));

        Assert.Equal(taskCount + 1, fixture.Goal.Tasks.Count);
        Assert.Equal(AgentRole.Tester, fixture.Goal.Tasks[^1].RequiredRole);
        Assert.Equal(GoalStatus.Active, fixture.Goal.Status);
        AssertTransition(Assert.Single(Transitions(fixture.ReadEvents().Skip(start))), fixture.Goal.Id,
            "Verified", "Active", "TaskGraphRepair.Apply");
    }

    [Theory]
    [InlineData(GoalStatus.Draft)]
    [InlineData(GoalStatus.Active)]
    [InlineData(GoalStatus.WaitingForHuman)]
    [InlineData(GoalStatus.Parked)]
    [InlineData(GoalStatus.Verifying)]
    [InlineData(GoalStatus.AcceptanceFailed)]
    [InlineData(GoalStatus.Failed)]
    public void TaskGraphRepairLeavesNonVerifiedStatusUnchanged(GoalStatus status)
    {
        using var fixture = new Fixture();
        if (status == GoalStatus.Parked)
        {
            fixture.Kernel.ParkGoal(fixture.Goal.Id, "Operator hold.");
            fixture.Goal.SetStatus(GoalStatus.Verified);
            Assert.Equal(GoalStatus.Verified, fixture.Goal.LifecycleStatus);
        }
        else
        {
            fixture.Goal.SetStatus(status);
        }

        Assert.Equal(status, fixture.Goal.Status);
        var lifecycleStatus = fixture.Goal.LifecycleStatus;
        var start = fixture.ReadEvents().Length;
        var taskCount = fixture.Goal.Tasks.Count;

        TaskGraphRepair.Apply(fixture.Kernel, fixture.Goal.Id,
            new TaskGraphRepairOperatorIntentPayload([new TaskGraphInsertion(nameof(AgentRole.Tester), "Repair insertion.")]));

        Assert.Equal(taskCount + 1, fixture.Goal.Tasks.Count);
        Assert.Equal(AgentRole.Tester, fixture.Goal.Tasks[^1].RequiredRole);
        Assert.Equal(status, fixture.Goal.Status);
        Assert.Equal(lifecycleStatus, fixture.Goal.LifecycleStatus);
        Assert.Empty(Transitions(fixture.ReadEvents().Skip(start)));
    }

    [Fact]
    public void DispatchWithUnchangedActiveStatusWritesNoTransition()
    {
        using var fixture = new Fixture();
        var start = fixture.ReadEvents().Length;

        fixture.RecordDispatch();

        var events = fixture.ReadEvents().Skip(start).ToArray();
        Assert.Contains(events, entry => entry.GetProperty("eventType").GetString() == "TaskDispatched");
        Assert.Empty(Transitions(events));
        Assert.Equal(GoalStatus.Active, fixture.Goal.Status);
    }

    [Theory]
    [InlineData(false, GoalStatus.Active)]
    [InlineData(true, GoalStatus.WaitingForHuman)]
    public void DispatchDerivesStatusAndRecordsItsSite(bool blockingWait, GoalStatus expected)
    {
        using var fixture = new Fixture();
        if (blockingWait)
            fixture.Kernel.RequestHumanInput(fixture.Goal.Id, null, "Which target should be used?");
        fixture.Kernel.ConcludeInterruptedDispatchRecovery(
            fixture.Goal.Id, fixture.Task.Id, GoalStatus.Verifying, WorkTaskStatus.Assigned);
        var start = fixture.ReadEvents().Length;

        fixture.RecordDispatch();

        Assert.Equal(expected, fixture.Goal.Status);
        AssertTransition(Assert.Single(Transitions(fixture.ReadEvents().Skip(start))), fixture.Goal.Id,
            "Verifying", expected.ToString(), "Recording.RecordTaskDispatch");
    }

    [Theory]
    [InlineData(false, GoalStatus.Active)]
    [InlineData(true, GoalStatus.WaitingForHuman)]
    public void ProcessStartDerivesStatusAndRecordsItsSite(bool blockingWait, GoalStatus expected)
    {
        using var fixture = new Fixture();
        fixture.RecordDispatch();
        if (blockingWait)
            fixture.Kernel.RequestHumanInput(fixture.Goal.Id, null, "Which target should be used?");
        fixture.Kernel.ConcludeInterruptedDispatchRecovery(
            fixture.Goal.Id, fixture.Task.Id, GoalStatus.Verifying, WorkTaskStatus.Running);
        var start = fixture.ReadEvents().Length;

        fixture.RecordProcessStart();

        Assert.Equal(expected, fixture.Goal.Status);
        AssertTransition(Assert.Single(Transitions(fixture.ReadEvents().Skip(start))), fixture.Goal.Id,
            "Verifying", expected.ToString(), "Recording.RecordTaskProcessStarted");
    }

    [Fact]
    public void ProcessStartKeepsCompletedStatusAndRecordsTheProcess()
    {
        using var fixture = new Fixture();
        fixture.RecordDispatch();
        fixture.Kernel.ConcludeInterruptedDispatchRecovery(
            fixture.Goal.Id, fixture.Task.Id, GoalStatus.Completed, WorkTaskStatus.Running);
        var start = fixture.ReadEvents().Length;

        var process = fixture.RecordProcessStart();

        Assert.Equal(process, fixture.Task.LastProcess);
        Assert.Equal(GoalStatus.Completed, fixture.Goal.Status);
        Assert.Empty(Transitions(fixture.ReadEvents().Skip(start)));
    }

    [Fact]
    public void DispatchAndProcessStartPreserveParkedLifecycle()
    {
        using var fixture = new Fixture();
        fixture.Kernel.ConcludeInterruptedDispatchRecovery(
            fixture.Goal.Id, fixture.Task.Id, GoalStatus.Verifying, WorkTaskStatus.Assigned);
        fixture.Kernel.ParkGoal(fixture.Goal.Id, "Operator hold.");
        var start = fixture.ReadEvents().Length;

        fixture.RecordDispatch();
        Assert.Equal(GoalStatus.Verifying, fixture.Goal.LifecycleStatus);

        fixture.RecordProcessStart();
        Assert.Equal(GoalStatus.Verifying, fixture.Goal.LifecycleStatus);
        Assert.Equal(GoalStatus.Parked, fixture.Goal.Status);
        Assert.Empty(Transitions(fixture.ReadEvents().Skip(start)));
    }

    [Theory]
    [InlineData(WorkTaskStatus.Assigned, GoalStatus.Active, "InternalState.RefreshGoalStatus.ResumeActive")]
    [InlineData(WorkTaskStatus.Cancelled, GoalStatus.Verified, "InternalState.RefreshGoalStatus.AllGatesPassed")]
    public void RefreshWithoutBlockingWaitRecordsTheDerivedStatusSite(
        WorkTaskStatus taskStatus, GoalStatus expected, string site)
    {
        using var fixture = new Fixture();
        fixture.Kernel.ConcludeInterruptedDispatchRecovery(
            fixture.Goal.Id, fixture.Task.Id, GoalStatus.WaitingForHuman, WorkTaskStatus.Assigned);
        var start = fixture.ReadEvents().Length;

        fixture.Kernel.ConcludeInterruptedDispatchRecovery(
            fixture.Goal.Id, fixture.Task.Id, GoalStatus.Active, taskStatus);

        Assert.Equal(expected, fixture.Goal.Status);
        AssertTransition(Assert.Single(Transitions(fixture.ReadEvents().Skip(start))), fixture.Goal.Id,
            "WaitingForHuman", expected.ToString(), site);
    }

    [Fact]
    public void RefreshWithBlockingWaitRecordsTheWaitSiteEvenWhenGatesPass()
    {
        using var fixture = new Fixture();
        fixture.Kernel.RequestHumanInput(fixture.Goal.Id, null, "Which target should be used?");
        fixture.Kernel.ConcludeInterruptedDispatchRecovery(
            fixture.Goal.Id, fixture.Task.Id, GoalStatus.Verified, WorkTaskStatus.Cancelled);
        var start = fixture.ReadEvents().Length;

        fixture.Kernel.ConcludeInterruptedDispatchRecovery(
            fixture.Goal.Id, fixture.Task.Id, GoalStatus.Active, WorkTaskStatus.Cancelled);

        Assert.Equal(GoalStatus.WaitingForHuman, fixture.Goal.Status);
        AssertTransition(Assert.Single(Transitions(fixture.ReadEvents().Skip(start))), fixture.Goal.Id,
            "Verified", "WaitingForHuman", "InternalState.RefreshGoalStatus.BlockingHumanWait");
    }

    [Fact]
    public void ExplicitParkRecordsActualStatusAndStableSite()
    {
        using var fixture = new Fixture();
        var start = fixture.ReadEvents().Length;

        fixture.Kernel.ParkGoal(fixture.Goal.Id, "Operator hold.");

        AssertTransition(Assert.Single(Transitions(fixture.ReadEvents().Skip(start))), fixture.Goal.Id,
            "Active", "Parked", "ApplyExplicitDisposition.Park");
        Assert.Equal(GoalStatus.Parked, fixture.Goal.Status);
    }

    [Fact]
    public void ParkedLifecycleChangeWritesNothingUntilUnpark()
    {
        using var fixture = new Fixture();
        fixture.Kernel.ParkGoal(fixture.Goal.Id, "Operator hold.");
        var start = fixture.ReadEvents().Length;

        fixture.Kernel.ConcludeInterruptedDispatchRecovery(
            fixture.Goal.Id, fixture.Task.Id, GoalStatus.Verifying, WorkTaskStatus.Completed);

        Assert.Empty(Transitions(fixture.ReadEvents().Skip(start)));
        Assert.Equal(GoalStatus.Parked, fixture.Goal.Status);
        Assert.Equal(GoalStatus.Verifying, fixture.Goal.LifecycleStatus);

        fixture.Kernel.UnparkGoal(fixture.Goal.Id, "Resume retained lifecycle.");

        AssertTransition(Assert.Single(Transitions(fixture.ReadEvents().Skip(start))), fixture.Goal.Id,
            "Parked", "Verifying", "ApplyExplicitDisposition.Unpark");
        Assert.Equal(GoalStatus.Verifying, fixture.Goal.Status);
    }

    [Fact]
    public void CriticalDispatchGateForwardsStatusTransitions()
    {
        using var fixture = new Fixture();
        fixture.Kernel.SetEventWriter(new CriticalDispatchLifecycleEventGate(fixture.Writer));
        var start = fixture.ReadEvents().Length;

        fixture.Kernel.ConcludeInterruptedDispatchRecovery(
            fixture.Goal.Id, fixture.Task.Id, GoalStatus.Verifying, WorkTaskStatus.Completed);

        AssertTransition(Assert.Single(Transitions(fixture.ReadEvents().Skip(start))), fixture.Goal.Id,
            "Active", "Verifying", "DefaultTasks.ConcludeInterruptedDispatchRecovery");
    }

    [Fact]
    public void DeferredCreationWriterReplaysAndThenForwardsTransitions()
    {
        using var fixture = new Fixture();
        var deferred = new DeferredGoalLifecycleEventWriter();
        fixture.Kernel.SetEventWriter(deferred);
        var start = fixture.ReadEvents().Length;

        fixture.Kernel.ConcludeInterruptedDispatchRecovery(
            fixture.Goal.Id, fixture.Task.Id, GoalStatus.Verifying, WorkTaskStatus.Completed);

        Assert.Empty(fixture.ReadEvents().Skip(start));
        var effects = deferred.SnapshotEffects();
        Assert.Collection(effects,
            entry => Assert.Equal(GoalCreationLifecycleEffectKind.TaskStatusTransition, entry.Kind),
            entry => Assert.Equal(GoalCreationLifecycleEffectKind.GoalStatusTransition, entry.Kind));
        var effect = effects[1];
        Assert.Equal(GoalCreationLifecycleEffectKind.GoalStatusTransition, effect.Kind);
        effects[0].DeliverIdempotently(fixture.Writer);
        effect.DeliverIdempotently(fixture.Writer);
        deferred.CompleteDeliveryTo(fixture.Writer);
        Assert.True(fixture.Kernel.ReconcileGoalAcceptanceVerified(fixture.Goal.Id, "Acceptance passed."));

        var transitions = Transitions(fixture.ReadEvents().Skip(start));
        Assert.Collection(transitions,
            entry =>
            {
                AssertTransition(entry, fixture.Goal.Id, "Active", "Verifying",
                    "DefaultTasks.ConcludeInterruptedDispatchRecovery");
                Assert.Equal(effect.DeliveryId, entry.GetProperty("deliveryId").GetString());
            },
            entry => AssertTransition(entry, fixture.Goal.Id, "Verifying", "Verified",
                "GoalLifecycle.ReconcileGoalAcceptanceVerified"));
        Assert.Empty(deferred.SnapshotEffects());
    }

    [Fact]
    public void EveryRuntimeStatusCallHasAUniqueDeclaredSite()
    {
        var root = VerifiedRepositoryRoot.Find();
        var recorderPath = Path.Combine(root, "src", "Mcg.AgentOrchestrator.Core", "Application", "GoalStatusTransitionRecorder.cs");
        var constants = Regex.Matches(File.ReadAllText(recorderPath),
                "const string (?<name>\\w+) = \"(?<value>[^\"]+)\";")
            .ToDictionary(match => match.Groups["name"].Value, match => match.Groups["value"].Value);
        Assert.NotEmpty(constants);
        Assert.Equal(constants.Count, constants.Values.Distinct(StringComparer.Ordinal).Count());

        // These create or project state; they do not mutate a live kernel goal.
        var nonRuntimeCalls = new Dictionary<string, string[]>
        {
            ["src/Mcg.AgentOrchestrator.Core/Domain/Goal.cs"] =
                ["goal.SetStatus(metadata.Status);", "goal.SetStatus(snapshot.Status);"],
            ["src/Mcg.AgentOrchestrator.Core/Application/ProviderUsageHoldView.cs"] =
                ["goal.SetStatus(row.Status);"],
            ["src/Mcg.AgentOrchestrator.Core/Application/ProviderHoldSeedPruning.cs"] =
                ["goal.SetStatus(row.Status);"]
        };
        var calls = new List<(string Location, string? Site)>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
                     .Where(path => !path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                         .Any(part => part is "bin" or "obj" or ".scratch" or ".orchestrator-prototype")))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (!line.Contains(".SetStatus(GoalStatus.", StringComparison.Ordinal) &&
                    !line.Contains("goal.SetStatus(", StringComparison.Ordinal) &&
                    !line.Contains("goal.ApplyExplicitDisposition(", StringComparison.Ordinal))
                    continue;
                if (nonRuntimeCalls.TryGetValue(relative, out var exclusions) && exclusions.Contains(line.Trim()))
                    continue;
                var site = Regex.Match(line, @"GoalStatusTransitionRecorder\.(?<name>\w+)\);");
                calls.Add(($"{relative}:{i + 1}", site.Success ? site.Groups["name"].Value : null));
            }
        }

        var inventory = string.Join(Environment.NewLine, calls.Select(call => $"{call.Location}: {call.Site ?? "MISSING"}"));
        Assert.NotEmpty(calls);
        Assert.True(calls.All(call => call.Site is not null && constants.ContainsKey(call.Site)), inventory);
        Assert.True(calls.Select(call => call.Site).Distinct(StringComparer.Ordinal).Count() == calls.Count, inventory);
        Assert.True(constants.Keys.All(name => calls.Count(call => call.Site == name) == 1), inventory);
    }

    private static JsonElement[] Transitions(IEnumerable<JsonElement> events) => events
        .Where(entry => entry.GetProperty("eventType").GetString() == "goal-status-transition").ToArray();

    private static void AssertTransition(JsonElement entry, GoalId goalId, string from, string to, string site)
    {
        Assert.Equal(goalId.Value, entry.GetProperty("goalId").GetString());
        Assert.Equal(from, entry.GetProperty("from").GetString());
        Assert.Equal(to, entry.GetProperty("to").GetString());
        Assert.Equal(site, entry.GetProperty("site").GetString());
        Assert.Equal(1, entry.EnumerateObject().Count(property => property.Name == "goalId"));
    }

    private sealed class Fixture : IDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "goal-status-transition-" + Guid.NewGuid().ToString("N"));
        internal AgentOrchestratorKernel Kernel { get; } = new();
        internal GoalLifecycleEventWriter Writer { get; }
        internal Goal Goal { get; }
        internal TaskSpec Task => Goal.Tasks[0];

        internal Fixture()
        {
            Directory.CreateDirectory(Root);
            Writer = new GoalLifecycleEventWriter(OrchestratorWorkspace.ForDirectory(Root).GoalLifecycleEventsDirectory);
            Kernel.SetEventWriter(Writer);
            Goal = Kernel.CreateGoal("Measure status transitions.",
                [new TaskSpec(TaskId.New(), "Implement measurement.", AgentRole.Developer)]);
            Kernel.ActivateGoal(Goal.Id, AgentCatalog.Default().Agents);
            Assert.Equal(GoalStatus.Active, Goal.Status);
        }

        internal JsonElement[] ReadEvents()
        {
            var database = OrchestratorWorkspace.ForDirectory(Root).SqliteStatePath;
            CreateMigratedStateRepository(database).SaveAsync(Kernel).GetAwaiter().GetResult();
            return File.ReadAllLines(Writer.EventFilePath(Goal.Id))
                .Select(line =>
                {
                    using var document = JsonDocument.Parse(line);
                    return document.RootElement.Clone();
                }).ToArray();
        }

        internal void RecordDispatch() => Kernel.RecordTaskDispatch(Goal.Id, Task.Id,
            new TaskDispatchRecord("worker", "codex exec", Root, DateTimeOffset.UtcNow));

        internal TaskProcessRecord RecordProcessStart()
        {
            var dispatch = Task.LastDispatch!;
            var process = new TaskProcessRecord(1234, dispatch.Command, dispatch.WorkingDirectory,
                "out.log", "err.log", "exit.txt", dispatch.DispatchedAt, null, null);
            Kernel.RecordTaskProcessStarted(Goal.Id, Task.Id, process);
            return process;
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
