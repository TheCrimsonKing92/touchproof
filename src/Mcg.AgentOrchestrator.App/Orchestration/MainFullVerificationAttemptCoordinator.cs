using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record MainFullVerificationAttempt(
    Guid LaunchId, string RunId, string Commit, int Attempt, string? LastPassed,
    DateTimeOffset StartedAt, DateTimeOffset Deadline, DateTimeOffset ClaimDeadline,
    string ResultPath, string? StateDirectory, string? ProjectName, string? ExecutionDirectory,
    string? IntegrationBranch, SpawnProcessIdentity? Owner = null,
    MainFullVerificationAttemptResult? Termination = null,
    IReadOnlyList<MainVerificationShard>? ShardPlan = null);

internal sealed record MainFullVerificationAttemptResult(
    string RunId, string Commit, int Attempt, MainFullVerificationResult Result, DateTimeOffset CompletedAt);

internal sealed class MainFullVerificationAttemptCoordinator
{
    private sealed record ShardProgress(Guid LaunchId, IReadOnlyList<MainFullVerificationResult> Shards);

    internal const string OwnedProcessSubcommandName = "__main-full-verification-attempt";
    private const string AttemptDirectoryName = "main-full-verification-attempts";
    private const string MissingResult = "child-exited-without-result";
    private const string VerificationTimeout = "verification-timeout";
    internal const string SlotUnavailable = "slot-unavailable";
    internal static readonly TimeSpan AttemptTimeout = TimeSpan.FromHours(3);
    private static readonly TimeSpan ClaimWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan YieldStopTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ChildPollInterval = TimeSpan.FromSeconds(2);
    private readonly string _root;
    private readonly OrchestratorWorkspace? _workspace;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<string, Guid, int>? _launch;
    private readonly Func<int, ProcessInspectionRecord?> _inspect;
    private readonly Func<int, IReadOnlyList<int>> _descendants;
    private readonly Func<int, bool> _stop;
    private readonly Func<int, bool> _stopAndWait;
    private CancellationTokenSource? _localYield;

    internal MainFullVerificationAttemptCoordinator(OrchestratorWorkspace workspace, Func<DateTimeOffset> clock,
        Func<string, Guid, int>? launch = null, Func<int, ProcessInspectionRecord?>? inspect = null,
        Func<int, IReadOnlyList<int>>? descendants = null, Func<int, bool>? stop = null)
        : this(Path.Combine(workspace.OrchestratorDirectory, AttemptDirectoryName), workspace, clock,
            launch ?? ((path, id) => LaunchOwnedProcess(workspace, path, id)),
            inspect, descendants, stop)
    {
    }

    private MainFullVerificationAttemptCoordinator(string root, OrchestratorWorkspace? workspace,
        Func<DateTimeOffset> clock, Func<string, Guid, int>? launch = null,
        Func<int, ProcessInspectionRecord?>? inspect = null, Func<int, IReadOnlyList<int>>? descendants = null,
        Func<int, bool>? stop = null)
    {
        _root = root;
        _workspace = workspace;
        _clock = clock;
        _launch = launch;
        _inspect = inspect ?? (pid => ProcessCommandLines.Snapshot([pid]).Records.GetValueOrDefault(pid));
        _descendants = descendants ?? WorkerProcessJobs.ListLiveDescendantProcessIds;
        _stop = stop ?? WorkerProcessJobs.TryKillOrFallback;
        _stopAndWait = stop ?? (pid => WorkerProcessJobs.TryKillRecordedOwnedChildAndWait(pid, YieldStopTimeout));
    }

    // The delegate-based coordinator can execute a caller-supplied run through the same result protocol.
    internal static MainFullVerificationAttemptCoordinator InProcess(Func<DateTimeOffset> clock) =>
        new(OrchestratorTempRoot.GetPurposeDirectory($"{AttemptDirectoryName}-{Guid.NewGuid():N}"), null, clock);

    internal Task? ActiveExecution { get; private set; }

    // Serialize admission and completion across conductors, including the gap between the
    // admitted database row and the attempt file. The child uses only its own writer lease.
    internal IDisposable? TryAcquireAdmission() =>
        StorageRetentionMaintenance.TryAcquireAttemptWriterLease(_root, TimeSpan.Zero);

    private string MetadataPath(MainFullVerificationRecord record)
    {
        var key = FormattableString.Invariant($"{record.Commit}:{record.Attempt}");
        var directory = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return Path.Combine(_root, directory, "attempt.json");
    }

    internal void Start(MainFullVerificationRecord record, string? lastPassed, MainFullVerificationRun run,
        IReadOnlyList<MainVerificationShard>? plan,
        Action<IReadOnlyList<MainFullVerificationResult>, CancellationToken> observeLocalShards)
    {
        var path = MetadataPath(record);
        var startedAt = record.StartedAt ?? record.AdmittedAt;
        var attempt = new MainFullVerificationAttempt(Guid.NewGuid(), MainFullVerificationRunner.RunId(record.Commit),
            record.Commit, record.Attempt, lastPassed, startedAt, startedAt + AttemptTimeout,
            startedAt + ClaimWindow, Path.Combine(Path.GetDirectoryName(path)!, "result.json"),
            _workspace?.OrchestratorDirectory,
            _workspace is null ? null : OwnedChildWorkspaceResolver.RecordedProjectName(_workspace),
            _workspace?.ExecutionDirectory, _workspace?.IntegrationBranch, ShardPlan: plan);
        try
        {
            using var writer = StorageRetentionMaintenance.AcquireAttemptWriterLease(Path.GetDirectoryName(path)!);
            Save(path, attempt);
        }
        catch
        {
            run.Lease?.Dispose();
            throw;
        }

        if (_launch is null)
        {
            _localYield = new CancellationTokenSource();
            var yielding = _localYield.Token;
            var timeout = CancellationTokenSource.CreateLinkedTokenSource(yielding);
            timeout.CancelAfter(AttemptTimeout);
            ActiveExecution = Task.Run(() =>
            {
                using (timeout)
                {
                    var result = Execute(run, lastPassed, timeout.Token, shards => observeLocalShards(shards, yielding));
                    Publish(path, attempt, result, _clock(), yielding);
                }
            });
            return;
        }

        // The conductor's reservation is a capacity probe. The child takes its own slot.
        run.Lease?.Dispose();
        try
        {
            if (_launch(path, attempt.LaunchId) > 0) return;
            Console.Error.WriteLine($"Main full verification launch returned no process id for {path}");
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Main full verification launch failed for {path}: {ex.Message}");
        }

        using var failedLaunchWriter = StorageRetentionMaintenance.AcquireAttemptWriterLease(Path.GetDirectoryName(path)!);
        if (Read<MainFullVerificationAttempt>(path) is { Owner: null, Termination: null } pending)
            Terminate(path, pending, new("incomplete", "launch-failed", FromRunException: true), _clock());
    }

    // A null observation keeps the admission active. All terminal decisions are fenced under
    // the writer lease so a child cannot claim or publish just after a missing-result decision.
    internal MainFullVerificationAttemptResult? Observe(MainFullVerificationRecord record,
        out IReadOnlyList<MainFullVerificationResult>? shards)
    {
        shards = null;
        var path = MetadataPath(record);
        using var writer = StorageRetentionMaintenance.TryAcquireAttemptWriterLease(Path.GetDirectoryName(path)!);
        if (writer is null) return null;

        var now = _clock();
        var runId = MainFullVerificationRunner.RunId(record.Commit);
        if (Read<MainFullVerificationAttempt>(path) is not { } attempt ||
            attempt.RunId != runId || attempt.Commit != record.Commit || attempt.Attempt != record.Attempt)
            return new(runId, record.Commit, record.Attempt, new("interrupted", MissingResult), now);

        if (attempt.Termination is { } terminal) return terminal;
        if (ReadPublished(attempt) is { } published) return published;

        if (_localYield?.IsCancellationRequested == true)
            return ActiveExecution is { IsCompleted: true }
                ? Terminate(path, attempt, new(MainFullVerificationResult.Yielded), now) : null;

        if (attempt.ShardPlan is { Count: > 0 } &&
            Read<ShardProgress>(ShardProgressPath(path)) is { } progress && progress.LaunchId == attempt.LaunchId)
            shards = progress.Shards;

        if (attempt.Owner is not { } owner)
        {
            if (_launch is null && ActiveExecution is { IsCompleted: false } && now < attempt.Deadline)
                return null;
            if (_launch is not null && now < attempt.ClaimDeadline && now < attempt.Deadline)
                return null;
        }
        else if (MatchesOwner(path, owner))
        {
            if (now < attempt.Deadline) return null;
            var descendants = _descendants(owner.ProcessId);
            // The PID can be recycled while the tree snapshot is taken.
            if (MatchesOwner(path, owner))
            {
                var stopped = _stop(owner.ProcessId);
                if (!stopped)
                    Console.Error.WriteLine($"Main full verification timeout stop failed for {path}, pid={owner.ProcessId}, descendants={descendants.Count}");
                return Terminate(path, attempt, new("incomplete", VerificationTimeout, Shards: shards), now);
            }
        }

        return Terminate(path, attempt, new("interrupted", MissingResult, Shards: shards), now);
    }

    internal MainFullVerificationAttemptResult? Yield(MainFullVerificationRecord record)
    {
        var path = MetadataPath(record);
        using (var writer = StorageRetentionMaintenance.TryAcquireAttemptWriterLease(Path.GetDirectoryName(path)!))
        {
            if (writer is null || Read<MainFullVerificationAttempt>(path) is not { } attempt ||
                attempt.RunId != MainFullVerificationRunner.RunId(record.Commit) ||
                attempt.Commit != record.Commit || attempt.Attempt != record.Attempt)
                return null;
            if ((attempt.Termination ?? ReadPublished(attempt)) is { } terminal)
                return terminal;

            if (_localYield is not { } yielding)
            {
                // An unclaimed child cannot execute after Terminate fences Claim.
                if (attempt.Owner is { } owner && !StopForYield(path, owner))
                    return null;
                return Terminate(path, attempt, new(MainFullVerificationResult.Yielded), _clock());
            }
            _ = yielding.CancelAsync();
        }

        // Local result and shard publication use the writer lease too.
        if (ActiveExecution is not { } execution || !execution.Wait(YieldStopTimeout))
        {
            Console.Error.WriteLine($"Main full verification yield is waiting for local execution to stop: {path}");
            return null;
        }
        return Observe(record, out _);
    }

    private bool StopForYield(string path, SpawnProcessIdentity owner)
    {
        var current = _inspect(owner.ProcessId);
        if (current is null || current.Status == ProcessInspectionStatus.Exited ||
            (current.StartedAt is { } startedAt && startedAt != owner.StartedAt))
            return true;
        if (MatchesOwner(path, owner) && _stopAndWait(owner.ProcessId))
            return true;

        Console.Error.WriteLine($"Main full verification yield could not confirm process exit for {path}, pid={owner.ProcessId}");
        return false;
    }

    internal void ReleaseExecution()
    {
        if (ActiveExecution is { IsCompleted: true }) _localYield?.Dispose();
        _localYield = null;
        ActiveExecution = null;
    }

    private bool MatchesOwner(string path, SpawnProcessIdentity owner) =>
        owner.ProcessId > 0 && _inspect(owner.ProcessId) is { } current && current.ProcessId == owner.ProcessId &&
        ProcessStopRevalidation.Evaluate(current with { StartedAt = owner.StartedAt, ExecutablePath = owner.ImagePath },
            current, [OwnedProcessSubcommandName, path]) is null;

    internal static MainFullVerificationAttempt? Claim(string path, Guid launchId, SpawnProcessIdentity owner,
        Func<DateTimeOffset> clock)
    {
        using var writer = StorageRetentionMaintenance.AcquireAttemptWriterLease(Path.GetDirectoryName(path)!);
        if (Read<MainFullVerificationAttempt>(path) is not { Owner: null, Termination: null } attempt ||
            attempt.LaunchId != launchId)
            return null;
        var now = clock();
        if (now >= attempt.ClaimDeadline || now >= attempt.Deadline) return null;
        attempt = attempt with { Owner = owner };
        Save(path, attempt);
        return attempt;
    }

    internal static bool Publish(string path, MainFullVerificationAttempt claimed, MainFullVerificationResult result,
        DateTimeOffset completedAt, CancellationToken yielding = default)
    {
        using var writer = StorageRetentionMaintenance.AcquireAttemptWriterLease(Path.GetDirectoryName(path)!);
        if (yielding.IsCancellationRequested ||
            Read<MainFullVerificationAttempt>(path) is not { Termination: null } attempt ||
            attempt.LaunchId != claimed.LaunchId || attempt.Owner != claimed.Owner ||
            ReadPublished(attempt) is not null)
            return false;
        Save(attempt.ResultPath, ResultDocument(attempt, result, completedAt));
        return true;
    }

    private static string ShardProgressPath(string path) => Path.Combine(Path.GetDirectoryName(path)!, "shards.json");

    internal static string ShardHoldOperation(MainFullVerificationResult shard) => $"shard-hold-{shard.ShardOrdinal}";

    private static void PublishShardProgress(string path, MainFullVerificationAttempt claimed,
        IReadOnlyList<MainFullVerificationResult> shards)
    {
        using var writer = StorageRetentionMaintenance.AcquireAttemptWriterLease(Path.GetDirectoryName(path)!);
        if (Read<MainFullVerificationAttempt>(path) is not { Termination: null } attempt ||
            attempt.LaunchId != claimed.LaunchId || attempt.Owner != claimed.Owner)
            throw new InvalidOperationException("The main verification attempt no longer owns shard publication.");
        Save(ShardProgressPath(path), new ShardProgress(claimed.LaunchId, shards));
    }

    private static MainFullVerificationAttemptResult? ReadPublished(MainFullVerificationAttempt attempt) =>
        !string.IsNullOrWhiteSpace(attempt.ResultPath) &&
        Read<MainFullVerificationAttemptResult>(attempt.ResultPath) is { Result: { Outcome.Length: > 0 } } result &&
        result.RunId == attempt.RunId && result.Commit == attempt.Commit && result.Attempt == attempt.Attempt
            ? result : null;

    private static MainFullVerificationAttemptResult Terminate(string path, MainFullVerificationAttempt attempt,
        MainFullVerificationResult result, DateTimeOffset now)
    {
        var terminal = ResultDocument(attempt, result, now);
        Save(path, attempt with { Termination = terminal });
        return terminal;
    }

    private static MainFullVerificationAttemptResult ResultDocument(MainFullVerificationAttempt attempt,
        MainFullVerificationResult result, DateTimeOffset now) =>
        new(attempt.RunId, attempt.Commit, attempt.Attempt, result, now);

    private static void Save<T>(string path, T document) =>
        AtomicFile.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(document));

    private static T? Read<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<T>(File.ReadAllBytes(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal static int RunOwnedProcess(string path, Guid launchId)
    {
        try
        {
            var directory = Path.GetDirectoryName(path)!;
            using var stdout = File.AppendText(Path.Combine(directory, "stdout.log"));
            using var stderr = File.AppendText(Path.Combine(directory, "stderr.log"));
            stdout.AutoFlush = stderr.AutoFlush = true;
            var originalOut = Console.Out;
            var originalError = Console.Error;
            Console.SetOut(stdout);
            Console.SetError(stderr);
            try
            {
                if (AcceptanceHolderIdentity.Capture(Environment.ProcessId) is not { } owner ||
                    Claim(path, launchId, owner, () => DateTimeOffset.UtcNow) is not { } claimed)
                    return 1;
                var result = RunVerification(path, claimed);
                return Publish(path, claimed, result, DateTimeOffset.UtcNow) ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
            finally
            {
                Console.SetOut(originalOut);
                Console.SetError(originalError);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static MainFullVerificationResult RunVerification(string path, MainFullVerificationAttempt attempt)
    {
        var remaining = attempt.Deadline - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) return new("incomplete", VerificationTimeout);
        using var timeout = new CancellationTokenSource(remaining);
        var token = timeout.Token;
        try
        {
            // Reuse the shared resolver's state-directory validation and integration-branch fallback.
            var workspace = OwnedChildWorkspaceResolver.ForSoloRepairCheckAttempt(new(
                attempt.LaunchId, null!, attempt.StateDirectory!, attempt.ExecutionDirectory!,
                attempt.IntegrationBranch!, attempt.ProjectName));
            using var heartbeatOwner = GateHeartbeatOwner.Push(workspace.OrchestratorDirectory);
            var storage = DotnetBuildEnvironmentManager.CaptureStorageRoot();
            var verifier = new GoalAcceptanceVerifier(CrosswalkExecutableComposition.ForProcess, storage,
                workspace.OrchestratorDirectory);
            var gateEvents = new ConductEventLogWriter(workspace.ConductEventsLogPath);
            var acceptance = new ConductorParallelAcceptanceAttemptCoordinator(
                Path.Combine(workspace.OrchestratorDirectory, "acceptance-gate-attempts"),
                workspace.IntegrationBranch, workspace.ExecutionDirectory,
                conductEventLogWriter: gateEvents, buildStorageRoot: storage);
            var grouped = new ConductorGroupedGateAttemptCoordinator(
                Path.Combine(workspace.OrchestratorDirectory, "grouped-gate-attempts"));
            var trains = new MergeTrainAcceptanceStore(Path.Combine(workspace.OrchestratorDirectory, "merge-train-acceptance.db"));
            var events = new SqliteRunEventStore(workspace.RunEventStorePath, ensureSchema: false);
            var verificationStore = new MainFullVerificationStore(workspace.RunEventStorePath);
            var runner = new MainFullVerificationRunner(workspace, verifier, acceptance,
                new SelectedExecutionBackstopStore(events), new EscapedFailureLedger(events),
                readTrainSources: tree => MainFullVerificationRunner.ReadTrainReuseSources(tree, grouped.ReadAll(), trains.TryReadReceipt),
                conductEvents: gateEvents);
            while (!token.IsCancellationRequested)
            {
                if (runner.TryReserve(attempt.Commit, token, attempt.ShardPlan) is { } run)
                    return ExecuteOwnedRun(path, attempt, run, verificationStore, token,
                        () => token.WaitHandle.WaitOne(ChildPollInterval));
                WaitForLocalSlotRetry(token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            return new("incomplete", $"{ex.GetType().Name}: {ex.Message}", FromRunException: true);
        }
        return new("incomplete", SlotUnavailable, FromRunException: true);
    }

    internal static void WaitForLocalSlotRetry(CancellationToken token) => token.WaitHandle.WaitOne(ChildPollInterval);

    internal static MainFullVerificationResult ExecuteOwnedRun(string path, MainFullVerificationAttempt attempt,
        MainFullVerificationRun run, MainFullVerificationStore store, CancellationToken token, Action waitForHoldPoll)
    {
        var admissionKey = new MainFullVerificationRecord(attempt.Commit, attempt.StartedAt, 0, Attempt: attempt.Attempt);
        return Execute(run, attempt.LastPassed, token, shards =>
        {
            PublishShardProgress(path, attempt, shards);
            var shard = shards[^1];
            if (shard.ShardOrdinal == shard.ShardCount || ConfirmedFailures(shard) is null)
                return;

            // The polling conductor records the hold after publishing it. Its successor
            // can acknowledge the same shard after relaunch, within the original deadline.
            var operation = ShardHoldOperation(shard);
            while (!token.IsCancellationRequested && store.Read(admissionKey, operation) is null)
                waitForHoldPoll();
            token.ThrowIfCancellationRequested();
        });
    }

    private static MainFullVerificationResult Execute(MainFullVerificationRun run, string? lastPassed,
        CancellationToken token, Action<IReadOnlyList<MainFullVerificationResult>> reportShards)
    {
        var shards = run.ShardExecutions is { Count: > 0 } ? new List<MainFullVerificationResult>() : null;
        try
        {
            using var lease = run.Lease;
            token.ThrowIfCancellationRequested();
            if (shards is not null)
                return ExecuteShards(run.ShardExecutions!, lastPassed, token, shards, reportShards);

            var result = run.Execute(lastPassed, token);
            return token.IsCancellationRequested ? new("incomplete", VerificationTimeout) : result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new("incomplete", VerificationTimeout, Shards: shards?.ToArray());
        }
        catch (Exception ex)
        {
            return new("incomplete", $"{ex.GetType().Name}: {ex.Message}", FromRunException: true, Shards: shards?.ToArray());
        }
    }

    private static MainFullVerificationResult ExecuteShards(
        IReadOnlyList<Func<string?, CancellationToken, MainFullVerificationResult>> execute,
        string? lastPassed, CancellationToken token, List<MainFullVerificationResult> shards,
        Action<IReadOnlyList<MainFullVerificationResult>> reportShards)
    {
        for (var index = 0; index < execute.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var result = execute[index](lastPassed, token) with { ShardOrdinal = index + 1, ShardCount = execute.Count };
            // A slot wait can consume the attempt budget. Keep its specific incomplete result.
            if (result is not { Outcome: "incomplete", Detail: SlotUnavailable })
                token.ThrowIfCancellationRequested();
            shards.Add(result);
            reportShards(shards);

            switch (result.Outcome)
            {
                case "incomplete":
                case "interrupted":
                    return new(result.Outcome, result.Detail, FromRunException: result.FromRunException,
                        Unconfirmed: result.Unconfirmed, Shards: shards.ToArray());
                case "passed":
                case MainFullVerificationResult.PassedWithUnconfirmed:
                case "failed" when ConfirmedFailures(result) is not null:
                    break;
                default:
                    throw new InvalidOperationException($"Invalid main verification shard outcome '{result.Outcome}'.");
            }
        }

        var failures = shards.SelectMany(result => result.Failures ?? []).Distinct().ToArray();
        var unconfirmed = shards.SelectMany(result => result.Unconfirmed ?? []).Distinct(StringComparer.Ordinal).ToArray();
        if (failures.Length > 0)
            return new("failed", Failures: failures, Unconfirmed: unconfirmed, Shards: shards.ToArray());
        if (shards.Any(result => result.Outcome == MainFullVerificationResult.PassedWithUnconfirmed))
            return new(MainFullVerificationResult.PassedWithUnconfirmed, Unconfirmed: unconfirmed, Shards: shards.ToArray());
        return new("passed", Shards: shards.ToArray());
    }

    // Confirmation fills Unconfirmed even when all reruns fail. Older records lack that evidence.
    internal static IReadOnlyList<MainFullVerificationFailure>? ConfirmedFailures(MainFullVerificationResult? result) =>
        result is { Outcome: "failed", Unconfirmed: not null, Failures: { Count: > 0 } failures } ? failures : null;

    private static int LaunchOwnedProcess(OrchestratorWorkspace workspace, string path, Guid launchId)
    {
        var executable = Environment.ProcessPath ?? "dotnet";
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = workspace.ExecutionDirectory,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(MainFullVerificationAttemptCoordinator).Assembly.Location);
        info.ArgumentList.Add(OwnedProcessSubcommandName);
        info.ArgumentList.Add(path);
        info.ArgumentList.Add(launchId.ToString("D"));
        AcceptanceHermeticEnvironment.ConfigureHermeticVerificationEnvironment(info.Environment, workspace.ExecutionDirectory);
        CrosswalkExecutableComposition.PropagateDataRoot(info.Environment);
        BuildGcEnvironment.Apply(info.Environment, BuildGcEnvironment.ForStatePath(workspace.SqliteStatePath));
        info.Environment[DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable] =
            DotnetBuildEnvironmentManager.CaptureStorageRoot().RootPath;

        var process = ProcessOwnerAccountingJob.StartSuppressed(info, ProcessOwnerKind.Gate, $"{path}:{launchId:D}");
        var pid = process.Id;
        _ = DrainAsync(process);
        return pid;
    }

    private static async Task DrainAsync(HandleListLaunchedProcess process)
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
                Console.Error.WriteLine($"Main full verification process drain failed: {ex.Message}");
            }
        }
    }
}
