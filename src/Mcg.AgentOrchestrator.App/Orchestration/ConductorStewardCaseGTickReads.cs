using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ConductorStewardCaseGTickReads(
    Func<IEnumerable<ConductorGroupedGateAttempt>> readGroupedAttempts,
    Func<GoalId, string> journalDirectory,
    Func<string, GoalId, bool>? readLandingEvidence = null)
{
    private Lazy<ConductorGroupedGateAttempt[]>? _groupedAttempts;
    private readonly Dictionary<GoalId, (JournalFingerprint Fingerprint, bool Result)> _landingEvidence = new();

    internal void BeginTick() => _groupedAttempts = null;

    internal bool InUnreconciledGroupedGate(GoalId goalId)
    {
        // Share failures too, so a broken attempt record cannot cause repeated scans within one tick.
        _groupedAttempts ??= new(() => readGroupedAttempts().ToArray());
        return _groupedAttempts.Value.Any(attempt => attempt.ReconciledAt is null &&
            attempt.Members.Any(member => member.GoalId == goalId.Value));
    }

    internal bool HasLandingEvidence(Goal goal)
    {
        var directory = journalDirectory(goal.Id);
        var before = TryGetJournalFingerprint(directory, goal.Id);
        if (before is { } fingerprint && _landingEvidence.TryGetValue(goal.Id, out var cached) &&
            cached.Fingerprint == fingerprint)
            return cached.Result;

        _landingEvidence.Remove(goal.Id);
        var result = readLandingEvidence is null
            ? GoalOperationJournal.HasCompletedLandingEvidence(GoalOperationJournal.Read(directory, goal.Id))
            : readLandingEvidence(directory, goal.Id);
        if (before is { } readVersion && TryGetJournalFingerprint(directory, goal.Id) == readVersion)
            _landingEvidence[goal.Id] = (readVersion, result);
        return result;
    }

    private static JournalFingerprint? TryGetJournalFingerprint(string directory, GoalId goalId)
    {
        var path = GoalOperationJournal.PathFor(directory, goalId);
        try
        {
            // ReadPaths can merge both active files, and only consults the archive when both are absent.
            var plain = ReadFileVersion(path);
            var compressed = ReadFileVersion(path + ".gz");
            var archive = plain is null && compressed is null
                ? ReadFileVersion(GoalOperationJournal.ArchivePathFor(directory, goalId))
                : null;
            return new(path, plain, compressed, archive);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A metadata failure cannot decide the outcome of the journal read.
            return null;
        }
    }

    private static JournalFileVersion? ReadFileVersion(string path)
    {
        var file = new FileInfo(path);
        try
        {
            return new(file.Length, file.LastWriteTimeUtc);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private readonly record struct JournalFingerprint(
        string Path, JournalFileVersion? Plain, JournalFileVersion? Compressed, JournalFileVersion? Archive);

    private readonly record struct JournalFileVersion(long Length, DateTime LastWriteUtc);
}
