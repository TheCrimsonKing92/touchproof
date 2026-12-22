using Mcg.AgentOrchestrator.Infrastructure;
using CategoryTotal = Mcg.AgentOrchestrator.App.Orchestration.AcceptanceArtifactOwnerBackfill.CategoryTotal;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Tracks one sweep using the same per-file allocation rounding as the ownership inventory.
internal sealed class AcceptanceEvidenceByteBudget(long limit)
{
    private readonly Dictionary<string, GoalInventory> _goals = new(StringComparer.OrdinalIgnoreCase);

    internal long ProjectAllocatedBytes { get; private set; }
    internal long ReparsePoints { get; private set; }
    internal bool MeasurementComplete { get; private set; } = true;
    internal bool IsOverBudget => ProjectAllocatedBytes > limit;
    internal CategoryTotal Reclaimable { get; private set; }
    internal CategoryTotal Protected { get; private set; }
    internal CategoryTotal Unresolved { get; private set; }

    internal (IReadOnlyList<string> GoalDirectories, Exception? Failure) MeasureRoot(string root)
    {
        root = Path.GetFullPath(root);
        var prefixLength = root.Length + 1;
        var goals = new Dictionary<string, GoalInventory>(StringComparer.OrdinalIgnoreCase);
        var walk = DirectorySizeWalker.Default.MeasureDirectory(root, entry =>
        {
            var path = entry.Path!;
            var separator = path.IndexOf(Path.DirectorySeparatorChar, prefixLength);
            if (separator < 0 && (!entry.IsDirectory || entry.IsReparsePoint))
                return false;

            var goalPath = separator < 0 ? path : path[..separator];
            if (!goals.TryGetValue(goalPath, out var inventory))
                goals.Add(goalPath, inventory = new GoalInventory(goalPath));

            inventory.Observe(entry);
            return false; // The walker supplies lengths. The inventory applies per-file rounding.
        });

        var failure = walk.FirstFailure?.SourceException;
        if (!walk.Observed && failure is FileNotFoundException or DirectoryNotFoundException)
            return ([], null); // An attempt root is only created when its first attempt is written.

        MeasurementComplete &= walk.Complete;
        ReparsePoints += walk.ReparsePoints;
        foreach (var (path, inventory) in goals)
        {
            _goals.Add(path, inventory);
            ProjectAllocatedBytes += inventory.AllocatedBytes;
        }

        // The root walk cannot identify the failed subtree. Retry each observed goal separately.
        if (!walk.Complete)
        {
            foreach (var path in goals.Keys)
                RefreshGoalDirectory(path);
        }

        return (goals.Keys.OrderBy(Path.GetFileName, StringComparer.Ordinal).ToArray(), failure);
    }

    internal bool ContainsReparsePoints(string goalDirectory) => _goals[goalDirectory].ReparsePoints != 0;
    internal bool ContainsLinkedAttemptRecord(string goalDirectory) => _goals[goalDirectory].ContainsLinkedAttemptRecord;
    internal bool IsGoalMeasurementComplete(string goalDirectory) => _goals[goalDirectory].Complete;

    internal void RefreshGoalDirectory(string goalDirectory)
    {
        var previous = _goals[goalDirectory];
        var current = new GoalInventory(goalDirectory);
        var walk = DirectorySizeWalker.Default.MeasureDirectory(goalDirectory, entry =>
        {
            current.Observe(entry);
            return false;
        });
        current.ReparsePoints = walk.ReparsePoints;
        current.Complete = walk.Complete ||
            (!walk.Observed && walk.FirstFailure?.SourceException is FileNotFoundException or DirectoryNotFoundException);
        MeasurementComplete &= current.Complete;
        _goals[goalDirectory] = current;
        ProjectAllocatedBytes += current.AllocatedBytes - previous.AllocatedBytes;
        ReparsePoints += current.ReparsePoints - previous.ReparsePoints;
    }

    internal void RecordRemoval(string goalDirectory, string path)
    {
        var inventory = _goals[goalDirectory];
        if (inventory.Files.Remove(path, out var file))
        {
            inventory.AllocatedBytes -= file.AllocatedBytes;
            ProjectAllocatedBytes -= file.AllocatedBytes;
        }
    }

    internal void Classify(IReadOnlyList<EvidenceRetentionDecision> decisions, DateTimeOffset now)
    {
        var latest = new Dictionary<string, (EvidenceRetentionDecision Decision, int Index)>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < decisions.Count; index++)
        {
            var decision = decisions[index];
            if (decision.Family is EvidenceArtifactFamily.AcceptanceGateAttempts or EvidenceArtifactFamily.PreReviewEvidenceAttempts)
                latest[Path.GetFullPath(decision.Path)] = (decision, index);
        }

        foreach (var (goalDirectory, inventory) in _goals)
        {
            foreach (var (path, file) in inventory.Files)
            {
                EvidenceRetentionDecision? decision = null;
                var index = -1;
                for (string? ancestor = path; ancestor is not null; ancestor = Path.GetDirectoryName(ancestor))
                {
                    if (latest.TryGetValue(ancestor, out var observation) && observation.Index > index)
                        (decision, index) = observation;
                    if (ancestor.Equals(goalDirectory, StringComparison.OrdinalIgnoreCase))
                        break;
                }

                var category = inventory.Complete ? ClassifyFile(path, file, decision, now) : Category.Unresolved;
                switch (category)
                {
                    case Category.Reclaimable:
                        Reclaimable = Reclaimable.AddFile(file.AllocatedBytes);
                        break;
                    case Category.Protected:
                        Protected = Protected.AddFile(file.AllocatedBytes);
                        break;
                    case Category.Unresolved:
                        Unresolved = Unresolved.AddFile(file.AllocatedBytes);
                        break;
                }
            }
        }
    }

    internal string UnreachableReason()
    {
        var figures = FormattableString.Invariant(
            $"project-byte-budget-unreachable:protected-allocated-bytes={Protected.AllocatedBytes};unresolved-allocated-bytes={Unresolved.AllocatedBytes};budget-allocated-bytes={limit};reparse-points={ReparsePoints}");
        return MeasurementComplete ? figures : figures + ";measurement=incomplete";
    }

    private static Category ClassifyFile(string path, FileInventory file, EvidenceRetentionDecision? decision,
        DateTimeOffset now) => decision switch
    {
        { Action: EvidenceRetentionAction.DeferredLive or EvidenceRetentionAction.DeferredLease } => Category.Protected,
        { Action: EvidenceRetentionAction.RetainedUndecidable or EvidenceRetentionAction.Failed or
            EvidenceRetentionAction.DeferredLocked or EvidenceRetentionAction.Deleted } => Category.Unresolved,
        { Reason: "finished-attempt-summary-source-changed" or "goal-attributed-artifact-retained" } => Category.Unresolved,
        _ when decision is not null && EvidenceRetentionPolicy.IsOwnerRecordFaultReason(decision.Reason) => Category.Unresolved,
        { Reason: "final-attempt" or "last-failing-attempt" or "protected-attempt" or
            "terminal-attempt-unit-retained" or "retained-test-artifact-owner-metadata" or "retained-attempt-owner-metadata" or
            "trx-identities-preserved" or "trx-is-unreadable-or-has-no-test-identities" or
            "finished-attempt-keep-set" or "authoritative-ownership-index" or
            "acceptance-holder-unsettled" or StorageRetentionMaintenance.UnfinishedEvidenceWithinAgeLimit or
            StorageRetentionMaintenance.UnfinishedEvidencePastAgeLimit or StorageRetentionMaintenance.UnfinishedEvidenceUnreducible or
            StorageRetentionMaintenance.UnfinishedAttemptUnreconciled or StorageRetentionMaintenance.UnfinishedEvidenceNotSummarized or
            FinishedAttemptEvidenceSummary.FailureReason } => Category.Protected,
        null when AcceptanceArtifactOwnerRecord.IsCommittedPath(path) ||
            StorageRetentionMaintenance.IsAcceptanceSequenceIndex(path) ||
            path.EndsWith(".test-identities.json", StringComparison.OrdinalIgnoreCase) => Category.Protected,
        null or { OwnershipSource: EvidenceOwnershipSource.Unresolved } => Category.Unresolved,
        _ when now - file.LastWriteTimeUtc <= StorageRetentionMaintenance.WorkerCompressionAge => Category.Protected,
        _ => Category.Reclaimable
    };

    private enum Category { Reclaimable, Protected, Unresolved }

    private readonly record struct FileInventory(long AllocatedBytes, DateTime LastWriteTimeUtc);

    private sealed class GoalInventory(string goalDirectory)
    {
        internal Dictionary<string, FileInventory> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal long AllocatedBytes { get; set; }
        internal long ReparsePoints { get; set; }
        internal bool ContainsLinkedAttemptRecord { get; private set; }
        internal bool Complete { get; set; } = true;

        internal void Observe(DirectorySizeEntry entry)
        {
            if (entry.IsReparsePoint)
            {
                ReparsePoints++;
                var path = entry.Path!;
                ContainsLinkedAttemptRecord |= !entry.IsDirectory && path.EndsWith(".attempt.json", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(Path.GetDirectoryName(path), goalDirectory, StringComparison.OrdinalIgnoreCase);
            }
            else if (!entry.IsDirectory)
            {
                var allocated = AcceptanceArtifactOwnerBackfill.AllocatedBytes(entry.Length);
                Files.Add(entry.Path!, new FileInventory(allocated, entry.LastWriteTimeUtc));
                AllocatedBytes += allocated;
            }
        }
    }
}
