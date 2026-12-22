using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

internal sealed class StateOnlyExitReconcileFixture : IDisposable
{
    internal ExitReconcileBuildFixture Inner { get; } = new();
    private readonly WorkerBuildProcess _host;
    private readonly WorkerBuildProcess _worker;
    private readonly WorkerBuildProcess _compiler;

    internal StateOnlyExitReconcileFixture()
    {
        // These high PIDs are reserved for this fixture's records. Each case also
        // checks actual liveness before recording them and after sweeping.
        _host = Reserve(2_147_479_552, "host");
        _worker = Reserve(2_147_479_556, "worker");
        _compiler = Reserve(2_147_479_560, "compiler");
    }

    private WorkerBuildProcess Reserve(int pid, string name) =>
        new(pid, Inner.Build.Reference.DispatchAt, Path.Combine(Inner.Build.Root, name + ".exe"));

    internal WorkerBuildInvocation Seed()
    {
        AssertReservedProcessesAreAbsent();
        var build = Inner.Build;
        var reference = build.Reference;
        var dispatch = Assert.IsType<TaskDispatchRecord>(Inner.Task.LastDispatch);
        Assert.Equal(1, dispatch.WorkerBuildProtocolVersion);
        Assert.NotNull(dispatch.WorkerBuildScope);
        Assert.Null(Inner.Task.LastProcess);

        var root = Path.GetFullPath(dispatch.WorkingDirectory);
        var scope = WorkerBuildProjectScope.ResolveForDispatch(root, [WorkerBuildRequestFixture.Project],
            build.GoalId, build.TaskId, dispatch);
        Assert.True(WorktreeTreeDigest.TryCompute(root, out var digest, out var reason), reason);

        var log = Path.Combine(Inner.Workspace.LogDirectory, "state-only");
        var process = new TaskProcessRecord(_host.Pid, dispatch.Command, dispatch.WorkingDirectory,
            log + ".out.log", log + ".err.log", log + ".exit.txt", reference.DispatchAt, null, null,
            OwnedProcessIds: [_host.Pid, _worker.Pid], ChildExitRecordPath: log + ".child-exit.json",
            ProcessIdentityStartedAt: _host.StartedAt, ProcessIdentityImagePath: _host.ImagePath);
        // Missing-history reconciliation validates the launch contract retained by the dispatch host.
        DispatchProcessHost.WriteParameters(log + ".dispatch.json", new(
            dispatch.Command, dispatch.WorkingDirectory, process.StandardOutputPath, process.StandardErrorPath,
            process.ExitCodePath, HeartbeatPath: null, DisableSharedCompilation: true,
            ChildExitRecordPath: process.ChildExitRecordPath, TaskIntentAdmission: reference.Admission,
            WorkerBuildHost: reference, WorkerTaskId: build.TaskId.Value, DispatchAttemptAt: reference.DispatchAt));
        Inner.Kernel.RecordTaskProcessStarted(build.GoalId, build.TaskId, process);
        Inner.Save();

        var at = reference.DispatchAt;
        var id = Guid.NewGuid().ToString("N");
        var admission = reference.Admission!;
        var requested = new WorkerBuildInvocation(id, id, reference.GoalId, reference.TaskId, at,
            reference.DispatchId, root, digest, scope.Identity, scope.Projects, "Debug", at.AddMinutes(5),
            _host, _worker, Path.GetFullPath(admission.StorePath), admission.Version, 1,
            [new(WorkerBuildPhase.Requested, at)], StructuralPolicy: reference.StructuralPolicy);
        var journal = build.Journal;
        var released = journal.WithTaskLock(() =>
        {
            var current = requested;
            var path = journal.Start(current);

            // Match the native host's journal writes for one target with an uncontended build permit.
            var owner = new GoalEvidenceOperationOwner(WorkerBuildInvocationOperations.OperationName, _host.Pid, id);
            Advance(WorkerBuildPhase.Authorized);
            Append(current with { LeaseOwner = owner.Serialize() });
            Advance(WorkerBuildPhase.WaitingForCustody);
            Advance(WorkerBuildPhase.CustodyAcquired);
            Advance(WorkerBuildPhase.WaitingForBuildSlot);
            Advance(WorkerBuildPhase.BuildSlotAcquired);
            Advance(WorkerBuildPhase.PreparingLaunch);
            Append(current with { Children = [_compiler] });
            Advance(WorkerBuildPhase.ChildRegistered);
            Advance(WorkerBuildPhase.CompilerStarted);
            Append(current with
            {
                Observations = [.. current.Observations, new(WorkerBuildPhase.Completed, at)],
                Outcome = WorkerBuildOutcome.Success,
                CompilerExitCode = 0
            });
            var policyDigest = new WorkerBuildStructuralPreflight(reference).PolicyDigest(root);
            Append(current with
            {
                StructuralCheck = new(WorkerBuildStructuralStatus.NotApplicable, "No structural policies apply to the fixture.",
                    id, reference.DispatchId, digest, scope.Identity, reference.StructuralPolicy?.ProjectHomeDirectory, policyDigest)
            });
            Append(current with { CustodyReleased = true });
            return current;

            void Advance(WorkerBuildPhase phase) =>
                Append(current with { Observations = [.. current.Observations, new(phase, at)] });

            void Append(WorkerBuildInvocation next)
            {
                next = next with { Version = current.Version + 1 };
                current.RequireSuccessor(next);
                WorkerBuildInvocationJournal.Append(path, next, current.Version);
                current = next;
            }
        });
        build.ApplyJournals();

        DispatchExitArtifacts.Write(process.ExitCodePath,
            DispatchExitArtifacts.Native(0, "dispatch host observed worker termination", at));
        File.WriteAllText(process.ChildExitRecordPath!, JsonSerializer.Serialize(
            new DispatchProcessHost.DispatchChildExitRecord(_worker.Pid, 0, at), JsonSerializerOptions.Web));
        File.WriteAllText(process.StandardOutputPath, $"""
            WORKER_RESULT:
            files: {WorkerBuildRequestFixture.Source}
            commands: Invoke-WorkerBuildCheck.ps1
            tests: deferred - host build recorded
            commit: none
            blockers: none
            assigned_scope_complete: true
            model_fit: fixture/native - adequate - composition - owned compilation
            skills: none
            confidence: high
            END_WORKER_RESULT
            """);
        File.WriteAllText(process.StandardErrorPath, string.Empty);

        // Reproduce the stale Assigned task after the journal has been applied to Running state.
        Inner.RewriteTask(task => task with { Status = WorkTaskStatus.Assigned });
        var stored = Inner.StoredInvocation();
        Assert.True(WorkerBuildInvocationJournal.SameValue(released, stored));
        Assert.Null(Inner.Task.LastVerification);
        return stored;
    }

    internal void AssertOnlyReservedProcessIdentities(bool invocationRetained = true)
    {
        var process = Assert.IsType<TaskProcessRecord>(Inner.Task.LastProcess);
        Assert.Equal(_host.Pid, process.ProcessId);
        Assert.Equal(_host.StartedAt, process.ProcessIdentityStartedAt);
        Assert.Equal(_host.ImagePath, process.ProcessIdentityImagePath);
        Assert.Equal(new[] { _host.Pid, _worker.Pid }, process.TrackedProcessIds);
        var childProcessId = process.ChildProcessId;
        if (childProcessId is null && Inner.Task.CompletionBuildEvidence is { IsPending: true })
        {
            // Pending completion can leave the child PID in the exit artifact until finalization.
            Assert.NotNull(process.ChildExitRecordPath);
            var childExit = JsonSerializer.Deserialize<DispatchProcessHost.DispatchChildExitRecord>(
                File.ReadAllText(process.ChildExitRecordPath), JsonSerializerOptions.Web);
            Assert.NotNull(childExit);
            childProcessId = childExit.ProcessId;
        }
        Assert.Equal(_worker.Pid, childProcessId);
        if (invocationRetained)
        {
            var invocation = Inner.StoredInvocation();
            Assert.Equal(_host, invocation.Host);
            Assert.Equal(_worker, invocation.Worker);
            Assert.All(invocation.Children ?? [], child => Assert.Equal(_compiler, child));
        }
        else
        {
            var build = Inner.Build;
            Assert.Empty(build.Operations.Load(build.GoalId.Value).GetTask(build.GoalId, build.TaskId).WorkerBuildInvocations);
        }
        AssertReservedProcessesAreAbsent();
    }

    private void AssertReservedProcessesAreAbsent()
    {
        foreach (var identity in new[] { _host, _worker, _compiler })
        {
            var liveness = ProcessLivenessProbe.Probe(identity.Pid);
            Assert.True(liveness == ProcessLiveness.Exited, $"Reserved PID {identity.Pid} liveness was {liveness}.");
            Assert.False(WorkerProcessJobs.HasRegisteredJob(identity.Pid), $"Reserved PID {identity.Pid} has a worker job.");
        }
    }

    public void Dispose() => Inner.Dispose();
}
