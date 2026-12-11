using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

// A root becomes disposable only after the stored goal and its lease both prove eligibility.
internal sealed class TerminalBuildRootRetention(
    DotnetBuildStorageRoot storageRoot,
    IOwnedRunRootStore ownedRoots,
    Func<int, DateTimeOffset?, TerminalBuildRootOwnerInspection> inspectOwner,
    TimeProvider timeProvider,
    Func<string, TerminalBuildRootRetainedBytes.Measurement>? measureRoot = null,
    DirectorySizeWalker? walker = null)
{
    public TerminalBuildRootRetentionResult Run(
        IReadOnlyList<StoredGoalRetentionFact> goals, int retentionDays, int maxReclaims, long? maxBytes,
        GoalBuildRootIndex index, IReadOnlyList<GoalBuildRootIndexRow> indexed,
        IReadOnlySet<string> selected, IGoalBuildRootFileSystem files, Action<GoalBuildRootIndexRow>? defer = null)
    {
        var skipped = new Dictionary<TerminalBuildRootSkipReason, int>();
        var reclaimed = new List<string>();
        var targets = new List<BuildRootReclaimTarget>();
        var retained = new TerminalBuildRootRetainedBytes();
        long bytes = 0;
        ArgumentOutOfRangeException.ThrowIfNegative(retentionDays);
        ArgumentOutOfRangeException.ThrowIfNegative(maxReclaims);
        if (maxBytes is < 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        if (retentionDays == 0 && maxBytes is null)
            return new(0, 0, skipped, reclaimed, string.Empty, retained);
        var byReason = new Dictionary<string, long>(StringComparer.Ordinal);
        ArgumentNullException.ThrowIfNull(inspectOwner);
        var now = timeProvider.GetUtcNow();
        var cutoff = now.AddDays(-retentionDays);
        var reclaimFolder = Path.Combine(storageRoot.RootPath, "goal-root-reclaim");
        var policy = FormattableString.Invariant($"terminal-goal window-days={retentionDays}");
        if (maxBytes is { } max)
            policy += FormattableString.Invariant($" max-bytes={max}");
        var attempts = 0;
        var byPrefix = goals.Where(goal => goal.GoalId.Length >= 8)
            .GroupBy(goal => goal.GoalId[..8], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);

        void Skip(TerminalBuildRootSkipReason reason) => skipped[reason] = skipped.GetValueOrDefault(reason) + 1;

        void Record(string root, string observation, string targetPolicy, BuildRootReclaimOutcome outcome,
            string reason, (long Files, long Bytes) size) =>
            targets.Add(new(root, BuildRootReclaimTarget.TerminalGoalRetention, observation,
                targetPolicy, outcome, reason, size.Files, size.Bytes));

        void SkipTarget(string root, string observation, TerminalBuildRootSkipReason reason, (long Files, long Bytes) size)
        {
            Skip(reason);
            Record(root, observation, policy, BuildRootReclaimOutcome.Kept,
                BuildRootReclaimTarget.FormatReason(reason), size);
        }

        void KeepIneligible(string root, string observation, bool withinWindow, (long Files, long Bytes) size)
        {
            if (withinWindow)
                SkipTarget(root, observation, TerminalBuildRootSkipReason.WithinWindow, size);
            else
                Record(root, observation, policy, BuildRootReclaimOutcome.Kept, "not-eligible", size);
        }

        bool Remove(string renamed, string original, string reason, string observation, string targetPolicy,
            (long Files, long Bytes)? measurement = null, (long Files, long Bytes)? receiptSize = null)
        {
            try
            {
                // New candidates were measured before detaching. Leftovers need their own live measurement.
                var size = measurement ?? BuildRootReclaimTarget.MeasureForRemoval(renamed);
                measurement = size;
                Directory.Delete(renamed, recursive: true);
                bytes += size.Bytes;
                if (size.Bytes > 0) byReason[reason] = byReason.GetValueOrDefault(reason) + size.Bytes;
                reclaimed.Add(original);
                Record(original, observation, targetPolicy, BuildRootReclaimOutcome.Reclaimed, reason, receiptSize ?? size);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Skip(TerminalBuildRootSkipReason.RemovalFailed);
                Record(original, observation, targetPolicy, BuildRootReclaimOutcome.Failed, "removal-failed",
                    receiptSize ?? measurement ?? BuildRootReclaimTarget.MeasureTree(renamed));
                return false;
            }
        }

        string[] Children(string folder, out bool listed)
        {
            listed = false;
            FileAttributes? attributes = null;
            try
            {
                attributes = File.GetAttributes(folder);
                if ((attributes.Value & FileAttributes.Directory) == 0)
                {
                    listed = true;
                    return [];
                }
                if (!IsContainedDirectory(folder))
                {
                    Skip(TerminalBuildRootSkipReason.NotContained);
                    return [];
                }
                var children = Directory.GetDirectories(folder).OrderBy(path => path, StringComparer.Ordinal).ToArray();
                listed = true;
                return children;
            }
            catch (Exception ex) when (attributes is null && ex is (DirectoryNotFoundException or FileNotFoundException))
            {
                listed = true;
                return [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Skip(TerminalBuildRootSkipReason.NotContained);
                return [];
            }
        }

        foreach (var leftover in Children(reclaimFolder, out _))
        {
            if (!IsContainedDirectory(leftover))
                Skip(TerminalBuildRootSkipReason.NotContained);
            else if (attempts >= maxReclaims)
                Skip(TerminalBuildRootSkipReason.BudgetExhausted);
            else
            {
                attempts++;
                Remove(leftover, leftover, "leftover", "detached reclaim leftover", "leftover");
            }
        }

        var measure = measureRoot ?? files.Measure;
        TerminalBuildRootRetainedBytes.Measurement MeasureAndRecord(GoalBuildRootIndexRow row)
        {
            var size = measure(row.RootPath);
            index.RecordSize(row, size);
            return size;
        }

        var roots = new List<(string Root, TerminalBuildRootRetainedBytes.Measurement Size)>(indexed.Count);
        var categories = new Dictionary<string, TerminalBuildRootRetainedBytes.Category>();
        var removed = new HashSet<string>(GoalBuildRootIndex.PathComparer);
        var candidates = new List<(GoalBuildRootIndexRow Row, TerminalBuildRootRetainedBytes.Measurement Size,
            GoalBuildRootLease Lease, bool WithinWindow, TerminalBuildRootOwnerInspection Inspection)>();

        foreach (var row in indexed.OrderBy(row => row.RootPath, StringComparer.Ordinal))
        {
            var root = row.RootPath;
            var prefix = Path.GetFileName(root);
            byPrefix.TryGetValue(prefix, out var facts);
            var isActive = facts?.Any(fact => fact.Status is not
                (GoalStatus.Completed or GoalStatus.Cancelled or GoalStatus.Superseded)) == true;
            if (isActive) categories[root] = TerminalBuildRootRetainedBytes.Category.NotTerminal;
            if (!selected.Contains(root) || !row.HasOwner)
            {
                if (row.LastKnownSize is { } knownSize)
                    roots.Add((root, knownSize));
                else
                    retained.AddUnmeasuredRoot();
                continue;
            }
            if (facts is null || facts.Select(fact => fact.GoalId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1 ||
                !StringComparer.OrdinalIgnoreCase.Equals(row.GoalId, facts[0].GoalId))
            {
                Skip(facts is null ? TerminalBuildRootSkipReason.GoalNotStored : TerminalBuildRootSkipReason.GoalPrefixAmbiguous);
                if (row.LastKnownSize is { } lastKnownSize)
                    roots.Add((root, lastKnownSize));
                else
                    retained.AddUnmeasuredRoot();
                continue;
            }

            var size = row.LastKnownSize;
            if (!GoalBuildRootIndex.IsGoalRoot(storageRoot, root) || !IsContainedDirectory(root) ||
                (Directory.Exists(reclaimFolder) && !IsContainedDirectory(reclaimFolder)))
            {
                Skip(TerminalBuildRootSkipReason.NotContained);
            }
            else if (isActive)
            {
                size = row.LastKnownSize ?? MeasureAndRecord(row);
                Skip(TerminalBuildRootSkipReason.GoalNotTerminal);
            }
            else if (files.ReadLease(root) is not { LastUsed: { } } lease || !row.Matches(lease))
            {
                SkipTarget(root, "lease unreadable or changed", TerminalBuildRootSkipReason.LeaseUnreadable,
                    size.GetValueOrDefault().TargetSize);
            }
            else if (ownedRoots.ReadRegisteredPaths([root]).Contains(root))
            {
                size = row.LastKnownSize ?? MeasureAndRecord(row);
                SkipTarget(root, "registered owned root", TerminalBuildRootSkipReason.RegisteredOwnedRoot, size.Value.TargetSize);
                categories[root] = TerminalBuildRootRetainedBytes.Category.RegisteredOwner;
            }
            else
            {
                size = MeasureAndRecord(row);
                var withinWindow = retentionDays > 0 &&
                    (lease.LastUsed > cutoff || facts.Any(fact => fact.UpdatedAt is null || fact.UpdatedAt > cutoff));
                var inspection = inspectOwner(lease.ProcessId, lease.StartedAt);
                if (inspection.ProtectsRoot) categories[root] = TerminalBuildRootRetainedBytes.Category.LiveOwner;
                else if (withinWindow) categories[root] = TerminalBuildRootRetainedBytes.Category.Window;
                candidates.Add((row, size.Value, lease, withinWindow, inspection));
            }
            if (size is { } measurement)
                roots.Add((root, measurement));
            else
                retained.AddUnmeasuredRoot();
        }

        var remainingBytes = roots.Sum(root => root.Size.Bytes ?? 0);
        foreach (var candidate in candidates.OrderBy(value => value.Lease.LastUsed)
                     .ThenBy(value => value.Row.RootPath, StringComparer.Ordinal))
        {
            var (row, size, lease, withinWindow, inspection) = candidate;
            var root = row.RootPath;
            var sizeEligible = maxBytes is { } limit && remainingBytes > limit && size.Complete;
            var ageEligible = retentionDays > 0 && !withinWindow;
            // Keep skip-count precedence independent of retained-byte attribution.
            if (withinWindow && !sizeEligible)
                SkipTarget(root, inspection.Evidence, TerminalBuildRootSkipReason.WithinWindow, size.TargetSize);
            else if (inspection.ProtectsRoot)
                SkipTarget(root, inspection.Evidence, TerminalBuildRootSkipReason.OwnerLive, size.TargetSize);
            else if (!ageEligible && !sizeEligible)
                KeepIneligible(root, inspection.Evidence, withinWindow, size.TargetSize);
            else if (attempts >= maxReclaims)
            {
                SkipTarget(root, inspection.Evidence, TerminalBuildRootSkipReason.BudgetExhausted, size.TargetSize);
                defer?.Invoke(row);
            }
            else
            {
                var renamed = Path.Combine(reclaimFolder, $"{Path.GetFileName(root)}-{timeProvider.GetUtcNow().UtcTicks}");
                var observation = inspection.Evidence;
                bool ConfirmOwner()
                {
                    if (files.ReadLease(root) is { } currentLease)
                    {
                        var currentInspection = inspectOwner(currentLease.ProcessId, currentLease.StartedAt);
                        observation = currentInspection.Evidence;
                        if (currentLease == lease && currentInspection == inspection && !currentInspection.ProtectsRoot &&
                            !ownedRoots.ReadRegisteredPaths([root]).Contains(root))
                            return true;
                    }
                    SkipTarget(root, observation, TerminalBuildRootSkipReason.OwnerLive, size.TargetSize);
                    categories[root] = TerminalBuildRootRetainedBytes.Category.LiveOwner;
                    return false;
                }

                if (!ConfirmOwner())
                    continue;
                attempts++;
                var liveSize = walker is null ? files.Measure(root) : TerminalBuildRootRetainedBytes.Measure(root, walker);
                index.RecordSize(row, liveSize);
                if (!liveSize.Complete)
                {
                    if (ageEligible)
                    {
                        Skip(TerminalBuildRootSkipReason.RemovalFailed);
                        Record(root, observation, policy, BuildRootReclaimOutcome.Failed, "removal-failed", size.TargetSize);
                    }
                    else
                        KeepIneligible(root, observation, withinWindow, size.TargetSize);
                    continue;
                }

                try
                {
                    // A creator can replace the lease while the size walk is in progress.
                    if (!index.WithCurrent(row, () =>
                    {
                        if (!IsContainedDirectory(root) || !ConfirmOwner())
                            return false;
                        Directory.CreateDirectory(reclaimFolder);
                        if (!IsContainedDirectory(reclaimFolder))
                            throw new IOException("Goal build root reclaim folder is outside storage.");
                        Directory.Move(root, renamed);
                        return true;
                    }))
                        continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    SkipTarget(root, observation, TerminalBuildRootSkipReason.Held, size.TargetSize);
                    continue;
                }
                if (Remove(renamed, root, ageEligible ? "age" : "size-budget", observation, policy,
                        liveSize.TargetSize, size.TargetSize))
                {
                    index.Remove(row);
                    remainingBytes -= size.Bytes ?? 0;
                    removed.Add(root);
                }
            }
        }

        foreach (var (root, size) in roots)
            if (!removed.Contains(root))
                retained.Add(size, categories.TryGetValue(root, out var category) ? category : null);

        var reasons = string.Join(",", Enum.GetValues<TerminalBuildRootSkipReason>()
            .Where(reason => skipped.GetValueOrDefault(reason) > 0)
            .Select(reason => $"{BuildRootReclaimTarget.FormatReason(reason)}:{skipped[reason]}"));
        var summary = FormattableString.Invariant(
            $"SWEEP_BUILD_ROOT_RETENTION window-days={retentionDays} reclaimed={reclaimed.Count} bytes={bytes} skipped={skipped.Values.Sum()} reasons={(reasons.Length == 0 ? "none" : reasons)}");
        var reclaimedByReason = string.Join(",", new[] { "age", "size-budget", "leftover" }
            .Where(byReason.ContainsKey)
            .Select(reason => FormattableString.Invariant($"{reason}:{byReason[reason]}")));
        return new(reclaimed.Count, bytes, skipped, reclaimed,
            summary + " " + retained.FormatReceiptFields(maxBytes) +
            $" reclaimed-bytes-by-reason={(reclaimedByReason.Length == 0 ? "none" : reclaimedByReason)}", retained)
        {
            ReclaimedBytesByReason = byReason.AsReadOnly(),
            Targets = targets.AsReadOnly()
        };
    }

    private bool IsContainedDirectory(string path)
    {
        try
        {
            if (!storageRoot.ContainsPath(path)) return false;
            for (var current = new DirectoryInfo(path); current is not null; current = current.Parent)
            {
                if ((current.Attributes & FileAttributes.ReparsePoint) != 0) return false;
                if (string.Equals(current.FullName, storageRoot.RootPath,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }

    internal static bool TryReadOwnerStartTime(JsonElement lease, out DateTimeOffset? startedAt)
    {
        startedAt = null;
        if (!lease.TryGetProperty("ownerProcessStartedAt", out var started) || started.ValueKind == JsonValueKind.Null)
            return true;
        if (started.ValueKind != JsonValueKind.String || !started.TryGetDateTimeOffset(out var parsed))
            return false;
        startedAt = parsed.ToUniversalTime();
        return true;
    }
}
