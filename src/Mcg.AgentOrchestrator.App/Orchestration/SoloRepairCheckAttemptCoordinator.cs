using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record SoloRepairCheckAttempt(Guid LaunchId, SoloRepairCheckRequest Request,
    string StateDirectory, string ExecutionDirectory, string IntegrationBranch, string? ProjectName,
    SpawnProcessIdentity? Owner = null, string Outcome = "running", string? Detail = null,
    int? StartingProcessId = null, DateTimeOffset? LaunchedAt = null, int? ExitCode = null,
    DateTimeOffset? ExitedAt = null)
{
    public IReadOnlyList<SoloRepairCheckLaunchRecord> PriorLaunches { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SoloRepairCheckBatch? Batch { get; init; }
}

internal readonly record struct SoloRepairCheckLaunch(
    int ProcessId, SpawnProcessIdentity? Identity, Action<Action?>? BeginDrain = null,
    DateTimeOffset? StartedAt = null);

internal sealed class SoloRepairCheckAttemptCoordinator(
    OrchestratorWorkspace workspace,
    DotnetBuildStorageRoot buildStorageRoot,
    Func<string, Guid, SoloRepairCheckLaunch>? launch = null,
    Func<SpawnProcessIdentity, SpawnTrackedProcessStatus>? classifyHolder = null,
    Func<int, bool>? isProcessAbsent = null,
    TimeProvider? clock = null,
    Action<string>? progress = null)
{
    internal const string OwnedProcessSubcommandName = "__solo-repair-check-attempt";
    private const string MetadataFile = "attempt.json";
    private readonly string _root = Path.Combine(workspace.OrchestratorDirectory, "solo-repair-check-attempts");
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Action<string> _progress = progress ?? (line => ConductorBatchLoop.EmitProgress(line));

    internal SoloRepairCheckAttemptCoordinator(OrchestratorWorkspace workspace, DotnetBuildStorageRoot buildStorageRoot,
        Func<string, Guid, SpawnProcessIdentity> launch, Func<SpawnProcessIdentity, SpawnTrackedProcessStatus> classifyHolder)
        : this(workspace, buildStorageRoot, (path, id) =>
        {
            var owner = launch(path, id);
            return new SoloRepairCheckLaunch(owner.ProcessId, owner);
        }, classifyHolder)
    {
    }

    internal void StartOrObserve(SoloBaselineRepairStore store, SoloRepairCheckRequest request, int maxConcurrentChecks,
        GoalId? goalId = null, SoloRepairBypassSeniority? bypassSeniority = null) =>
        StartOrObserve(store, [request], batch: null, maxConcurrentChecks, goalId, bypassSeniority);

    internal void StartOrObserve(SoloBaselineRepairStore store, SoloRepairCheckBatch batch, int maxConcurrentChecks,
        SoloRepairBypassSeniority? bypassSeniority = null) =>
        StartOrObserve(store, batch.Members.Select(member => member.Request).ToArray(), batch, maxConcurrentChecks,
            new GoalId(batch.GoalId), bypassSeniority);

    private void StartOrObserve(SoloBaselineRepairStore store, IReadOnlyList<SoloRepairCheckRequest> requests,
        SoloRepairCheckBatch? batch, int maxConcurrentChecks, GoalId? goalId, SoloRepairBypassSeniority? bypassSeniority)
    {
        // Serialize member admission and process publication, including across conductors.
        using var admission = StorageRetentionMaintenance.TryAcquireAttemptWriterLease(
            Path.Combine(_root, ".admission"), TimeSpan.Zero);
        if (admission is null) return;

        var attempts = InspectAttempts().ToArray();
        var owned = attempts.Where(item => item.Live && item.Attempt is not null)
            .SelectMany(item => Members(item.Attempt!)).Select(member => member.Key).ToHashSet(StringComparer.Ordinal);
        var eligible = requests.Where(request => !owned.Contains(request.Key) &&
            store.ReadVerifiedCheck(request.Key, request.ProofIdentity) is null).ToArray();
        if (eligible.Length == 0) return;

        // A failed child may have staged member results before cleanup or completion failed.
        var identities = eligible.ToLookup(request => request.Key, request => request.ProofIdentity, StringComparer.Ordinal);
        foreach (var item in attempts.Where(item => !item.Live && item.Attempt?.Outcome == "failed"))
        {
            var priorMembers = Members(item.Attempt!).ToArray();
            if (priorMembers.FirstOrDefault(member => identities[member.Key].Contains(member.ProofIdentity)) is { } failed &&
                priorMembers.All(member => store.ReadCheckExecution(member.Key) is null &&
                    store.ReadVerifiedCheck(member.Key, member.ProofIdentity) is null))
                throw new InvalidOperationException($"Solo repair check {failed.Key} failed to execute. {item.Attempt!.Detail}");
        }

        var live = attempts.Count(item => item.Live);
        var reservedSlotGoal = live == maxConcurrentChecks && goalId is not null && bypassSeniority?.GoalId == goalId
            ? goalId
            : null;
        if (live >= maxConcurrentChecks && reservedSlotGoal is null) return;
        eligible = eligible.Where(request => CanAdmit(store, request)).ToArray();
        if (eligible is []) return;

        var request = eligible[0];
        if (batch is not null)
        {
            var keys = eligible.Select(member => member.Key).ToHashSet(StringComparer.Ordinal);
            batch = eligible.Length == 1 ? null : batch with
            {
                Members = batch.Members.Where(member => keys.Contains(member.Request.Key)).ToArray()
            };
        }

        var directory = Path.Combine(_root, SoloBaselineRepairStore.Key(workspace.SqliteStatePath, batch?.Key ?? request.Key));
        using var writer = StorageRetentionMaintenance.TryAcquireAttemptWriterLease(directory, TimeSpan.Zero);
        if (writer is null) return;

        var path = Path.Combine(directory, MetadataFile);
        var prior = Read(path);
        if (HasLiveOwner(prior)) return;

        Directory.CreateDirectory(directory);
        var attempt = new SoloRepairCheckAttempt(Guid.NewGuid(), request, workspace.OrchestratorDirectory,
            workspace.ExecutionDirectory, workspace.IntegrationBranch, OwnedChildWorkspaceResolver.RecordedProjectName(workspace))
        {
            Batch = batch,
            PriorLaunches = prior is null ? [] :
                [.. prior.PriorLaunches, new(prior.LaunchId, prior.LaunchedAt, prior.ExitCode, prior.ExitedAt)]
        };
        Save(path, attempt);
        SoloRepairCheckLaunch started;
        try
        {
            started = (launch ?? LaunchOwnedProcess)(path, attempt.LaunchId);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            Save(path, attempt with { Outcome = "launch-failed", Detail = ex.Message });
            return;
        }
        try
        {
            Save(path, attempt with
            {
                Owner = started.Identity,
                StartingProcessId = started.Identity is null ? started.ProcessId : null,
                LaunchedAt = started.StartedAt ?? _clock.GetUtcNow()
            });
        }
        finally
        {
            // Start observing exit after publishing the PID so even an already exited child can clear it.
            started.BeginDrain?.Invoke(started.Identity is null ? () => ClearExitedStartingProcess(path, attempt.LaunchId) : null);
        }
        if (reservedSlotGoal is { } senior)
            _progress($"REPAIR_CHECK result=launched reason=solo-repair-seniority-reserved-slot goal={senior.Value[..8]} live={live + 1} limit={maxConcurrentChecks}");
    }

    private bool CanAdmit(SoloBaselineRepairStore store, SoloRepairCheckRequest request)
    {
        using var execution = SoloRepairCheckRunner.OpenOwnership(workspace.SqliteStatePath, request.Key);
        if (!SoloRepairCheckRunner.TryTakeOwnership(execution)) return false;
        try { return SoloBaselineRepairTransitions.AdmitsLaunch(store, request.Key, _clock); }
        finally { execution.ReleaseMutex(); }
    }

    private static IEnumerable<SoloRepairCheckRequest> Members(SoloRepairCheckAttempt attempt) =>
        attempt.Batch is { } batch ? batch.Members.Select(member => member.Request) : [attempt.Request];

    internal int CountLiveAttempts() => InspectAttempts().Count(item => item.Live);

    internal bool HasLiveAttemptFor(GoalId goal, Func<SoloRepairCheckRequest, bool> isCurrentRequest)
    {
        if (!Directory.Exists(_root)) return false;
        foreach (var directory in Directory.EnumerateDirectories(_root))
        {
            if (Read(Path.Combine(directory, MetadataFile)) is not { Outcome: "running" } attempt ||
                (attempt.Batch is { } batch && batch.GoalId != goal.Value) ||
                !HasLiveOwner(attempt)) continue;
            if (Members(attempt).Any(isCurrentRequest)) return true;
        }
        return false;
    }

    private IEnumerable<(SoloRepairCheckAttempt? Attempt, bool Live)> InspectAttempts()
    {
        if (!Directory.Exists(_root)) yield break;
        foreach (var directory in Directory.EnumerateDirectories(_root))
        {
            using var writer = StorageRetentionMaintenance.TryAcquireAttemptWriterLease(directory, TimeSpan.Zero);
            var path = Path.Combine(directory, MetadataFile);
            var attempt = Read(path);
            if (attempt is { Outcome: "running", Owner: { } owner })
                ProcessOwnerAccountingJob.ObserveExisting(ProcessOwnerKind.Repair,
                    $"{path}:{attempt.LaunchId:D}", owner.ProcessId);
            yield return (attempt, writer is null || HasLiveOwner(attempt));
        }
    }

    private bool HasLiveOwner(SoloRepairCheckAttempt? attempt)
    {
        if (attempt is not { Outcome: "running" }) return false;
        if (attempt.Owner is { } owner)
            return (classifyHolder?.Invoke(owner) ??
                AcceptanceHolderIdentity.Classify(owner.ProcessId, owner.StartedAt, owner.ImagePath))
                != SpawnTrackedProcessStatus.DeadOrRecycled;

        // A started child can still be waiting for the writer lease. An incomplete identity
        // retains capacity until the child publishes its identity or outcome, or exit is confirmed.
        return attempt.StartingProcessId is { } pid &&
            !(isProcessAbsent ?? AcceptanceHolderIdentity.IsProcessAbsent)(pid);
    }

    internal static int RunOwnedProcess(string metadataPath, Guid launchId)
    {
        try
        {
            return RunAttempt(metadataPath, launchId, attempt => RunCheck(metadataPath, attempt),
                AcceptanceHolderIdentity.Capture(Environment.ProcessId));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    internal static int RunAttempt(string metadataPath, Guid launchId,
        Func<SoloRepairCheckAttempt, SoloRepairCheckReceipt> execute, SpawnProcessIdentity? owner = null,
        TimeProvider? clock = null)
    {
        // A child must still own the published launch when it acquires the writer lease.
        // This also fences a child created just before its parent died recording the PID.
        using var writer = StorageRetentionMaintenance.AcquireAttemptWriterLease(Path.GetDirectoryName(metadataPath)!);
        if (Read(metadataPath) is not { Outcome: "running" } attempt || attempt.LaunchId != launchId)
            return 0;
        if (owner is not null)
        {
            attempt = attempt with { Owner = owner, StartingProcessId = null };
            Save(metadataPath, attempt);
        }

        SoloRepairCheckReceipt receipt;
        try
        {
            receipt = execute(attempt);
        }
        catch (Exception ex)
        {
            Save(metadataPath, attempt with
            {
                Outcome = "failed", Detail = ex.Message, ExitCode = 1,
                ExitedAt = (clock ?? TimeProvider.System).GetUtcNow()
            });
            return 1;
        }
        Save(metadataPath, attempt with
        {
            Outcome = receipt.Outcome == "pending" ? "deferred" : "completed", ExitCode = 0,
            ExitedAt = (clock ?? TimeProvider.System).GetUtcNow()
        });
        return 0;
    }

    private static SoloRepairCheckReceipt RunCheck(string metadataPath, SoloRepairCheckAttempt attempt)
    {
        // The conductor can restart while this process is running. Keep verifier output
        // independent of the parent's startup pipes.
        var directory = Path.GetDirectoryName(metadataPath)!;
        using var stdout = File.AppendText(Path.Combine(directory, "stdout.log"));
        using var stderr = File.AppendText(Path.Combine(directory, "stderr.log"));
        var originalOut = Console.Out;
        var originalError = Console.Error;
        Console.SetOut(stdout);
        Console.SetError(stderr);
        try
        {
            var childWorkspace = OwnedChildWorkspaceResolver.ForSoloRepairCheckAttempt(attempt);
            using var heartbeatOwner = GateHeartbeatOwner.Push(childWorkspace.OrchestratorDirectory);
            var storageRoot = DotnetBuildEnvironmentManager.CaptureStorageRoot();
            var verifier = new GoalAcceptanceVerifier(CrosswalkExecutableComposition.ForProcess, storageRoot,
                childWorkspace.OrchestratorDirectory);
            var store = new SoloBaselineRepairStore(Path.Combine(childWorkspace.OrchestratorDirectory,
                SoloBaselineRepairStore.FileName));
            return ExecuteAttempt(childWorkspace, store, verifier,
                (key, token) => AcquireRepairCheckSlot(attempt, key, storageRoot, token), attempt);
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }

    internal static DotnetBuildEnvironmentLease AcquireRepairCheckSlot(SoloRepairCheckAttempt attempt,
        string requestKey, DotnetBuildStorageRoot storageRoot, CancellationToken cancellationToken)
    {
        var (claimant, holderLabel) = RepairCheckSlotClaim(requestKey);
        var checkoutSha = attempt.Batch is { } batch ? batch.Members[0].Request.CheckoutSha : attempt.Request.CheckoutSha;
        return DotnetBuildEnvironmentManager.AcquireFirstAvailableStableSlotExecutionLock(
            DotnetBuildEnvironmentManager.DefaultSlotBusyPollTimeout, cancellationToken: cancellationToken,
            slotCount: DotnetBuildEnvironmentManager.StableSlotCount, storageRoot: storageRoot,
            holderLabel: holderLabel, claimant: claimant, treeReference: checkoutSha);
    }

    internal static SoloRepairCheckReceipt ExecuteAttempt(OrchestratorWorkspace workspace, SoloBaselineRepairStore store,
        IGoalAcceptanceVerifier verifier, Func<string, CancellationToken, DotnetBuildEnvironmentLease> acquireSlot,
        SoloRepairCheckAttempt attempt) => attempt.Batch is { } batch
        ? SoloRepairCheckRunner.RunBatch(workspace, store, verifier, acquireSlot, batch)
        : SoloRepairCheckRunner.Run(workspace, store, verifier, acquireSlot, attempt.Request);

    internal static (BuildPermitClaimant Claimant, string HolderLabel) RepairCheckSlotClaim(string requestKey)
    {
        var holderLabel = "solo-repair-check:" + requestKey;
        var claimant = new BuildPermitClaimant(holderLabel, BuildPermitClaimantKind.BackgroundRepair,
            Environment.ProcessId, OwnerBound: false);
        return (claimant, holderLabel);
    }

    private SoloRepairCheckLaunch LaunchOwnedProcess(string metadataPath, Guid launchId)
    {
        var executable = Environment.ProcessPath ?? "dotnet";
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = workspace.ExecutionDirectory,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(SoloRepairCheckAttemptCoordinator).Assembly.Location);
        info.ArgumentList.Add(OwnedProcessSubcommandName);
        info.ArgumentList.Add(metadataPath);
        info.ArgumentList.Add(launchId.ToString("D"));
        AcceptanceHermeticEnvironment.ConfigureHermeticVerificationEnvironment(info.Environment, workspace.ExecutionDirectory);
        CrosswalkExecutableComposition.PropagateDataRoot(info.Environment);
        BuildGcEnvironment.Apply(info.Environment, BuildGcEnvironment.ForStatePath(workspace.SqliteStatePath));
        info.Environment[DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable] = buildStorageRoot.RootPath;

        var process = ProcessOwnerAccountingJob.StartSuppressed(info, ProcessOwnerKind.Repair, $"{metadataPath}:{launchId:D}");
        var startedAt = _clock.GetUtcNow();
        var pid = process.Id;
        var identity = AcceptanceHolderIdentity.Capture(pid);
        return new(pid, identity, onExit =>
        {
            _ = DrainAndReleaseAsync(process,
                code => RecordLaunchExit(metadataPath, launchId, code, _clock.GetUtcNow()), onExit);
        }, startedAt);
    }

    private static async Task DrainAndReleaseAsync(HandleListLaunchedProcess process, Action<int> recordExit, Action? onExit)
    {
        using (process)
        {
            try
            {
                process.StandardInput.Close();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception)
            {
                return;
            }

            try
            {
                recordExit(process.ExitCode);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                Console.Error.WriteLine($"Could not read the solo repair check exit code: {ex.Message}");
            }
            finally
            {
                onExit?.Invoke();
            }
        }
    }

    internal static void RecordLaunchExit(string metadataPath, Guid launchId, int exitCode, DateTimeOffset exitedAt)
    {
        try
        {
            using var writer = StorageRetentionMaintenance.AcquireAttemptWriterLease(Path.GetDirectoryName(metadataPath)!);
            if (Read(metadataPath) is not { } attempt || attempt.LaunchId != launchId ||
                (attempt.ExitCode is not null && attempt.ExitedAt is not null))
                return;

            Save(metadataPath, attempt with
            {
                ExitCode = attempt.ExitCode ?? exitCode,
                ExitedAt = attempt.ExitedAt ?? exitedAt
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            Console.Error.WriteLine($"Could not record the solo repair check exit for launch {launchId}: {ex.Message}");
        }
    }

    private static void ClearExitedStartingProcess(string metadataPath, Guid launchId)
    {
        try
        {
            using var writer = StorageRetentionMaintenance.AcquireAttemptWriterLease(Path.GetDirectoryName(metadataPath)!);
            if (Read(metadataPath) is { Outcome: "running", Owner: null, StartingProcessId: not null } attempt &&
                attempt.LaunchId == launchId)
            {
                Save(metadataPath, attempt with { StartingProcessId = null });
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            Console.Error.WriteLine($"Could not release the solo repair check starting PID for launch {launchId}: {ex.Message}");
        }
    }

    private static SoloRepairCheckAttempt? Read(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var attempt = JsonSerializer.Deserialize<SoloRepairCheckAttempt>(stream);
            return attempt is { PriorLaunches: null } ? attempt with { PriorLaunches = [] } : attempt;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return null;
        }
    }

    private static void Save(string path, SoloRepairCheckAttempt attempt)
    {
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(attempt));
        File.Move(temp, path, overwrite: true);
    }
}
