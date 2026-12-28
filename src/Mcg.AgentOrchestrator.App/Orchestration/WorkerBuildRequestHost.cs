using System.Diagnostics;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.Orchestration.WorkerBuildTerminalDecision;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class WorkerBuildRequestHost : IWorkerBuildRequestService
{
    private readonly WorkerBuildHostReference _reference;
    private readonly WorkerBuildInvocationOperations _operations;
    private readonly WorkerBuildInvocationJournal _journal;
    private readonly WorkerBuildProcess _host;
    private readonly TimeProvider _time;
    private readonly TimeSpan? _budgetOverride;
    private readonly Action<WorkerBuildInvocation>? _observe;
    private readonly DotnetBuildStorageRoot _storageRoot;
    private readonly Func<int, uint, uint, bool>? _executionQosSetter;
    private readonly TimeSpan? _executionQosInterval;
    private readonly Func<string, ProcessStartInfo, ProcessStartInfo>? _launchOverride;
    private readonly WorkerBuildStructuralPreflight _structural;
    private readonly BuildReceiptLedger? _buildLedger;
    private readonly Func<string, TreeBuildOutputStore?> _resolveOutputStore;
    private readonly Func<string[], CancellationToken, Task<string?>>? _runOutputIdentityProbe;
    private readonly WorkerBuildNuGetPrefetch _nuGetPrefetch;
    private readonly ConductEventLogWriter _conductEvents;
    private readonly List<object> _unresolved = [];

    internal WorkerBuildRequestHost(WorkerBuildHostReference reference, TimeProvider? time = null,
        TimeSpan? budget = null, Action<WorkerBuildInvocation>? observe = null, DotnetBuildStorageRoot? storageRoot = null,
        Func<int, uint, uint, bool>? executionQosSetter = null, TimeSpan? executionQosInterval = null,
        Func<string, ProcessStartInfo, ProcessStartInfo>? launchOverride = null,
        Func<DeveloperCompletionStructuralFindings>? structuralEvaluator = null, BuildReceiptLedger? buildLedger = null,
        Func<string, TreeBuildOutputStore?>? resolveOutputStore = null,
        Func<string[], CancellationToken, Task<string?>>? runOutputIdentityProbe = null,
        WorkerBuildNuGetPrefetch? nuGetPrefetch = null)
    {
        _reference = reference;
        _conductEvents = new(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(reference.StatePath))!,
            "logs", ConductEventLogWriter.CurrentFileName));
        _operations = new(reference.StatePath, reference.ExecutionDirectory);
        _journal = new(reference.StatePath, reference.ExecutionDirectory, new GoalId(reference.GoalId), new TaskId(reference.TaskId));
        using var host = Process.GetCurrentProcess();
        _host = WorkerBuildRequestChannel.ReadIdentity(host);
        _time = time ?? TimeProvider.System;
        _budgetOverride = budget;
        _observe = observe;
        _executionQosSetter = executionQosSetter;
        _executionQosInterval = executionQosInterval;
        _launchOverride = launchOverride;
        _structural = new(reference, structuralEvaluator, _time);
        _buildLedger = buildLedger;
        _runOutputIdentityProbe = runOutputIdentityProbe;
        _nuGetPrefetch = nuGetPrefetch ?? new();
        _storageRoot = storageRoot ?? (reference.StorageRoot is { } root
            ? new DotnetBuildStorageRoot(root) : DotnetBuildStorageLayout.CaptureStorageRoot());
        _resolveOutputStore = resolveOutputStore ??
            (worktree => TreeBuildOutputStore.ForRepository(worktree, reference.TreeOutputStoreMaxBytes, _storageRoot));
        if (reference.Admission is not { } admission || admission.GoalId != reference.GoalId ||
            admission.TaskId != reference.TaskId || admission.DispatchedAt != reference.DispatchAt)
            throw new UnauthorizedAccessException("Worker build host lacks exact dispatch admission authority.");
        WorkerBuildInvocationOperations.RequireOrigin(_operations.Load(reference.GoalId), reference, _host, true);
    }

    public Task<WorkerBuildResponse> ExecuteAsync(WorkerBuildRequest request, WorkerBuildProcess worker,
        CancellationToken workerLifetime) => Task.Run(() => Execute(request, worker, workerLifetime), CancellationToken.None);

    private WorkerBuildResponse Execute(WorkerBuildRequest request, WorkerBuildProcess worker, CancellationToken lifetime)
    {
        var kernel = _operations.Load(_reference.GoalId);
        var task = WorkerBuildInvocationOperations.RequireOrigin(kernel, _reference, _host, true);
        var root = Path.GetFullPath(task.LastDispatch!.WorkingDirectory);
        if (request.SelectTargets && !_reference.SelectTargets)
            throw new UnauthorizedAccessException("Selected targets require a non-home build host.");
        var selection = _reference.SelectTargets ? new DotnetProjectDiscoveryAdapter().SelectBuildTargets(root) : null;
        if (selection?.Error is { } selectionError)
            throw new IOException("worker_build_target_selection=error; " + selectionError);
        var requested = selection is null ? request.Projects : request.Projects.Concat(selection.Projects).ToArray();
        var scope = WorkerBuildProjectScope.Resolve(root, requested,
            expectedMetadataDigest: task.LastDispatch.WorkerBuildScope!.MetadataDigest);
        if (!WorktreeTreeDigest.TryCompute(root, out var digest, out var reason, out var failure))
            throw new InvalidOperationException("Worker build candidate unavailable: " + WorktreeTreeDigestFailure.WithDetail(reason, failure));
        var targets = selection?.WithRequiredProjects(scope.Projects) ?? scope.Projects;
        if (selection?.AbsenceProof is { } proof && targets.Count == 0)
            return new("", WorkerBuildOutcome.Success, "worker_build_target_selection=NotApplicable; " + proof);
        var (invocation, journalPath, sizedBudget) =
            _journal.WithTaskLock<(WorkerBuildInvocation, string?, WorkerBuildBudgetSizing.Result?)>(() =>
        {
            var canonical = _operations.Load(_reference.GoalId);
            var currentTask = WorkerBuildInvocationOperations.RequireOrigin(canonical, _reference, _host, true);
            var goalId = new GoalId(_reference.GoalId);
            canonical.ReconcileWorkerBuildInvocations(goalId, currentTask.Id, _journal.ReadLatest());
            var replay = currentTask.WorkerBuildInvocations.SingleOrDefault(i =>
                i.DispatchId == _reference.DispatchId && i.RequestKey == request.RequestKey);
            if (replay is not null) return (replay, null, null);

            var appliedBudget = ResolveBudget(root, scope.Projects);
            var requestedInvocation = new WorkerBuildInvocation(Guid.NewGuid().ToString("N"), request.RequestKey,
                _reference.GoalId, _reference.TaskId, _reference.DispatchAt, _reference.DispatchId, root, digest,
                scope.Identity, scope.Projects, request.Configuration, _time.GetUtcNow() + appliedBudget.Budget, _host, worker,
                Path.GetFullPath(_reference.Admission!.StorePath), _reference.Admission.Version, 1,
                [new(WorkerBuildPhase.Requested, _time.GetUtcNow())], StructuralPolicy: _reference.StructuralPolicy,
                BuildTargets: selection is null ? null : targets);
            // Apply the existing first-record admission rules to the in-memory view.
            canonical.RecordWorkerBuildInvocation(goalId, currentTask.Id, requestedInvocation);
            return (requestedInvocation, _journal.Start(requestedInvocation), appliedBudget);
        });
        if (journalPath is null)
        {
            var previous = invocation;
            if (previous.Worker != worker || previous.TreeDigest != digest || previous.ScopeIdentity != scope.Identity ||
                previous.Configuration != request.Configuration || !previous.Projects.SequenceEqual(scope.Projects) ||
                (selection is not null && (previous.BuildTargets is null || !previous.BuildTargets.SequenceEqual(targets))))
                throw new UnauthorizedAccessException("Worker build idempotency key was reused for another payload/candidate.");
            var evidence = previous.StructuralCheck;
            if (evidence is null && previous.StructuralPolicy is not null)
                evidence = _structural.Unavailable(previous, "unavailable", "Structural evaluation was not published by this invocation.");
            else if (evidence is not null)
            {
                try
                {
                    if (previous.StructuralPolicy != _reference.StructuralPolicy ||
                        evidence.ProjectHomeDirectory != _reference.StructuralPolicy?.ProjectHomeDirectory ||
                        evidence.PolicyDigest != _structural.PolicyDigest(root))
                        evidence = _structural.Unavailable(previous, evidence.PolicyDigest, "Structural replay policy binding changed.");
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { evidence = _structural.Unavailable(previous, evidence.PolicyDigest, error.Message); }
            }
            return new(previous.Id, previous.Outcome, previous.Diagnostic, previous.CompilerExitCode, evidence);
        }
        var budget = sizedBudget ?? throw new InvalidOperationException("A new worker build invocation requires a budget.");
        _observe?.Invoke(invocation);
        var journalFailed = false;
        GoalEvidenceOperationScope? custody = null;
        DotnetBuildEnvironmentLease? slot = null;
        OwnedProcessGroup.SuspendedProcessStart? child = null;
        BuildLaunchQosSweep? qos = null;
        using var queueDeadline = new CancellationTokenSource(budget.Budget, _time);
        using var compileDeadline = new CancellationTokenSource(Timeout.InfiniteTimeSpan, _time);
        using var queueStop = CancellationTokenSource.CreateLinkedTokenSource(lifetime, queueDeadline.Token);
        using var compileStop = CancellationTokenSource.CreateLinkedTokenSource(lifetime, compileDeadline.Token);
        var stop = queueStop;
        var stopCause = StopCause.LifetimeEnded;
        var exits = new List<int?>();
        WorkerBuildErrors? compilerErrors = null;
        (string Stdout, string Stderr)? failedLogs = null;
        WorkerBuildRestoreFailureReader.RestoreFailure? restoreFailure = null;
        var buildReceipt = _buildLedger is null ? null : new WorkerBuildReceiptObservation(_buildLedger);
        var publication = WorkerBuildOutputPublication.SkippedCompilerFailed;
        TreeBuildOutputRestore? outputRestore = null;
        long? outputStoreMaxBytes = null;
        var terminalSafe = true;
        var policyDigest = "unavailable";
        string? policyError = null;
        try { policyDigest = _structural.PolicyDigest(root); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { policyError = error.Message; }
        try
        {
            Advance(WorkerBuildPhase.Authorized);
            var owner = new GoalEvidenceOperationOwner(WorkerBuildInvocationOperations.OperationName, _host.Pid, invocation.Id);
            Save(invocation with { LeaseOwner = owner.Serialize() });
            Advance(WorkerBuildPhase.WaitingForCustody);
            while (custody is null)
            {
                CheckCurrent();
                var current = _operations.Load(_reference.GoalId);
                var begin = new GoalEvidenceOperationCoordinator(new ReconcileSweepRemediationStore(_reference.StatePath),
                    _reference.ExecutionDirectory, TimeSpan.FromMinutes(10), () => _time.GetUtcNow(),
                    () => _host.Pid, () => invocation.Id, () => _host.StartedAt, new ConductLockPidProbe())
                    .TryBegin(current.GetGoal(new GoalId(_reference.GoalId)), WorkerBuildInvocationOperations.OperationName);
                custody = begin.Scope;
                if (custody is null) stop.Token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(100));
            }
            Advance(WorkerBuildPhase.CustodyAcquired);
            Advance(WorkerBuildPhase.WaitingForBuildSlot);
            var environment = DotnetBuildEnvironmentManager.CreateAttempt(new GoalId(invocation.GoalId),
                "worker-host-" + invocation.Id, storageRoot: _storageRoot, repositoryRoot: root) with
            {
                HolderLabel = $"worker-build:goal-{invocation.GoalId[..8]}:role-{task.RequiredRole}:task-{invocation.TaskId[..8]}",
                TreeReference = invocation.TreeDigest
            };
            var claimant = new BuildPermitClaimant($"worker-build:goal-{invocation.GoalId}:invocation-{invocation.Id}",
                BuildPermitClaimantKind.WorkerBuild, Environment.ProcessId, OwnerBound: true);
            var acquisition = DotnetBuildEnvironmentManager.TryAcquireFirstAvailableBuildPermit(environment,
                invocation.Deadline - _time.GetUtcNow(), stop.Token,
                onWait: () => Advance(WorkerBuildPhase.WaitingForBuildSlot), timeProvider: _time,
                claimant: claimant, slotWait: BuildSlotWaitConductEvents.CreateObservation(_conductEvents, invocation.GoalId,
                    BuildSlotRequesterKind.WorkerBuild, claimant.Key, queueDeadline.Token, lifetime));
            if (acquisition is not DotnetBuildLeaseAcquisition.Acquired) CheckCurrent();
            if (acquisition is DotnetBuildLeaseAcquisition.SlotsBusy)
            {
                Complete(WorkerBuildOutcome.CapacityBeforeStart, null, "Host build-slot acquisition ended before process launch.");
            }
            else if (acquisition is not DotnetBuildLeaseAcquisition.Acquired acquired)
            {
                Complete(WorkerBuildOutcome.ApparatusFailure, null, "Host build-slot acquisition was blocked by apparatus.");
            }
            else
            {
                slot = acquired.Lease;
                Advance(WorkerBuildPhase.BuildSlotAcquired);
                stop = compileStop;
                queueDeadline.CancelAfter(Timeout.InfiniteTimeSpan);
                var remaining = invocation.Observations.Last(o => o.Phase == WorkerBuildPhase.BuildSlotAcquired).At + budget.Budget - _time.GetUtcNow();
                if (remaining <= TimeSpan.Zero) compileDeadline.Cancel();
                else compileDeadline.CancelAfter(remaining);
                CheckCurrent();
                var logRoot = Path.Combine(slot.Environment.ArtifactsPath, "worker-host-builds", invocation.Id);
                Directory.CreateDirectory(logRoot);
                // Exec adds MSBuildTemp<user>/tmp<guid>.exec.cmd beneath TEMP. cmd.exe
                // cannot execute that batch file beyond MAX_PATH, even when .NET can
                // create it. Keep invocation isolation without nesting below the logs.
                var tempRoot = Path.Combine(slot.Environment.ArtifactsPath, "tmp", invocation.Id);
                Directory.CreateDirectory(tempRoot);
                var (outputPlan, ineligiblePublication) = PlanOutputPublication(slot.Environment, tempRoot);
                var gcEnvironment = BuildGcEnvironment.ForStatePath(_reference.StatePath);
                var compiler = BuildStartInfo(root, targets[0], request.Configuration, slot.Environment.Arguments, tempRoot, gcEnvironment);
                TreeBuildOutputStore? outputStore = null;
                TreeBuildOutputIdentity? outputIdentity = null;
                var workerOutputFiles = new HashSet<string>(PathComparer);
                if (outputPlan is not null)
                {
                    Directory.CreateDirectory(outputPlan.Environment.ArtifactsPath);
                    (outputStore, outputIdentity, ineligiblePublication) = PrepareOutputReuse(outputPlan, compiler, workerOutputFiles);
                }
                if (outputRestore is { Hit: true } && outputIdentity is not null)
                {
                    CheckCurrent();
                    Complete(WorkerBuildOutcome.Success, null, "Host restored verified tree outputs without starting a compiler.",
                        new(BuildReceipt.Digest(invocation.TreeDigest), TreeBuildOutputStore.IdentityKey(outputIdentity)));
                    publication = WorkerBuildOutputPublication.SkippedAlreadyStored;
                }
                else
                {
                    if (task.LastDispatch.SandboxLowIntegrity)
                    {
                        var labeling = new IcaclsIntegrityLabeler().SetIntegrityWithDiagnostics(
                            slot.Environment.ArtifactsPath, "(OI)(CI)L", recursive: true);
                        if (!labeling.Succeeded)
                            throw new UnauthorizedAccessException($"Host compiler output LowIL preparation failed. {labeling.Diagnostic}");
                        CheckCurrent();
                        var prefetch = _nuGetPrefetch.Run(root, scope.Projects, slot.Environment.ArtifactsPath, logRoot, stop.Token,
                            () => CheckCurrent(validateCandidate: false));
                        if (prefetch.Failure is { } prefetchFailure)
                            Complete(WorkerBuildOutcome.ApparatusFailure, null, prefetchFailure);
                    }
                    foreach (var project in targets)
                    {
                        if (invocation.IsTerminal) break;
                        CheckCurrent();
                        Advance(WorkerBuildPhase.PreparingLaunch);
                        var compilerEnvironment = outputPlan is { IsSolution: false }
                            ? outputPlan.Environment : slot.Environment;
                        var info = BuildStartInfo(root, project, request.Configuration, compilerEnvironment.Arguments, tempRoot, gcEnvironment);
                        if (_launchOverride is { } launchOverride) info = launchOverride(project, info);
                        terminalSafe = false;
                        var stdoutPath = Path.Combine(logRoot, $"{invocation.Children?.Count ?? 0}.out.log");
                        var stderrPath = Path.Combine(logRoot, $"{invocation.Children?.Count ?? 0}.err.log");
                        child = OwnedProcessGroup.StartSuspendedContainedWithFileCapture(info, stdoutPath, stderrPath);
                        var read = child.ReadLifecycleIdentity(child.Process.Id);
                        if (read.Status != ProcessInspectionStatus.Available || read.StartedAt is not { } at ||
                            string.IsNullOrWhiteSpace(read.ExecutablePath))
                            throw new UnauthorizedAccessException("Owned compiler process identity unavailable.");
                        var identity = new WorkerBuildProcess(child.Process.Id, at, read.ExecutablePath);
                        exits.Add(null);
                        Save(invocation with { Children = (invocation.Children ?? []).Append(identity).ToArray() });
                        Advance(WorkerBuildPhase.ChildRegistered);
                        var started = child;
                        qos = BuildLaunchQosSweep.Begin("worker-build", _reference.StatePath, invocation.GoalId,
                            started.Process.Id, _ => started.Group.TryGetActiveProcessIds(out var ids) ? ids : null,
                            _executionQosSetter, _executionQosInterval);
                        if (task.LastDispatch.SandboxLowIntegrity) child.LowerIntegrityBeforeResume();
                        TaskIntentAdmission.ExecuteAuthorized(_reference.Admission!, "worker-build:" + invocation.Id + ":" + identity.Pid, () =>
                        {
                            // Already inside the admission checkpoint. A nested checkpoint could
                            // wait while retaining the outer mutex and prevent intent resolution.
                            CheckWorkerCurrent();
                            // No user code executes before durable registration and this canonical/source check.
                            child.Resume();
                            Advance(WorkerBuildPhase.CompilerStarted);
                        });
                        while (!child.WaitForOwnedExit(TimeSpan.FromMilliseconds(100))) CheckCurrent(validateCandidate: false);
                        var exit = child.TryReadOwnedExitCode() ?? throw new InvalidOperationException("Owned compiler exit was not observed.");
                        exits[^1] = exit;
                        buildReceipt?.Capture(child.Group);
                        if (!child.Group.TerminateAndConfirmEmpty(TimeSpan.FromSeconds(10)))
                            throw new InvalidOperationException("Owned compiler descendants did not become terminal.");
                        terminalSafe = true;
                        qos?.Dispose();
                        qos = null;
                        child.Dispose();
                        child = null;
                        if (exit != 0)
                        {
                            restoreFailure = WorkerBuildRestoreFailureReader.Read(stdoutPath, stderrPath);
                            failedLogs = (stdoutPath, stderrPath);
                            compilerErrors = WorkerBuildLogErrorReader.Read([stdoutPath, stderrPath]);
                        }
                        CheckCurrent();
                        if (exit != 0) { CompleteDecision(StopCause.None); break; }
                    }
                    if (!invocation.IsTerminal) CompleteDecision(StopCause.None);
                    if (invocation.Outcome == WorkerBuildOutcome.Success)
                        publication = outputPlan is not null && outputIdentity is not null && outputStore is not null
                            ? PublishOutputs(outputPlan, compiler, logRoot, outputStore, outputIdentity, workerOutputFiles)
                            : ineligiblePublication;
                }
            }
        }
        catch (OperationCanceledException)
        {
            StopChild();
            CompleteDecision(lifetime.IsCancellationRequested ? StopCause.LifetimeEnded
                : !WorkerBuildInvocationOperations.IsExactProcessAlive(worker) ? StopCause.WorkerExited
                : stopCause == StopCause.DispatchCancelled ? stopCause
                : stop == compileStop && compileDeadline.IsCancellationRequested ? StopCause.CompileDeadline
                : stop == queueStop && queueDeadline.IsCancellationRequested ? StopCause.QueueDeadline : stopCause);
        }
        catch (TaskIntentDispatchSuppressedException)
        {
            StopChild();
            CompleteDecision(StopCause.DispatchCancelled);
        }
        catch (WorkerBuildCandidateChangedException)
        {
            StopChild();
            Complete(WorkerBuildOutcome.StaleCandidate, null, "Candidate content or project scope changed before launch/completion.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            StopChild();
            if (journalFailed) throw;
            Complete(WorkerBuildOutcome.ApparatusFailure, null, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            qos?.Dispose();
            buildReceipt?.Record(invocation, invocation.Outcome == WorkerBuildOutcome.StaleCandidate
                ? WorkerBuildOutputPublication.SkippedCandidateChanged : publication,
                invocation.Outcome == WorkerBuildOutcome.StaleCandidate ? null : outputRestore, outputStoreMaxBytes, budget);
            if (terminalSafe)
            {
                child?.Dispose();
                slot?.Dispose();
                slot = null;
                compileDeadline.CancelAfter(Timeout.InfiniteTimeSpan);
                queueDeadline.CancelAfter(Timeout.InfiniteTimeSpan);
                stop = queueStop;
                if (invocation.IsTerminal)
                {
                    try
                    {
                        if (!journalFailed)
                        {
                            var structural = invocation.Outcome != WorkerBuildOutcome.Success
                                ? _structural.Skipped(invocation, policyDigest, "Structural evaluation skipped after unsuccessful compilation.")
                                : policyError is not null ? _structural.Unavailable(invocation, policyDigest, policyError)
                                : _structural.Run(invocation, policyDigest, () => CheckCurrent(), lifetime);
                            Save(invocation with { StructuralCheck = structural });
                        }
                    }
                    finally
                    {
                        if (invocation.Outcome == WorkerBuildOutcome.Success) custody?.Complete(invocation.Id);
                        else custody?.Abort(invocation.Id);
                        custody?.Dispose();
                        if (!journalFailed) Save(invocation with { CustodyReleased = true });
                    }
                }
            }
            else
            {
                if (child is not null) _unresolved.Add(child);
                if (slot is not null) _unresolved.Add(slot);
                if (custody is not null) _unresolved.Add(custody);
            }
            // Unknown termination must keep the obligation/custody; no retry or force unlock.
        }
        return new(invocation.Id, invocation.Outcome, invocation.Diagnostic, invocation.CompilerExitCode, invocation.StructuralCheck);

        (OutputPublicationPlan? Plan, string Refusal) PlanOutputPublication(DotnetBuildEnvironment environment, string tempRoot)
        {
            try
            {
                var workerTargets = targets.Select(target => Path.GetFullPath(target, root)).ToArray();
                var manifest = GoalAcceptanceVerifier.AcceptanceManifest.Load(root, changedFiles: null,
                    projectHomeDirectory: _reference.StructuralPolicy?.ProjectHomeDirectory);
                var phase = CreateBuildPhase(manifest.Checks);
                var acceptanceTarget = ResolveBuildTarget(phase);
                var isSolution = Path.GetExtension(acceptanceTarget) is ".sln" or ".slnx";
                var testTargets = manifest.Checks
                    .Where(check => check.Type.Equals("dotnet-test", StringComparison.OrdinalIgnoreCase) &&
                        check.Project is { Length: > 0 })
                    .Select(check => Path.GetFullPath(check.Project!, root));
                if (!testTargets.Any(target => workerTargets.Contains(target, PathComparer) ||
                    (isSolution && PathComparer.Equals(target, acceptanceTarget))))
                    return (null, WorkerBuildOutputPublication.SkippedNoMatchingAcceptanceCheck);
                if (acceptanceTarget is null || !File.Exists(acceptanceTarget))
                    return (null, WorkerBuildOutputPublication.SkippedAcceptanceTargetDiffers);
                if (!isSolution && (workerTargets.Length != 1 || !PathComparer.Equals(workerTargets[0], acceptanceTarget)))
                    return (null, WorkerBuildOutputPublication.SkippedAcceptanceTargetDiffers);

                // Acceptance may supply global properties the worker did not build with.
                var configuration = $"-p:Configuration={request.Configuration}";
                var analyzerProperties = AcceptanceCheckCommandBuilder.AnalyzersOffBuildProperties;
                var properties = DotnetBaseBuildCacheIdentityResolver.EvaluationArguments(phase.BuildArguments, []);
                if (properties is null || properties.Any(property => property != configuration &&
                    property != "-p:BuildInParallel=false" && !analyzerProperties.Contains(property, StringComparer.Ordinal)))
                    return (null, WorkerBuildOutputPublication.SkippedIdentityIncomplete);

                // The goal lease can preserve previous outputs. Publish from an invocation-owned directory.
                var freshEnvironment = environment.DeriveArtifactsPath(Path.Combine(tempRoot, "out"));
                return (new(phase.BuildArguments, freshEnvironment, manifest.ToolHomes, workerTargets, acceptanceTarget, isSolution), "");
            }
            catch (MissingAcceptanceManifestException)
            {
                return (null, WorkerBuildOutputPublication.SkippedIdentityIncomplete);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                return (null, WorkerBuildOutputPublication.PublishFailed);
            }

            DotnetTestBuildPhase CreateBuildPhase(IReadOnlyList<GoalAcceptanceVerifier.AcceptanceManifestCheck> checks) =>
                AcceptanceDotnetBuildPhase.WithoutAnalyzers(AcceptanceDotnetBuildPhase.Create(
                    root, checks, changedFiles: null, PolicyShardPlan.NotApplicable("focused evidence"), _ => null));

            string? ResolveBuildTarget(DotnetTestBuildPhase phase) =>
                phase.BuildArguments.ElementAtOrDefault(2) is { Length: > 0 } argument &&
                !argument.StartsWith('-') && !argument.StartsWith('@') ? Path.GetFullPath(argument, root) : null;
        }

        (TreeBuildOutputStore? Store, TreeBuildOutputIdentity? Identity, string Refusal) PrepareOutputReuse(
            OutputPublicationPlan plan, ProcessStartInfo compiler, HashSet<string> workerOutputFiles)
        {
            try
            {
                CheckCurrent();
                if (plan.IsSolution && !SolutionContainsWorkerTargets(plan, compiler))
                    return (null, null, WorkerBuildOutputPublication.SkippedAcceptanceTargetDiffers);

                var identity = TreeBuildOutputIdentityResolver.ResolveAsync(plan.BuildArguments, plan.Environment, root,
                    plan.ToolHomes, stop.Token, _runOutputIdentityProbe).GetAwaiter().GetResult();
                if (identity is not { IsComplete: true } ||
                    !string.Equals(identity.Configuration, request.Configuration, StringComparison.OrdinalIgnoreCase))
                {
                    outputRestore = new(TreeBuildOutputRefusal.IdentityIncomplete);
                    return (null, null, WorkerBuildOutputPublication.SkippedIdentityIncomplete);
                }

                var prefix = Path.TrimEndingDirectorySeparator(plan.Environment.ArtifactsPath) + Path.DirectorySeparatorChar;
                foreach (var target in plan.WorkerTargets)
                {
                    if (!MatchesWorkerCompiler(target, plan, compiler, identity, out var targetPath))
                    {
                        outputRestore = new(TreeBuildOutputRefusal.IdentityIncomplete);
                        return (null, null, WorkerBuildOutputPublication.SkippedIdentityIncomplete);
                    }

                    // Solution membership alone does not prove that this configuration built the worker target.
                    if (string.IsNullOrWhiteSpace(targetPath) || !Path.IsPathFullyQualified(targetPath))
                        throw new WorkerBuildTargetOutputsMissingException();
                    var fullPath = Path.GetFullPath(targetPath);
                    if (!fullPath.StartsWith(prefix, PathComparison) || !workerOutputFiles.Add(fullPath[prefix.Length..]))
                        throw new WorkerBuildTargetOutputsMissingException();
                }

                if (_resolveOutputStore(root) is not { } store)
                {
                    outputRestore = new(TreeBuildOutputRefusal.NotAttempted,
                        Detail: TreeBuildOutputNotAttemptedReason.Detail(TreeBuildOutputNotAttemptedReason.NoStore));
                    return (null, null, WorkerBuildOutputPublication.PublishFailed);
                }
                CheckCurrent();
                outputStoreMaxBytes = store.ByteBudget;
                outputRestore = store.TryRestore(BuildReceipt.Digest(invocation.TreeDigest), identity,
                    plan.Environment.ArtifactsPath, stop.Token, staged =>
                    {
                        CheckCurrent();
                        if (!HasWorkerOutputs(staged, workerOutputFiles))
                            throw new WorkerBuildTargetOutputsMissingException();
                    }, () => CheckCurrent());
                return (store, identity, "");
            }
            catch (WorkerBuildTargetOutputsMissingException)
            {
                outputRestore = new(TreeBuildOutputRefusal.NotAttempted, Detail: "target-outputs-missing");
                return (null, null, WorkerBuildOutputPublication.SkippedAcceptanceTargetDiffers);
            }
            catch (Exception error) when (TreeBuildOutputStore.IsCacheFailure(error) ||
                error is ArgumentException or System.ComponentModel.Win32Exception)
            {
                outputRestore = new(TreeBuildOutputRefusal.CacheIoFailure, Detail: error.GetType().Name);
                return (null, null, WorkerBuildOutputPublication.PublishFailed);
            }
        }

        string PublishOutputs(OutputPublicationPlan plan, ProcessStartInfo compiler, string logRoot,
            TreeBuildOutputStore store, TreeBuildOutputIdentity identity, IReadOnlySet<string> workerOutputFiles)
        {
            try
            {
                CheckCurrent();
                if (plan.IsSolution)
                {
                    if (_reference.DeferWorkerSolutionPublication)
                        return WorkerBuildOutputPublication.DeferredToConsumer;
                    if (RunAcceptanceTargetBuild(plan, compiler, logRoot) != 0)
                        return WorkerBuildOutputPublication.PublishFailed;
                }

                CheckCurrent();
                if (!HasWorkerOutputs(plan.Environment.ArtifactsPath, workerOutputFiles))
                    return WorkerBuildOutputPublication.SkippedAcceptanceTargetDiffers;
                return store.Publish(BuildReceipt.Digest(invocation.TreeDigest), identity, plan.Environment.ArtifactsPath,
                    stop.Token, () => CheckCurrent())
                    ? WorkerBuildOutputPublication.Published : WorkerBuildOutputPublication.PublishFailed;
            }
            catch (WorkerBuildCandidateChangedException)
            {
                return WorkerBuildOutputPublication.SkippedCandidateChanged;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                return WorkerBuildOutputPublication.PublishFailed;
            }
        }

        bool SolutionContainsWorkerTargets(OutputPublicationPlan plan, ProcessStartInfo compiler)
        {
            var listing = RunCompilerProbe(["sln", plan.Target, "list"], compiler);
            var lines = listing?.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (lines is not { Length: > 2 } || !lines[1].All(character => character == '-')) return false;

            var solutionProjects = lines.Skip(2).Select(project => Path.GetFullPath(
                project.Replace('\\', Path.DirectorySeparatorChar), Path.GetDirectoryName(plan.Target)!)).ToHashSet(PathComparer);
            return plan.WorkerTargets.All(solutionProjects.Contains);
        }

        int RunAcceptanceTargetBuild(OutputPublicationPlan plan, ProcessStartInfo compiler, string logRoot)
        {
            CheckCurrent();
            var info = new ProcessStartInfo(compiler.FileName) { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true };
            CopyCompilerEnvironment(compiler, info);
            foreach (var argument in AcceptanceCheckCommandBuilder.WithBuildEnvironmentArguments(plan.BuildArguments, plan.Environment).Skip(1))
                info.ArgumentList.Add(argument);
            if (_launchOverride is { } launchOverride) info = launchOverride(plan.Target, info);

            // The worker invocation already records the scoped compiler result. Keep the supplemental
            // process in a contained job and retain custody until its termination is confirmed.
            child = OwnedProcessGroup.StartSuspendedContainedWithFileCapture(info,
                Path.Combine(logRoot, "acceptance-target.out.log"), Path.Combine(logRoot, "acceptance-target.err.log"));
            terminalSafe = false;
            try
            {
                var started = child;
                qos = BuildLaunchQosSweep.Begin("worker-build", _reference.StatePath, invocation.GoalId,
                    started.Process.Id, _ => started.Group.TryGetActiveProcessIds(out var ids) ? ids : null,
                    _executionQosSetter, _executionQosInterval);
                if (task.LastDispatch.SandboxLowIntegrity) child.LowerIntegrityBeforeResume();
                TaskIntentAdmission.ExecuteAuthorized(_reference.Admission!, "worker-build:" + invocation.Id + ":" + child.Process.Id, () =>
                {
                    CheckWorkerCurrent();
                    child.Resume();
                });
                while (!child.WaitForOwnedExit(TimeSpan.FromMilliseconds(100))) CheckCurrent(validateCandidate: false);
                return child.TryReadOwnedExitCode() ?? throw new InvalidOperationException("Owned compiler exit was not observed.");
            }
            finally
            {
                StopChild();
                qos = null;
                child.Dispose();
                child = null;
            }
        }

        bool MatchesWorkerCompiler(string target, OutputPublicationPlan plan, ProcessStartInfo compiler,
            TreeBuildOutputIdentity identity, out string? targetPath)
        {
            // The worker starts an absolute executable, while the acceptance probe resolves dotnet on its own.
            string[] command = ["msbuild", target, $"-p:Configuration={request.Configuration}",
                "-p:BuildInParallel=false", "-p:UseSharedCompilation=false",
                .. AcceptanceCheckCommandBuilder.AnalyzersOffBuildProperties, $"-p:ArtifactsPath={plan.Environment.ArtifactsPath}",
                "-getProperty:Configuration,NETCoreSdkVersion,TargetPath", "-nologo"];
            targetPath = null;
            return RunCompilerProbe(command, compiler) is { } output &&
                TreeBuildOutputIdentityResolver.MatchesCompilerProperties(output, identity, out targetPath);
        }

        string? RunCompilerProbe(string[] command, ProcessStartInfo compiler)
        {
            var probe = _runOutputIdentityProbe?.Invoke(command, stop.Token) ??
                TreeBuildOutputIdentityResolver.RunDotnetProbeAsync(compiler.FileName, command, root, stop.Token, start =>
                    CopyCompilerEnvironment(compiler, start));
            return probe.GetAwaiter().GetResult();
        }

        void Save(WorkerBuildInvocation next)
        {
            next = next with { Version = invocation.Version + 1 };
            invocation.RequireSuccessor(next);
            try
            {
                invocation = _journal.WithTaskLock(() =>
                {
                    WorkerBuildInvocationJournal.Append(journalPath, next, invocation.Version);
                    return next;
                });
            }
            catch
            {
                journalFailed = true;
                throw;
            }
            _observe?.Invoke(invocation);
        }
        void Advance(WorkerBuildPhase phase) => Save(invocation with
        { Observations = invocation.Observations.Append(new(phase, _time.GetUtcNow())).ToArray() });
        void CompleteDecision(StopCause cause)
        {
            var result = Decide(invocation.Observations, targets, exits, cause, budget.Budget, _time.GetUtcNow(),
                worker.Pid, restoreFailure, budget.Derivation);
            var diagnostic = compilerErrors is { Total: > 0 }
                ? result.Diagnostic + Environment.NewLine + compilerErrors.Format(10)
                : result.Diagnostic;
            if (failedLogs is { } logs)
                diagnostic += Environment.NewLine + $"worker build logs: stdout={logs.Stdout}; stderr={logs.Stderr}";
            Complete(result.Outcome, result.CompilerExitCode, diagnostic);
        }
        void Complete(WorkerBuildOutcome outcome, int? exit, string diagnostic, WorkerBuildRestoredEntry? restoredEntry = null)
        {
            if (!terminalSafe) throw new InvalidOperationException("Compiler termination is unconfirmed; terminal obligation retained.");
            if (invocation.IsTerminal) return;
            var at = _time.GetUtcNow();
            var observations = restoredEntry is null ? invocation.Observations :
                invocation.Observations.Append(new(WorkerBuildPhase.OutputsRestored, at, restoredEntry));
            Save(invocation with { Outcome = outcome, CompilerExitCode = exit, Diagnostic = diagnostic,
                Observations = observations.Append(new(WorkerBuildPhase.Completed, at)).ToArray() });
        }
        void CheckCurrent(bool validateCandidate = true)
        {
            TaskIntentAdmission.ExecuteAuthorized(_reference.Admission!, "worker-build-lifetime:" + invocation.Id, () => { });
            CheckWorkerCurrent(validateCandidate);
        }
        void CheckWorkerCurrent(bool validateCandidate = true)
        {
            stop.Token.ThrowIfCancellationRequested();
            if (!WorkerBuildInvocationOperations.IsExactProcessAlive(worker)) throw new OperationCanceledException("Worker exited.");
            var latestKernel = _operations.Load(_reference.GoalId);
            if (latestKernel.GetTask(new GoalId(_reference.GoalId), new TaskId(_reference.TaskId)).Status == WorkTaskStatus.Cancelled)
            { stopCause = StopCause.DispatchCancelled; throw new OperationCanceledException("Dispatch cancelled."); }
            var latest = WorkerBuildInvocationOperations.RequireOrigin(latestKernel, _reference, _host, true);
            if (!validateCandidate) return;

            var available = WorktreeTreeDigest.TryCompute(root, out var currentDigest, out var currentReason, out var currentFailure);
            if (currentFailure?.ScanDeadline is { } deadline)
                throw new CompletionBuildScanDeadlineException(deadline, WorktreeTreeDigestFailure.WithDetail(currentReason, currentFailure));
            if (!available || currentDigest != invocation.TreeDigest ||
                WorkerBuildProjectScope.Resolve(root, requested,
                    expectedMetadataDigest: latest.LastDispatch!.WorkerBuildScope!.MetadataDigest).Identity != invocation.ScopeIdentity)
                throw new WorkerBuildCandidateChangedException();
        }
        void StopChild()
        {
            qos?.Dispose();
            if (child is null) return;
            var groupTerminal = child.Group.TerminateAndConfirmEmpty(TimeSpan.FromSeconds(10));
            buildReceipt?.Capture(child.Group);
            if (!child.WaitForOwnedExit(TimeSpan.FromSeconds(10)) || !groupTerminal)
                throw new InvalidOperationException("Owned compiler termination is unconfirmed; custody retained.");
            terminalSafe = true;
        }
    }

    private WorkerBuildBudgetSizing.Result ResolveBudget(string root, IReadOnlyList<string> requiredProjects)
    {
        if (_budgetOverride is { } budget) return WorkerBuildBudgetSizing.Override(budget);

        var floor = OrchestratorBuildEvidenceCheck.DefaultTimeout;
        if (_buildLedger is not null)
        {
            try
            {
                var lines = SharedJsonlFile.ReadLines(BuildReceiptLedger.ResolveStorePath(root));
                return WorkerBuildBudgetSizing.Size(requiredProjects, lines, floor, WorkerBuildBudgetSizing.Ceiling);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                try { Console.Error.WriteLine("warning: build receipt ledger read skipped: " + failure.GetType().Name); }
                catch (IOException) { /* Diagnostics cannot change build results. */ }
            }
        }
        return WorkerBuildBudgetSizing.Size(requiredProjects, [], floor, WorkerBuildBudgetSizing.Ceiling);
    }

    private static void CopyCompilerEnvironment(ProcessStartInfo compiler, ProcessStartInfo start)
    {
        start.Environment.Clear();
        foreach (var (name, value) in compiler.Environment) start.Environment[name] = value;
    }

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly StringComparer PathComparer = StringComparer.FromComparison(PathComparison);

    private static bool HasWorkerOutputs(string artifactsPath, IReadOnlySet<string> files) =>
        files.All(file => File.Exists(Path.Combine(artifactsPath, file)));

    private sealed record OutputPublicationPlan(string[] BuildArguments, DotnetBuildEnvironment Environment,
        IReadOnlyList<DeclaredToolHome> ToolHomes, string[] WorkerTargets, string Target, bool IsSolution);

    private sealed class WorkerBuildTargetOutputsMissingException : Exception;

    internal static ProcessStartInfo BuildStartInfo(string root, string project, string configuration,
        IReadOnlyList<string> isolatedArguments, string temporaryDirectory,
        IReadOnlyDictionary<string, string>? gcEnvironment = null, Func<string, string?>? readVariable = null)
    {
        readVariable ??= Environment.GetEnvironmentVariable;
        var executable = Environment.ProcessPath;
        if (executable is null || !Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root };
        info.Environment.Clear();
        foreach (var name in new[] { "SystemRoot", "WINDIR", "PATH", "PATHEXT", "USERPROFILE", "LOCALAPPDATA", "APPDATA", "ProgramFiles", "ProgramFiles(x86)", "DOTNET_ROOT", "NUGET_PACKAGES", "SSL_CERT_FILE" })
            if (readVariable(name) is { } value) info.Environment[name] = value;
        info.Environment[AcceptanceTempRootNames.NuGetPackagesVariable] = AcceptanceTempRootNames.ResolveNuGetPackagesFolder(readVariable(AcceptanceTempRootNames.NuGetPackagesVariable));
        info.Environment["TEMP"] = temporaryDirectory;
        info.Environment["TMP"] = temporaryDirectory;
        info.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        DotnetChildProfileEnvironment.Apply(info.Environment);
        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        info.Environment["MCG_ORCHESTRATOR_REPOSITORY_ROOT"] = root;
        if (gcEnvironment is not null) BuildGcEnvironment.Apply(info.Environment, gcEnvironment);
        foreach (var argument in new[] { "build", Path.Combine(root, project), "--nologo", "--configuration", configuration,
            "--verbosity", "minimal", "-maxcpucount:1", "-p:BuildInParallel=false", "-p:UseSharedCompilation=false", "-tl:off" }.Concat(AcceptanceCheckCommandBuilder.AnalyzersOffBuildProperties).Concat(isolatedArguments))
            info.ArgumentList.Add(argument);
        return info;
    }

    internal sealed class WorkerBuildCandidateChangedException : Exception;
}
