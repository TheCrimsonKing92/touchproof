using System.Security.Cryptography;
using System.Text;
using Mcg.AgentOrchestrator.Core;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record RemoteLaneOutcome(RemoteLaneRequest Request, IRemoteLaneHandle? Handle,
    AcceptanceCheckResult? Accepted, TimeSpan? RemoteDuration = null, RemoteLaneAdmissionRecord? Admission = null);

// One attempt owns executor occupancy and handles. Faults retire an executor for this attempt;
// retained handles exist only to diagnose a result arriving during the local fallback.
internal sealed class RemoteLaneCoordinator : IDisposable
{
    private static readonly TimeSpan CanceledSubmissionDrainTimeout = TimeSpan.FromSeconds(10);
    private readonly RemoteLaneExecutorConfiguration _configuration;
    private readonly IRemoteLaneCandidateIdentity _cache;
    private readonly IRemoteLaneExecutor _executor;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _pollInterval;
    internal TimeSpan PollInterval => _pollInterval;
    internal TimeProvider Clock => _clock;
    private readonly string _ledgerPath;
    private readonly string _worktreePath;
    private readonly string _occupancyRoot;
    private readonly string? _attemptPrefix;
    private readonly Action<string, RemoteLaneOutcomeCode>? _onOutcome;
    private readonly Action<string>? _onEvent;
    private readonly RemoteExecutorClaimClass _claimClass;
    private readonly RemoteExecutorSlotArbiter _arbiter;
    private readonly HashSet<string> _noSlotLanes = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    // Early offers can finish without ever reaching the shard scheduler.
    private readonly Dictionary<RemoteLaneTakeover, RemoteExecutorHealthRecord> _pendingRemoteRed = new();
    private bool _disposed;
    private readonly HashSet<string> _retired = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _busyUntil = new(StringComparer.Ordinal);
    private readonly HashSet<string> _excluded = new(StringComparer.Ordinal);
    private readonly HashSet<IRemoteLaneHandle> _handles = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, SortedDictionary<int, IDisposable>> _claims = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IDisposable> _keyClaims = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Executor, int Slot), (string? Lane, RemoteLaneAdmissionRecord Admission)> _reservations = new();
    private readonly RemoteLaneAdmissionHistory? _injectedAdmissionHistory;
    private RemoteLaneAdmissionHistory? _admissionHistory;
    private RemoteLaneCostModel? _costModel;
    private RemoteLaneCostModel.MemoryEstimates? _memoryEstimates;
    private (long Length, DateTime LastWriteUtc)? _memoryLedgerStamp;

    internal RemoteLaneAdmissionHistory AdmissionHistory
    {
        get => _injectedAdmissionHistory ?? (_admissionHistory ??= RemoteLaneAdmissionHistory.Read(_ledgerPath));
        init => _injectedAdmissionHistory = value;
    }

    internal IReadOnlyDictionary<(string Lane, string Filter), RemoteExecutorLaneSeconds> RemoteLaneHistory { get; init; }
        = new Dictionary<(string Lane, string Filter), RemoteExecutorLaneSeconds>();
    internal RemoteLaneOccupancyHeartbeat? Occupancy { get; set; }
    internal AcceptanceLaneWaitCollector? WaitCollector { get; init; }
    internal GateLaneOfferOutcomeCollector? OfferOutcomes { get; init; }
    internal AcceptanceHostTestSettings HostTestSettings { get; init; }
    internal IReadOnlyDictionary<string, string> TestSettings
    {
        init => HostTestSettings = AcceptanceHostTestSettings.Resolve(value, _configuration);
    }
    private readonly Dictionary<string, AcceptanceLaneWaitCollector.Occurrence> _waits = new(StringComparer.Ordinal);

    internal RemoteLaneCoordinator(RemoteLaneExecutorConfiguration configuration,
        IRemoteLaneCandidateIdentity cache, string worktreePath, string? attemptPrefix,
        IRemoteLaneExecutor executor, TimeProvider clock, TimeSpan pollInterval,
        Action<string, RemoteLaneOutcomeCode>? onOutcome, Action<string>? onEvent = null,
        RemoteExecutorClaimClass claimClass = RemoteExecutorClaimClass.Gate)
    {
        _configuration = configuration;
        HostTestSettings = AcceptanceHostTestSettings.Resolve(AcceptanceDeclaredTestSettings.Empty, configuration);
        _worktreePath = worktreePath;
        _cache = cache;
        _executor = executor;
        _clock = clock;
        _pollInterval = pollInterval > TimeSpan.Zero ? pollInterval : TimeSpan.FromSeconds(1);
        _ledgerPath = RemoteExecutorHealthLedger.ResolveStorePath(worktreePath);
        _occupancyRoot = AcceptancePartitionVerdictCache.ResolveHostStateRoot(worktreePath);
        _attemptPrefix = attemptPrefix;
        _onOutcome = onOutcome;
        _onEvent = onEvent;
        _claimClass = claimClass;
        _arbiter = new(_occupancyRoot, cache.AttemptId, claimClass, clock);
    }

    internal IReadOnlyList<string> RemoteEligibleResourceKeys => _configuration.ExecutorSerializedResourceKeys.Count == 0
        ? _configuration.MachineLocalResourceKeys
        : _configuration.MachineLocalResourceKeys.Union(_configuration.ExecutorSerializedResourceKeys, StringComparer.Ordinal).ToArray();

    internal bool IsEligible(Check check)
    {
        if (!_configuration.Lanes.Contains(check.Name, StringComparer.Ordinal) ||
            !GoalAcceptanceVerifier.TryGetInfrastructurePartitionId(check, out _, out _)) return false;
        var reason = ExclusionReason(check);
        if (reason is null) return true;
        bool first;
        lock (_gate) first = _excluded.Add(check.Name);
        if (first) Record(CreateRequest(check, ""), RemoteLaneOutcomeCode.NotEligibleExclusiveResource, reason: reason);
        return false;
    }

    internal bool IsCandidate(Check check) =>
        _configuration.Lanes.Contains(check.Name, StringComparer.Ordinal) &&
        GoalAcceptanceVerifier.TryGetInfrastructurePartitionId(check, out _, out _) &&
        ExclusionReason(check) is null;

    private string? ExclusionReason(Check check) =>
        RemoteLaneResourceEligibility.ExclusionReason(check.ExclusiveResourceKeys,
            check.RequiresBuildSystemChange, RemoteEligibleResourceKeys);

    internal RemoteLaneExecutorEntry? TryClaimIdleExecutor() => TryClaimIdleExecutor(out _);

    internal RemoteLaneExecutorEntry? TryClaimIdleExecutor(out string? yieldReason)
        => TryClaimIdleExecutor(null, out yieldReason);

    private RemoteLaneExecutorEntry? TryClaimIdleExecutor(string? lane, out string? yieldReason,
        Dictionary<string, RemoteLaneAdmissionRecord>? memoryRefusals = null,
        Func<RemoteLaneExecutorEntry, bool>? candidate = null)
    {
        lock (_gate)
        {
            yieldReason = _configuration.Executors.Any(entry => entry.AdmissionEnabled) ? null : "no-enabled-executor";
            // OrderBy is stable: equally occupied executors retain configuration order.
            foreach (var entry in SlotAndCostEligibleExecutors(lane))
            {
                if (candidate is not null && !candidate(entry)) continue;
                if (_arbiter.YieldReason(entry.Id, _configuration.FocusedEvidence) is { } reason)
                {
                    if (yieldReason is null || reason == "yield-to-gate" ||
                        reason == "yield-to-focused-evidence" && yieldReason == "idle-only") yieldReason = reason;
                    continue;
                }
                if (TryClaimOn(entry.Id, lane, memoryRefusals) is { } claimed) { yieldReason = null; return claimed; }
            }
            if (_claimClass == RemoteExecutorClaimClass.FocusedEvidence)
                _arbiter.WriteDemand(_configuration.Executors.Where(entry => entry.AdmissionEnabled).Select(entry => entry.Id));
            return null;
        }
    }

    internal RemoteLaneExecutorEntry? TryClaimNamedExecutor(string executorId, out string? yieldReason) =>
        TryClaimIdleExecutor(null, out yieldReason, candidate: entry => entry.Id == executorId);

    internal RemoteLaneExecutorEntry? TryClaimIdleExecutorExcept(string executorId, out string? yieldReason) =>
        TryClaimIdleExecutor(null, out yieldReason, candidate: entry => entry.Id != executorId);

    private IEnumerable<RemoteLaneExecutorEntry> SlotAndCostEligibleExecutors(string? lane) => _configuration.Executors
        .Where(entry => entry.AdmissionEnabled && !_retired.Contains(entry.Id) && HeldSlotCount(entry.Id) < entry.Slots &&
            RemoteLaneAdmissionPolicy.Fits(HeldSlotCount(entry.Id), entry.Slots, ReservedCost(entry.Id),
                CostModel.Estimate(lane, entry.Id).Cost, entry.CostBudget) &&
            (!_busyUntil.TryGetValue(entry.Id, out var until) || until <= _clock.GetUtcNow()))
        .OrderBy(entry => HeldSlotCount(entry.Id));

    // Preempting a shadow cannot recover memory held by this gate's own lanes.
    private IEnumerable<RemoteLaneExecutorEntry> PreemptionCandidates(string lane) => SlotAndCostEligibleExecutors(lane)
        .Where(entry =>
        {
            if (entry.MemoryBudgetMb is not { } budget) return true;
            var (estimate, samples) = ReadMemoryEstimates().EstimateMemoryMb(lane, entry.Id, budget);
            var held = _reservations.Where(pair => pair.Key.Executor == entry.Id)
                .Sum(pair => pair.Value.Admission.MemoryEstimateMb ?? 0);
            return new MemoryAdmission(estimate, samples, held, budget).Fits;
        });

    private RemoteLaneCostModel CostModel => _costModel ??= RemoteLaneCostModel.Build(AdmissionHistory.Records);
    private double ReservedCost(string executorId) => _reservations.Where(pair => pair.Key.Executor == executorId)
        .Sum(pair => pair.Value.Admission.ReservedCost);

    private readonly record struct MemoryAdmission(double EstimateMb, int Samples, double ReservedMb, int BudgetMb)
    {
        internal bool Fits => ReservedMb + EstimateMb <= BudgetMb;
    }

    // The executor memory lock is held through the check and publication of the slot reservation.
    private bool MemoryFits(RemoteLaneExecutorEntry entry, string? lane,
        string folder, (double Mb, int Samples) estimate, Dictionary<string, RemoteLaneAdmissionRecord>? memoryRefusals,
        out MemoryAdmission? admission)
    {
        admission = null;
        if (entry.MemoryBudgetMb is not { } budgetMb) return true;
        var reservedMb = ReadReservedMemory(entry, folder, budgetMb);
        var memory = new MemoryAdmission(estimate.Mb, estimate.Samples, reservedMb, budgetMb);
        admission = memory;
        if (memory.Fits)
        {
            memoryRefusals?.Remove(entry.Id);
            return true;
        }
        if (memoryRefusals is not null)
            memoryRefusals[entry.Id] = CreateAdmission(entry, lane, HeldSlotCount(entry.Id), memory);
        return false;
    }

    private double ReadReservedMemory(RemoteLaneExecutorEntry entry, string folder, int budgetMb)
    {
        double reservedMb = 0;
        for (var slot = 0; slot < RemoteLaneExecutorConfiguration.MaximumSlots; slot++)
        {
            var path = MemoryReservationPath(folder, slot);
            if (slot >= entry.Slots && !File.Exists(path)) continue;
            using var idleSlot = RemoteExecutorOccupancy.TryClaimExclusive(_occupancyRoot, entry.Id, slot);
            // An occupied slot without a live reservation may belong to an older or unbudgeted owner.
            if (idleSlot is null) reservedMb += ReadSlotMemory(path) ?? budgetMb;
        }
        return reservedMb;
    }

    private static string MemoryReservationPath(string folder, int slot) => Path.Combine(folder, $"slot-{slot}.memory");

    private static long? ReadSlotMemory(string path)
    {
        try
        {
            try
            {
                // A stale reservation can be opened exclusively. Budgeted slot owners hold this file open for reading.
                using var idleReservation = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
                return null;
            }
            catch (IOException ex) when (ex is not FileNotFoundException and not DirectoryNotFoundException)
            {
                using var reader = new BinaryReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                var estimate = reader.ReadInt64();
                return estimate > 0 ? estimate : null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private sealed class ExecutorMemoryLock : IDisposable
    {
        private readonly Mutex _mutex;
        internal string Name { get; }

        internal static ExecutorMemoryLock AcquireFor(string folder)
        {
            var path = Path.GetFullPath(folder);
            var identity = OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
            var prefix = OperatingSystem.IsWindows() ? @"Global\Mcg.RemoteExecutorMemory." : "Mcg.RemoteExecutorMemory.";
            return new(prefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))));
        }

        internal ExecutorMemoryLock(string name)
        {
            Name = name;
            _mutex = new(false, name);
            try { _mutex.WaitOne(); }
            catch (AbandonedMutexException) { /* Slot handles establish which reservations survived. */ }
            catch { _mutex.Dispose(); throw; }
        }

        public void Dispose()
        {
            try { _mutex.ReleaseMutex(); }
            finally { _mutex.Dispose(); }
        }
    }

    private sealed class MemorySlotClaim(IDisposable slot, FileStream reservation, string lockName) : IDisposable
    {
        public void Dispose()
        {
            using var memoryLock = new ExecutorMemoryLock(lockName);
            try { reservation.Dispose(); }
            finally { slot.Dispose(); }
        }
    }

    private static IDisposable? AttachMemoryReservation(IDisposable slot, string path, long estimateMb, string lockName)
    {
        FileStream? reservation = null;
        try
        {
            reservation = File.Open(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            using (var writer = new BinaryWriter(reservation, Encoding.UTF8, leaveOpen: true)) writer.Write(estimateMb);
            return new MemorySlotClaim(slot, reservation, lockName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { reservation?.Dispose(); }
            finally { slot.Dispose(); }
            return null;
        }
    }

    private RemoteLaneCostModel.MemoryEstimates ReadMemoryEstimates()
    {
        if (_injectedAdmissionHistory is { } history) return _memoryEstimates ??= new(history.Records);
        try
        {
            var ledger = new FileInfo(_ledgerPath);
            if (ledger.Exists)
            {
                var stamp = (ledger.Length, ledger.LastWriteTimeUtc);
                if (_memoryEstimates is { } cached && _memoryLedgerStamp == stamp) return cached;

                // Memory uses every available peak. CPU and duration estimates keep their bounded history.
                var estimates = new RemoteLaneCostModel.MemoryEstimates(SharedJsonlFile.ReadLines(_ledgerPath)
                    .Select(RemoteExecutorHealthLedger.TryParse).OfType<RemoteExecutorHealthRecord>());
                _memoryLedgerStamp = stamp;
                return _memoryEstimates = estimates;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        _memoryLedgerStamp = null;
        return new([]);
    }

    private RemoteLaneAdmissionRecord CreateAdmission(RemoteLaneExecutorEntry entry, string? lane, int concurrency,
        MemoryAdmission? memory)
    {
        var estimate = CostModel.Estimate(lane, entry.Id);
        var peers = _reservations.Where(pair => pair.Key.Executor == entry.Id)
            .Select(pair => pair.Value.Lane).OfType<string>().ToArray();
        return new(entry.Id, concurrency, Array.AsReadOnly(peers), estimate.Cost, estimate.Samples,
            RemoteLaneAdmissionPolicy.Classify(estimate.Cost), entry.CostBudget, ReservedCost(entry.Id) + estimate.Cost,
            memory?.EstimateMb, memory?.Samples, memory?.ReservedMb, memory?.BudgetMb);
    }

    private RemoteLaneExecutorEntry? TryClaimOn(string executorId, string? lane,
        Dictionary<string, RemoteLaneAdmissionRecord>? memoryRefusals)
    {
        lock (_gate)
        {
            var entry = SlotAndCostEligibleExecutors(lane).FirstOrDefault(entry => entry.Id == executorId);
            if (entry is null) return null;
            var folder = RemoteExecutorOccupancy.Folder(_occupancyRoot, entry.Id);
            var estimate = entry.MemoryBudgetMb is { } budgetMb
                ? ReadMemoryEstimates().EstimateMemoryMb(lane, entry.Id, budgetMb) : default;
            using var memoryLock = entry.MemoryBudgetMb.HasValue ? ExecutorMemoryLock.AcquireFor(folder) : null;
            if (!MemoryFits(entry, lane, folder, estimate, memoryRefusals, out var memory)) return null;
            _claims.TryGetValue(entry.Id, out var slots);
            for (var slotIndex = 0; slotIndex < entry.Slots; slotIndex++)
            {
                if (slots?.ContainsKey(slotIndex) == true) continue;
                var claim = RemoteExecutorOccupancy.TryClaimExclusive(_occupancyRoot, entry.Id, slotIndex);
                if (claim is null) continue;
                if (memory is { } reservation)
                {
                    claim = AttachMemoryReservation(claim, MemoryReservationPath(folder, slotIndex),
                        (long)reservation.EstimateMb, memoryLock!.Name);
                    if (claim is null) return null;
                }
                if (slots is null) _claims.Add(entry.Id, slots = new());
                slots.Add(slotIndex, claim);
                var admission = CreateAdmission(entry, lane, slots.Count, memory);
                _reservations.Add((entry.Id, slotIndex), (lane, admission));
                RemoteExecutorOccupancy.Claim(_occupancyRoot, entry.Id, _cache.AttemptId, slotIndex, _claimClass);
                _arbiter.Claimed(entry.Id);
                return entry;
            }
            return null;
        }
    }

    internal async Task<RemoteLaneExecutorEntry?> ClaimForGateAsync(Check check, CancellationToken cancellationToken)
    {
        if (_claimClass != RemoteExecutorClaimClass.Gate) throw new InvalidOperationException("Only Gate claims may preempt.");
        var keys = check.ExclusiveResourceKeys.Intersect(_configuration.ExecutorSerializedResourceKeys, StringComparer.Ordinal).ToArray();
        if (keys.Length > 0) return await ClaimWithSerializedKeysAsync(check, keys, cancellationToken).ConfigureAwait(false);
        var memoryRefusals = new Dictionary<string, RemoteLaneAdmissionRecord>(StringComparer.Ordinal);
        if (TryClaimIdleExecutor(check.Name, out _, memoryRefusals) is { } idle) return idle;
        RemoteExecutorSlotArbiter.Target? target = null;
        var settings = _configuration.FocusedEvidence;
        lock (_gate)
            if (settings.FaultReason is null && settings.Mode == "shadow" && settings.ShadowPreemption == "cancellable")
                target = _arbiter.RequestPreemption(PreemptionCandidates(check.Name).Select(entry => entry.Id), check.Name);
        if (target is not null && await _arbiter.WaitForGateAsync(target, _pollInterval, id => TryClaimOn(id, check.Name, memoryRefusals),
            (released, waited) => Record(CreateRequest(check, ""), RemoteLaneOutcomeCode.ShadowPreemptRequested,
                reason: $"shadow_attempt={target.ShadowAttempt} executor={target.Executor} released={released.ToString().ToLowerInvariant()} waited_ms={waited}"),
            cancellationToken).ConfigureAwait(false) is { } claimed) return claimed;
        RecordNoSlot(check, memoryRefusals);
        _arbiter.WriteDemand(_configuration.Executors.Where(entry => entry.AdmissionEnabled).Select(entry => entry.Id));
        return null;
    }

    private async Task<RemoteLaneExecutorEntry?> ClaimWithSerializedKeysAsync(Check check,
        IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        string? busyKey = null;
        var memoryRefusals = new Dictionary<string, RemoteLaneAdmissionRecord>(StringComparer.Ordinal);
        lock (_gate)
        {
            foreach (var entry in SlotAndCostEligibleExecutors(check.Name))
            {
                if (_arbiter.YieldReason(entry.Id, _configuration.FocusedEvidence) is not null) continue;
                var claim = RemoteExecutorSerializedKeyClaim.TryClaim(_occupancyRoot, entry.Id, keys, out var busy);
                if (claim is null) { busyKey ??= busy; continue; }
                if (TryClaimOn(entry.Id, check.Name, memoryRefusals) is { } claimed)
                {
                    _keyClaims.Add(check.Name, claim);
                    return claimed;
                }
                claim.Dispose();
            }
        }
        var settings = _configuration.FocusedEvidence;
        if (settings.FaultReason is null && settings.Mode == "shadow" && settings.ShadowPreemption == "cancellable")
        {
            RemoteLaneExecutorEntry[] candidates;
            lock (_gate) candidates = PreemptionCandidates(check.Name).ToArray();
            foreach (var entry in candidates)
            {
                IDisposable? claim = RemoteExecutorSerializedKeyClaim.TryClaim(_occupancyRoot, entry.Id, keys, out var busy);
                if (claim is null) { busyKey ??= busy; continue; }
                try
                {
                    RemoteExecutorSlotArbiter.Target? target;
                    lock (_gate) target = _arbiter.RequestPreemption([entry.Id], check.Name);
                    if (target is null) continue;
                    // Hold the keys throughout the slot wait: a busy key never enters that wait.
                    if (await _arbiter.WaitForGateAsync(target, _pollInterval, id => TryClaimOn(id, check.Name, memoryRefusals),
                        (released, waited) => Record(CreateRequest(check, ""), RemoteLaneOutcomeCode.ShadowPreemptRequested,
                            reason: $"shadow_attempt={target.ShadowAttempt} executor={target.Executor} released={released.ToString().ToLowerInvariant()} waited_ms={waited}"),
                        cancellationToken).ConfigureAwait(false) is { } claimed)
                    {
                        lock (_gate) _keyClaims.Add(check.Name, claim);
                        claim = null;
                        return claimed;
                    }
                }
                finally { claim?.Dispose(); }
            }
        }
        RecordNoSlot(check, memoryRefusals, busyKey);
        _arbiter.WriteDemand(_configuration.Executors.Where(entry => entry.AdmissionEnabled).Select(entry => entry.Id));
        return null;
    }

    internal bool TryTakePreemption(string executorId) => _arbiter.TryTakePreemption(executorId);
    internal void CompletePreemption(string executorId) => _arbiter.CompletePreemption(executorId);

    internal RemoteLaneExecutorEntry? TryClaimIdleExecutor(Check check)
    {
        var memoryRefusals = new Dictionary<string, RemoteLaneAdmissionRecord>(StringComparer.Ordinal);
        if (TryClaimIdleExecutor(check.Name, out _, memoryRefusals) is { } entry) return entry;
        RecordNoSlot(check, memoryRefusals);
        return null;
    }

    private void RecordNoSlot(Check check, Dictionary<string, RemoteLaneAdmissionRecord> memoryRefusals,
        string? busyKey = null)
    {
        RemoteLaneRequest request;
        IReadOnlyList<RemoteExecutorOccupancyEntry> occupancy;
        var refusal = memoryRefusals.Values.FirstOrDefault();
        lock (_gate)
        {
            if (!_noSlotLanes.Add(check.Name)) return;
            request = CreateRequest(check, refusal?.ExecutorId ?? "");
            occupancy = RemoteExecutorOccupancyCensus.Take(_occupancyRoot,
                _configuration.Executors.Select(executor => (executor.Id, !executor.AdmissionEnabled ? executor.DisabledReason ?? "disabled" : _retired.Contains(executor.Id) ? "retired" :
                    _busyUntil.TryGetValue(executor.Id, out var until) && until > _clock.GetUtcNow() ? "backoff" :
                    memoryRefusals.ContainsKey(executor.Id) ? "memory" : "full")));
        }
        if (refusal is not null)
        {
            Record(request, RemoteLaneOutcomeCode.ExecutorBusy,
                reason: $"memory-budget executor={refusal.ExecutorId} estimate_mb={refusal.MemoryEstimateMb} " +
                    $"reserved_memory_mb={refusal.ReservedMemoryMb} memory_budget_mb={refusal.MemoryBudgetMb}",
                occupancy: occupancy, admission: refusal);
            return;
        }
        Record(request, RemoteLaneOutcomeCode.OfferSkippedNoExecutor,
            reason: (busyKey is null ? "" : $"serialized-key-busy={busyKey} ") +
                (_configuration.Executors.Any(entry => entry.AdmissionEnabled)
                    ? RemoteExecutorOccupancyCensus.Reason(occupancy) : "no-enabled-executor"), occupancy: occupancy);
    }

    internal void Release(string executorId, string? lane = null)
    {
        lock (_gate)
        {
            if (lane is not null && _keyClaims.Remove(lane, out var keyClaim)) keyClaim.Dispose();
            if (TakeSlot(executorId, lane) is { } slot)
            {
                RemoteExecutorOccupancy.Release(_occupancyRoot, executorId, _cache.AttemptId, slot.Key);
                slot.Value.Dispose();
            }
        }
    }

    private int HeldSlotCount(string executorId) => _claims.TryGetValue(executorId, out var slots) ? slots.Count : 0;

    // Caller holds _gate. Release the lane's frozen reservation along with its slot.
    private KeyValuePair<int, IDisposable>? TakeSlot(string executorId, string? lane)
    {
        if (!_claims.TryGetValue(executorId, out var slots)) return null;
        var matching = slots.Where(slot => lane is null || _reservations[(executorId, slot.Key)].Lane == lane).ToArray();
        if (matching.Length == 0) return null;
        var slot = matching[^1];
        slots.Remove(slot.Key);
        _reservations.Remove((executorId, slot.Key));
        if (slots.Count == 0) _claims.Remove(executorId);
        return slot;
    }

    private RemoteLaneRequest CreateRequest(Check check, string executorId)
    {
        GoalAcceptanceVerifier.TryGetInfrastructurePartitionId(check, out _, out var filter);
        var binding = HostTestSettings.ForExecutor(check.Name, executorId);
        return new(executorId, _cache.AttemptId, _cache.GoalId, check.Name, check.Project!, filter,
            GoalAcceptanceVerifier.ShortHash(filter), _cache.VerifyingCommitSha, _cache.CandidateTreeSha,
            _cache.MainSha, _cache.ManifestIdentity, TestSettings: binding.Settings, TestSettingsHost: binding.Host,
            PlannedSeconds: PlanTimeSeconds(check));
    }

    private static double? PlanTimeSeconds(Check check)
    {
        // A narrowed selection can retain the original lane's packer estimates.
        if (check.SelectedCosts is { } costs)
            return costs.FallbackClasses is not { Count: > 0 } && costs.Seconds > 0 && double.IsFinite(costs.Seconds)
                ? costs.Seconds : null;
        return check.PackerWallSeconds.HasValue && check.EstimatedSerialSeconds > 0 && double.IsFinite(check.EstimatedSerialSeconds)
            ? check.EstimatedSerialSeconds : null;
    }

    internal RemoteLaneRequest CreateRequest(string lane, string project, string filter,
        IRemoteLaneCandidateIdentity identity, string executorId)
    {
        var binding = HostTestSettings.ForExecutor(lane, executorId);
        return new(executorId, identity.AttemptId, identity.GoalId, lane, project, filter,
            GoalAcceptanceVerifier.ShortHash(filter), identity.VerifyingCommitSha, identity.CandidateTreeSha,
            identity.MainSha, identity.ManifestIdentity, TestSettings: binding.Settings, TestSettingsHost: binding.Host);
    }

    internal async Task<RemoteLaneOutcome> RunRemoteAsync(Check check, RemoteLaneExecutorEntry entry,
        TimeSpan timeout, TimeSpan deadline, CancellationToken cancellationToken,
        AcceptanceLaneWaitCollector.Occurrence? wait = null, RemoteLaneTakeover? takeover = null,
        Action<AcceptanceLaneDurationStore.ExecutionTiming>? recordTiming = null)
    {
        if (wait is not null) lock (_gate) _waits[check.Name] = wait;
        var occupancy = Occupancy;
        var request = CreateRequest(check, entry.Id);
        RemoteLaneAdmissionRecord admission;
        (double? Median, int Samples) matching;
        lock (_gate)
        {
            var reservation = _reservations.FirstOrDefault(pair => pair.Key.Executor == entry.Id && pair.Value.Lane == check.Name);
            // Lane-less claims also serve focused evidence; bind legacy callers when execution supplies the name.
            if (reservation.Value.Admission is null)
            {
                reservation = _reservations.FirstOrDefault(pair => pair.Key.Executor == entry.Id && pair.Value.Lane is null);
                if (reservation.Value.Admission is null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new InvalidOperationException("Remote lane has no admission reservation.");
                }
                _reservations[reservation.Key] = (check.Name, reservation.Value.Admission);
            }
            admission = reservation.Value.Admission;
            matching = AdmissionHistory.MatchingDuration(request.Lane, request.FilterHash, entry.Id, admission.Concurrency);
        }
        var admittedDeadline = RemoteLaneDeadline.ResolveAdmitted(deadline, matching.Median, matching.Samples, timeout);
        if (admittedDeadline is null)
        {
            Release(entry.Id, check.Name);
            Record(request, RemoteLaneOutcomeCode.OfferSkippedNoExecutor,
                reason: "check-timeout-below-deadline-floor", admission: admission);
            return new(request, null, null, Admission: admission);
        }
        deadline = admittedDeadline.Value;
        takeover?.SetDeadline(deadline);
        RemoteLaneHistory.TryGetValue((request.Lane, request.FilterHash), out var history);
        var budget = RemoteLaneTestHostBudget.Decide(timeout, history);
        request = request with { TestHostTimeoutSeconds = budget.Seconds, TestHostBudget = budget };
        var submittedAt = takeover?.AssignedAt ?? _clock.GetUtcNow();
        IRemoteLaneHandle? handle = null;
        RemoteLaneResult? observedResult = null;
        var inspectingTrx = false;
        IReadOnlyList<RemoteLaneStep> steps = [];
        string? exceptionMessage = null;
        RemoteLaneLeaseDecision? leaseDecision = null;
        RemoteLaneRunnerLogCaptureTiming? captureTiming = null;
        try
        {
            wait?.Execute();
            var submission = await SubmitAsync().ConfigureAwait(false);
            handle = submission.Handle;
            steps = submission.Steps ?? [];
            var refusal = submission.FailureReason switch
            {
                "executor-busy" => RemoteLaneOutcomeCode.ExecutorBusy,
                "executor-tools-mismatch" => RemoteLaneOutcomeCode.ExecutorToolsMismatch,
                "executor-tools-unverified" => RemoteLaneOutcomeCode.ExecutorToolsUnverified,
                _ => (RemoteLaneOutcomeCode?)null
            };
            if (handle is null && refusal is { } code)
            {
                lock (_gate)
                {
                    _busyUntil[entry.Id] = _clock.GetUtcNow().AddSeconds(entry.LeaseSeconds);
                    Release(entry.Id, check.Name);
                }
                Record(request, code, reason: submission.FailureReason, attempt: Detail(), admission: admission);
                return new(request, null, null, Admission: admission);
            }
            if (handle is null)
                return await Fallback(submission.FailureReason == "transport-unavailable"
                    ? RemoteLaneOutcomeCode.TransportUnavailable : RemoteLaneOutcomeCode.Unreachable,
                    reason: submission.FailureReason).ConfigureAwait(false);
            lock (_gate) _handles.Add(handle);
            AcceptanceGatePhaseAccountant.RecordCurrentTestSettings(new(request.Lane, request.TestSettingsHost!, request.TestSettings!));
            var heartbeat = submittedAt;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (takeover is not null && handle.HasStartedExecution) takeover.ReportRemoteStart();
                if (handle.NewestHeartbeat is { } newest && newest > heartbeat) heartbeat = newest;
                var now = _clock.GetUtcNow();
                if (takeover is null ? now - submittedAt > deadline :
                    takeover.Elapsed > timeout || now - submittedAt > timeout)
                    return await Fallback(RemoteLaneOutcomeCode.LaneTimeout).ConfigureAwait(false);
                var lease = RemoteLaneLeaseRule.Decide(handle, heartbeat, now, entry.LeaseSeconds);
                heartbeat = lease.EffectiveHeartbeat;
                if (lease.Expired)
                {
                    leaseDecision = new(now, submittedAt, heartbeat, now - heartbeat, entry.LeaseSeconds,
                        request.ExecutorId, entry.RunnerAlias, request.Lane, request.AttemptId, lease.Snapshot ?? Snapshot());
                    return await Fallback(RemoteLaneOutcomeCode.LeaseExpired,
                        reason: RemoteLaneQueuedLiveness.LeaseReason(leaseDecision.Snapshot?.Poll)).ConfigureAwait(false);
                }
                occupancy?.Beat(request.Lane, heartbeat, now);
                if (handle.TryGetResult() is { } result)
                {
                    observedResult = result;
                    takeover?.ReportRemoteCompletion();
                    if (takeover?.Winner == RemoteLaneExecution.Local) return Discard(result);
                    if (BindingMismatch(request, result) is { } mismatch) return await Fallback(mismatch, result).ConfigureAwait(false);
                    inspectingTrx = true;
                    var trx = GoalAcceptanceVerifierTestTelemetry.InspectTrxCompletionEvidence(result.TestResultPaths);
                    var decision = GoalAcceptanceVerifierTestTelemetry.DecideTestShardCompletion(
                        new GoalAcceptanceVerifier.CommandResult(result.ExitCode, ""), trx, requireTrxEvidence: true);
                    var red = decision.FailedPredicate is AcceptanceShardCompletionPredicates.FailingTrx or
                        AcceptanceShardCompletionPredicates.AssemblyCleanupFailure or AcceptanceShardCompletionPredicates.NonzeroExit;
                    var failing = red ? GoalAcceptanceVerifierTestTelemetry.ExtractTrxFailureIdentities(result.TestResultPaths) : [];
                    if (!decision.Passed && (takeover is null || failing.Count == 0 || result.ExitCode is 29 or 26 or 24))
                    {
                        var reason = RemoteLaneRedEvidence.Retain(result.TestResultPaths, _attemptPrefix,
                            entry.Id, check.Name, result.ExitCode);
                        return await Fallback(red ? RemoteLaneOutcomeCode.RemoteRed : RemoteLaneOutcomeCode.TrxIncomplete,
                            result, reason, failing).ConfigureAwait(false);
                    }
                    if (check.ExclusiveResourceKeys.Count > 0 && trx.NotExecutedTestCount is not 0)
                    {
                        var projectDirectory = string.IsNullOrWhiteSpace(check.Project) ? null :
                            Path.GetDirectoryName(Path.GetFullPath(Path.Combine(_worktreePath, check.Project)));
                        var skips = RemoteLaneNotExecutedDecision.Decide(trx.NotExecutedTestCount,
                            RemoteLaneNotExecutedIdentityReader.Read(result.TestResultPaths),
                            DeclaredStaticSkipScanner.Scan(projectDirectory));
                        if (!skips.Accept)
                        {
                            try { _onEvent?.Invoke($"REMOTE_LANE_NOT_EXECUTED lane={check.Name} first_undeclared={skips.FirstUndeclared}"); }
                            catch { }
                            return await Fallback(RemoteLaneOutcomeCode.UnexpectedNotExecuted, result,
                                reason: $"not_executed={trx.NotExecutedTestCount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}").ConfigureAwait(false);
                        }
                    }
                    var receiptPrefix = takeover?.LocalStarted == true && Path.GetDirectoryName(_attemptPrefix) is { Length: > 0 } root
                        ? Path.Combine(root, "remote-lanes", GoalAcceptanceVerifier.ShortHash(check.Name), "receipt") : _attemptPrefix;
                    var paths = GoalAcceptanceVerifierTestTelemetry.CopyCompletedTestReceiptsToAttemptFolder(result.TestResultPaths, receiptPrefix);
                    // Custody is part of acceptance: a missing or unretained receipt falls back too.
                    var folder = Path.GetDirectoryName(receiptPrefix);
                    if (paths is null || paths.Count == 0 || string.IsNullOrWhiteSpace(folder) ||
                        paths.Any(path => !File.Exists(path) ||
                            !Path.GetFullPath(path).StartsWith(Path.GetFullPath(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                        return await Fallback(RemoteLaneOutcomeCode.TrxIncomplete, result).ConfigureAwait(false);
                    var retained = GoalAcceptanceVerifierTestTelemetry.InspectTrxCompletionEvidence(paths);
                    var retainedDecision = GoalAcceptanceVerifierTestTelemetry.DecideTestShardCompletion(
                        new GoalAcceptanceVerifier.CommandResult(result.ExitCode, ""), retained, requireTrxEvidence: true);
                    if (retainedDecision.Passed != decision.Passed || retainedDecision.FailedPredicate != decision.FailedPredicate ||
                        (!decision.Passed && !failing.SequenceEqual(GoalAcceptanceVerifierTestTelemetry.ExtractTrxFailureIdentities(paths))))
                        return await Fallback(RemoteLaneOutcomeCode.TrxIncomplete, result).ConfigureAwait(false);
                    var accepted = new AcceptanceCheckResult(check.Name, decision.Passed, result.ExitCode,
                        decision.Passed ? null : $"Remote tests failed on {entry.Id}.",
                        ResultSummary: $"remote-executor={entry.Id}", TestResultPaths: paths,
                        TestResultAttemptId: _cache.AttemptId, ExecutedTestCount: trx.ExecutedTestCount,
                        DiscoveredTestCount: trx.DiscoveredTestCount, CompletionDecision: decision, TestProjectPath: check.Project,
                        FailureClassification: decision.FailedPredicate, FailingTestIdentities: decision.Passed ? null : failing)
                    { LaneToolResolution = result.LaneToolResolution };
                    foreach (var path in paths)
                        accepted = NormalizedGateResultStep.Apply(accepted, path, NormalizedGateResultStep.TrxSourceLabel);
                    inspectingTrx = false;
                    var detail = Detail();
                    var reportedDuration = detail.LastStatus is { } status
                        ? new SshRemoteLaneStatus(status).ReadExecutionDuration("seconds") : null;
                    if (takeover?.Winner == RemoteLaneExecution.Local) return Discard(result);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (takeover?.TryDecide(RemoteLaneExecution.Remote) == false) return Discard(result);
                    // Timing, like receipts, comes only from the deciding execution.
                    var executionElapsed = RecordTiming(decision.Passed ? "passed" : "failed", reportedDuration);
                    // Preserve the accepted-offer progress sample when the handle supplies no runner timing.
                    var submitElapsed = _clock.GetUtcNow() - submittedAt;
                    var remoteDuration = executionElapsed ?? (submitElapsed > TimeSpan.Zero ? submitElapsed : TimeSpan.Zero);
                    Record(request, decision.Passed ? RemoteLaneOutcomeCode.Accepted : RemoteLaneOutcomeCode.RemoteRed,
                        result, attempt: detail, admission: admission, verdict: accepted, handle: handle);
                    Release(entry.Id, check.Name);
                    Abandon(handle);
                    return new(request, null, accepted, remoteDuration, admission);
                }
                // Cadence uses real time; decisions use only the injected clock.
                await Task.Delay(_pollInterval, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            if (takeover?.Winner == RemoteLaneExecution.Local) return CompleteSuperseded();
            var elapsedAtCancellation = handle?.ExecutionElapsed;
            if (handle is not null) Abandon(handle, requestCancellation: true);
            Release(entry.Id, check.Name);
            if (recordTiming is not null)
            {
                var cancellation = handle as IRemoteLaneQueuedJobCancellation ??
                    (ex as RemoteLaneSubmissionCanceledException)?.Cancellation;
                var terminalElapsed = cancellation is not null
                    ? await cancellation.ReadCanceledExecutionElapsedAsync().ConfigureAwait(false) : null;
                if ((terminalElapsed ?? elapsedAtCancellation) is { } elapsed)
                    recordTiming(new(elapsed, "canceled", "remote"));
            }
            throw;
        }
        catch (TimeoutException) when (takeover is not null && handle is null)
        {
            return await Fallback(RemoteLaneOutcomeCode.LaneTimeout).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            exceptionMessage = ex.Message;
            return await Fallback(inspectingTrx ? RemoteLaneOutcomeCode.TrxIncomplete : RemoteLaneOutcomeCode.Unreachable,
                observedResult, reason: $"{ex.GetType().Name}: {ex.Message}").ConfigureAwait(false);
        }
        finally
        {
            occupancy?.End(request.Lane, _clock.GetUtcNow());
        }

        async Task<RemoteLaneSubmission> SubmitAsync()
        {
            if (takeover is null) return await _executor.SubmitAsync(request, cancellationToken).ConfigureAwait(false);
            using var submitLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var remaining = timeout - takeover.Elapsed;
            if (remaining <= TimeSpan.Zero) throw new TimeoutException();
            submitLifetime.CancelAfter(remaining);
            var submitToken = submitLifetime.Token;
            var submit = Task.Run(() => _executor.SubmitAsync(request, submitToken));
            try { return await submit.WaitAsync(submitToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (submitLifetime.IsCancellationRequested)
            {
                if (cancellationToken.IsCancellationRequested && takeover.Winner != RemoteLaneExecution.Local)
                {
                    // Let the executor surface the queued job's cancellation receipt before recording gate timing.
                    try { await submit.WaitAsync(CanceledSubmissionDrainTimeout).ConfigureAwait(false); }
                    catch (RemoteLaneSubmissionCanceledException) { throw; }
                    catch (Exception) { /* Preserve gate cancellation when the executor has no receipt. */ }
                }
                RemoteLaneTakeover.Observe(CleanupLateSubmissionAsync(submit));
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException();
            }
        }

        async Task CleanupLateSubmissionAsync(Task<RemoteLaneSubmission> submitted)
        {
            if ((await submitted.ConfigureAwait(false)).Handle is not { } lateHandle) return;
            try
            {
                if (takeover?.Winner == RemoteLaneExecution.Local && lateHandle.TryGetResult() is { } late)
                {
                    takeover.ReportRemoteCompletion();
                    ReportDiscard(late, lateHandle);
                }
            }
            finally
            {
                try { (lateHandle as IRemoteLaneQueuedJobCancellation)?.RequestQueuedJobCancellation(); }
                finally { lateHandle.Abandon(); }
            }
        }

        RemoteLaneOutcome CompleteSuperseded()
        {
            var late = observedResult;
            if (late is null && handle is not null)
            {
                try { late = handle.TryGetResult(); } catch (Exception) { }
                if (late is not null) takeover!.ReportRemoteCompletion();
            }
            if (late is not null) return Discard(late);
            Record(request, RemoteLaneOutcomeCode.SupersededByLocal, attempt: Detail(), admission: admission, handle: handle);
            if (handle is not null) Abandon(handle, requestCancellation: true);
            Release(entry.Id, check.Name);
            return new(request, null, null, Admission: admission);
        }

        void ReportDiscard(RemoteLaneResult result, IRemoteLaneHandle? completedHandle)
        {
            takeover!.Report("remote-lane-discard", RemoteLaneExecution.Remote);
            Record(request, RemoteLaneOutcomeCode.DiscardedAfterDecision, result, admission: admission, handle: completedHandle);
        }

        RemoteLaneOutcome Discard(RemoteLaneResult result)
        {
            ReportDiscard(result, handle);
            if (handle is not null) Abandon(handle, requestCancellation: true);
            Release(entry.Id, check.Name);
            return new(request, null, null, Admission: admission);
        }

        async Task<RemoteLaneOutcome> Fallback(RemoteLaneOutcomeCode code, RemoteLaneResult? result = null,
            string? reason = null, IReadOnlyList<string>? failing = null)
        {
            if (takeover?.Winner == RemoteLaneExecution.Local) return CompleteSuperseded();
            RecordTiming(cancellationToken.IsCancellationRequested ? "canceled" : "failed");
            KeyValuePair<int, IDisposable>? slot;
            IDisposable? keyClaim;
            lock (_gate)
            {
                _retired.Add(entry.Id);
                slot = TakeSlot(entry.Id, check.Name);
                _keyClaims.Remove(check.Name, out keyClaim);
            }
            if (observedResult is null && result is null && handle is IRemoteLaneQueuedJobCancellation cancellation)
                try { cancellation.RequestQueuedJobCancellation(); }
                catch (Exception) { /* Best effort; cannot change fallback. */ }
            RemoteLaneRunnerLogCapture? capture = null;
            if (handle is IRemoteLaneAttemptDiagnosticsSource source)
            {
                var captureStartedAt = _clock.GetUtcNow();
                try
                {
                    using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    bound.CancelAfter(TimeSpan.FromSeconds(30));
                    // The source bounds its transport and file reads and returns after its cleanup.
                    capture = await source.CaptureRunnerLogAsync(bound.Token).WaitAsync(bound.Token).ConfigureAwait(false);
                }
                catch (Exception) { /* Diagnostics cannot change fallback. */ }
                finally { captureTiming = new(captureStartedAt, _clock.GetUtcNow()); }
            }
            keyClaim?.Dispose();
            if (slot is { } held)
            {
                RemoteExecutorOccupancy.Release(_occupancyRoot, entry.Id, _cache.AttemptId, held.Key);
                held.Value.Dispose();
            }
            if (code == RemoteLaneOutcomeCode.RemoteRed && reason is not null && capture?.Path is { } tailPath)
                reason = RemoteLaneRunnerTailDiagnostics.AppendTo(reason, tailPath);
            if (takeover?.Winner == RemoteLaneExecution.Local) return CompleteSuperseded();
            var outcome = new RemoteLaneOutcome(request, handle, null, Admission: admission);
            Record(request, code, result, reason, Detail(capture), admission: admission, handle: handle,
                deferred: code == RemoteLaneOutcomeCode.RemoteRed && takeover is not null ? takeover : null,
                failing: failing);
            return outcome;
        }

        TimeSpan? RecordTiming(string status, TimeSpan? reportedDuration = null)
        {
            var elapsed = handle?.ExecutionElapsed ?? reportedDuration;
            if (elapsed is { } duration)
                recordTiming?.Invoke(new(duration, status, "remote"));
            return elapsed;
        }

        RemoteLaneHandleDiagnostics? Snapshot()
        {
            try
            {
                var snapshot = (handle as IRemoteLaneAttemptDiagnosticsSource)?.Snapshot();
                return snapshot is null ? null : new(snapshot.Poll,
                    Array.AsReadOnly(snapshot.Fetches.ToArray()), snapshot.LastStatus?.Clone());
            }
            catch (Exception) { /* Optional diagnostics cannot change the decision. */ }
            return null;
        }

        RemoteLaneAttemptDetail Detail(RemoteLaneRunnerLogCapture? capture = null)
        {
            var snapshot = leaseDecision is null ? Snapshot() : leaseDecision.Snapshot;
            return new(capture?.FailedStep is { } failed ? steps.Concat([failed]).ToArray() : steps,
                snapshot?.Poll, snapshot?.Fetches ?? [], snapshot?.LastStatus, capture?.Path, exceptionMessage,
                leaseDecision, captureTiming);
        }
    }

    internal static RemoteLaneOutcomeCode? BindingMismatch(RemoteLaneRequest request, RemoteLaneResult result)
    {
        if (result.VerifyingCommitSha != request.VerifyingCommitSha) return RemoteLaneOutcomeCode.BindingMismatchCommit;
        if (result.ObservedTreeSha != request.CandidateTreeSha) return RemoteLaneOutcomeCode.BindingMismatchTree;
        if (result.MainSha != request.MainSha) return RemoteLaneOutcomeCode.BindingMismatchMain;
        if (result.FilterHash != request.FilterHash || result.Lane != request.Lane) return RemoteLaneOutcomeCode.BindingMismatchFilter;
        if (result.ExecutorId != request.ExecutorId) return RemoteLaneOutcomeCode.BindingMismatchExecutor;
        if (result.ManifestIdentity != request.ManifestIdentity) return RemoteLaneOutcomeCode.BindingMismatchManifest;
        if (!AcceptanceDeclaredTestSettings.Equal(request.TestSettings, result.TestSettings)) return RemoteLaneOutcomeCode.BindingMismatchTestSettings;
        return null;
    }

    private void Record(RemoteLaneRequest request, RemoteLaneOutcomeCode code, RemoteLaneResult? result = null,
        string? reason = null, RemoteLaneAttemptDetail? attempt = null,
        IReadOnlyList<RemoteExecutorOccupancyEntry>? occupancy = null, RemoteLaneAdmissionRecord? admission = null,
        AcceptanceCheckResult? verdict = null, IRemoteLaneHandle? handle = null,
        RemoteLaneTakeover? deferred = null, IReadOnlyList<string>? failing = null)
    {
        var usage = RemoteLaneResourceUsage.TryRead(attempt?.LastStatus);
        var phases = attempt is null ? null : RemoteLanePhaseTimings.Compute(
            attempt.Steps, attempt.LastStatus, result?.TestResultPaths, attempt.Fetches);
        AcceptanceLaneWaitCollector.Occurrence? wait;
        lock (_gate) _waits.TryGetValue(request.Lane, out wait);
        if (result is null || BindingMismatch(request, result) is null) wait?.RemotePhases(phases);
        var faultOwner = code is RemoteLaneOutcomeCode.Accepted or RemoteLaneOutcomeCode.NotEligibleExclusiveResource or
            RemoteLaneOutcomeCode.ExecutorBusy or RemoteLaneOutcomeCode.OfferSkippedNoExecutor or
            RemoteLaneOutcomeCode.ExecutorToolsMismatch or RemoteLaneOutcomeCode.ShadowPreemptRequested or
            RemoteLaneOutcomeCode.DiscardedAfterDecision || verdict is not null ? null :
            code == RemoteLaneOutcomeCode.RemoteRed ? "unattributed" : "executor";
        var row = new RemoteExecutorHealthRecord(_clock.GetUtcNow(), request.ExecutorId,
            request.AttemptId, request.Lane, code,
            deferred is null ? RemoteLaneFaultOwner.Resolve(faultOwner, attempt?.LastStatus, request.AttemptId) : null,
            new(request.ExecutorId, request.Lane, request.VerifyingCommitSha, request.CandidateTreeSha,
                request.MainSha, request.FilterHash, request.ManifestIdentity),
            result is null ? null : new(result.ExecutorId, result.Lane, result.VerifyingCommitSha, result.ObservedTreeSha,
                result.MainSha, result.FilterHash, result.ManifestIdentity), reason, Attempt: attempt, Occupancy: occupancy,
            RemoteTestHostCpuSeconds: usage?.TestHostCpuSeconds, RemoteTestHostPeakWorkingSetBytes: usage?.TestHostPeakWorkingSetBytes,
            RemoteAvailableMemoryMbMin: usage?.AvailableMemoryMbMin, RemoteResourceSamples: usage?.ResourceSamples,
            Phases: phases,
            TestHostBudget: request.TestHostBudget, Admission: admission, PlannedSeconds: request.PlannedSeconds,
            RemoteExecutedCount: code == RemoteLaneOutcomeCode.RemoteRed ? verdict?.ExecutedTestCount : null,
            RemoteFailingTests: code != RemoteLaneOutcomeCode.RemoteRed ? null :
                failing is { Count: > 0 } ? failing : verdict?.FailingTestIdentities)
        {
            IgnoredTrx = (handle as IRemoteLaneIgnoredTrxSource)?.IgnoredTrx ?? []
        };
        if (deferred is null) RemoteExecutorHealthLedger.Append(_ledgerPath, row);
        else
        {
            bool disposed;
            lock (_gate)
            {
                disposed = _disposed;
                if (!disposed) _pendingRemoteRed.Add(deferred, row);
            }
            if (disposed) AppendFallbackRecord(row, null);
        }
        try
        {
            var compactReason = string.IsNullOrWhiteSpace(reason) ? "none" :
                System.Text.RegularExpressions.Regex.Replace(reason, @"\s+", " ").Trim();
            if (compactReason.Length > 200) compactReason = compactReason[..200];
            OfferOutcomes?.Record(request.Lane, System.Text.Json.JsonNamingPolicy.KebabCaseLower.ConvertName(code.ToString()), compactReason);
            var lane = request.Lane.Any(char.IsWhiteSpace) ? $"\"{request.Lane.Replace('"', '\'')}\"" : request.Lane;
            _onEvent?.Invoke($"REMOTE_LANE executor={(string.IsNullOrEmpty(request.ExecutorId) ? "none" : request.ExecutorId)} " +
                $"lane={lane} attempt={request.AttemptId} outcome={System.Text.Json.JsonNamingPolicy.KebabCaseLower.ConvertName(code.ToString())} reason={compactReason}");
        }
        catch (Exception) { /* Event reporting is observational. */ }
        _onOutcome?.Invoke(request.Lane, code);
    }

    internal void CompleteFallback(RemoteLaneTakeover? takeover,
        (RemoteLaneOutcome? Outcome, RemoteLaneTakeover? Takeover) queued, AcceptanceCheckResult? local)
    {
        if ((takeover ?? queued.Takeover) is not { } attempt) return;
        FinalizeFallbackRecord(attempt, local);
        if (queued.Outcome is { } outcome) PollLateOnce(outcome, queued.Takeover);
    }

    private void FinalizeFallbackRecord(RemoteLaneTakeover takeover, AcceptanceCheckResult? local)
    {
        RemoteExecutorHealthRecord? row;
        lock (_gate)
        {
            if (!_pendingRemoteRed.Remove(takeover, out row)) return;
        }
        AppendFallbackRecord(row, local);
    }

    private void AppendFallbackRecord(RemoteExecutorHealthRecord row, AcceptanceCheckResult? local)
    {
        if (local is null || local.Name != row.Lane || local.TestResultIsExplicitCrossAttemptReuse ||
            (local.TestResultAttemptId is { } attempt && attempt != row.GateAttemptId) ||
            _cache.AttemptId != row.GateAttemptId || _cache.VerifyingCommitSha != row.Expected.Commit)
            local = null;

        IReadOnlyList<string>? failures = local switch
        {
            { Passed: true } => [],
            { LaneRerun: { Outcome: AcceptanceLaneRerunEvidence.ConfirmedFailure,
                RerunPredicate: AcceptanceShardCompletionPredicates.FailingTrx } rerun } => rerun.RerunFailingTestIdentities,
            { LaneRerun: null, CompletionDecision.FailedPredicate: AcceptanceShardCompletionPredicates.FailingTrx }
                => local.FailingTestIdentities,
            _ => null
        };
        var reproduced = failures is { Count: > 0 } && row.RemoteFailingTests is { } remote &&
            failures.Where(identity => !string.IsNullOrWhiteSpace(identity)).Intersect(remote, StringComparer.Ordinal).Any();
        RemoteExecutorHealthLedger.Append(_ledgerPath, row with
        {
            FaultOwner = RemoteLaneFaultOwner.Resolve(reproduced ? "candidate" : "unattributed",
                row.Attempt?.LastStatus, row.GateAttemptId),
            LocalVerdict = failures is null ? "unavailable" : local!.Passed ? "passed" : "failed",
            LocalFailingTests = failures
        });
    }

    internal void PollLateOnce(RemoteLaneOutcome outcome, RemoteLaneTakeover? takeover = null)
    {
        if (outcome.Handle is not { } handle) return;
        try
        {
            if (handle.TryGetResult() is { } late)
            {
                takeover?.ReportRemoteCompletion();
                takeover?.Report("remote-lane-discard", RemoteLaneExecution.Remote);
                Record(outcome.Request, RemoteLaneOutcomeCode.LateAfterFallback, late, admission: outcome.Admission, handle: handle);
            }
        }
        catch (Exception) { /* Diagnostics cannot change the local verdict. */ }
        finally { Abandon(handle); }
    }

    private void Abandon(IRemoteLaneHandle handle, bool requestCancellation = false)
    {
        lock (_gate) { if (!_handles.Remove(handle)) return; }
        // Only the owner that removed the handle may cancel it; AbandonAll may already own cleanup.
        if (requestCancellation)
            try { (handle as IRemoteLaneQueuedJobCancellation)?.RequestQueuedJobCancellation(); }
            catch (Exception) { /* Best effort; preserve cancellation. */ }
        try { handle.Abandon(); }
        catch (Exception) { /* Best effort; no remote fault can fail a goal. */ }
    }

    internal void AbandonAll()
    {
        IRemoteLaneHandle[] handles;
        lock (_gate) { handles = _handles.ToArray(); _handles.Clear(); }
        foreach (var handle in handles)
        {
            try { (handle as IRemoteLaneQueuedJobCancellation)?.RequestQueuedJobCancellation(); }
            catch (Exception) { /* Best effort; cannot change cancellation. */ }
            try { handle.Abandon(); }
            catch (Exception) { /* Best effort; no remote fault can fail a goal. */ }
        }
        ReleaseAllClaims();
    }

    public void Dispose()
    {
        RemoteExecutorHealthRecord[] pending;
        lock (_gate)
        {
            _disposed = true;
            pending = _pendingRemoteRed.Values.ToArray();
            _pendingRemoteRed.Clear();
        }
        foreach (var row in pending) AppendFallbackRecord(row, null);
        AbandonAll();
        ReleaseAllClaims();
        _arbiter.Dispose();
    }

    private void ReleaseAllClaims()
    {
        lock (_gate)
        {
            foreach (var (executorId, slots) in _claims)
            {
                foreach (var (slotIndex, claim) in slots)
                {
                    RemoteExecutorOccupancy.Release(_occupancyRoot, executorId, _cache.AttemptId, slotIndex);
                    claim.Dispose();
                }
            }
            _claims.Clear();
            _reservations.Clear();
            foreach (var claim in _keyClaims.Values) claim.Dispose();
            _keyClaims.Clear();
        }
    }
}
