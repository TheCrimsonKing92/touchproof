using System.Globalization;
using System.IO.Enumeration;
using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class PreUpgradeBackupRetention
{
    private const int KeepNewest = 2;
    internal static readonly TimeSpan MinimumAge = TimeSpan.FromDays(3);

    private const string NewestReason = "pre-upgrade-backup-newest";
    private const string WithinAgeReason = "pre-upgrade-backup-within-age";
    private const string PastAgeReason = "pre-upgrade-backup-past-age";
    private const string LockedReason = "pre-upgrade-backup-locked";
    private const string StampUnreadableReason = "pre-upgrade-backup-stamp-unreadable";
    private const string NonmatchingReason = "pre-upgrade-backup-nonmatching";
    private const string ReparsePointReason = "pre-upgrade-backup-reparse-point";
    private const string EnumerationFailedReason = "pre-upgrade-backup-enumeration-failed";

    private static readonly Regex BackupName = new(
        @"\Apre-upgrade-(?<stamp>[0-9]{8}T[0-9]{6}Z)-.+\z", RegexOptions.CultureInvariant | RegexOptions.Singleline);
    private static readonly EnumerationOptions AllEntries = new() { AttributesToSkip = 0, IgnoreInaccessible = false };

    internal static void Sweep(string orchestratorDirectory, DateTimeOffset now, List<EvidenceRetentionDecision> decisions)
    {
        var backupsDirectory = new DirectoryInfo(Path.Combine(orchestratorDirectory, "backups"));
        FileSystemInfo[] entries;
        try
        {
            var attributes = File.GetAttributes(backupsDirectory.FullName);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                decisions.Add(Decision(backupsDirectory.FullName, EvidenceRetentionAction.Preserved, ReparsePointReason));
                return;
            }
            if ((attributes & FileAttributes.Directory) == 0) return;

            entries = backupsDirectory.EnumerateFileSystemInfos("*", AllEntries).ToArray();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            decisions.Add(Decision(backupsDirectory.FullName, EvidenceRetentionAction.DeferredLocked,
                EnumerationFailedReason, exceptionType: ex.GetType().Name));
            return;
        }

        var candidates = new List<(FileSystemInfo Entry, DateTimeOffset Stamp)>();
        foreach (var entry in entries.OrderBy(entry => entry.Name, StringComparer.Ordinal))
        {
            var match = BackupName.Match(entry.Name);
            if (!match.Success)
                decisions.Add(Decision(entry.FullName, EvidenceRetentionAction.Preserved, NonmatchingReason));
            else if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                decisions.Add(Decision(entry.FullName, EvidenceRetentionAction.Preserved, ReparsePointReason));
            else if ((entry.Attributes & FileAttributes.Directory) == 0)
                decisions.Add(Decision(entry.FullName, EvidenceRetentionAction.Preserved, NonmatchingReason));
            else if (DateTimeOffset.TryParseExact(match.Groups["stamp"].Value, "yyyyMMdd'T'HHmmss'Z'",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var stamp))
                candidates.Add((entry, stamp));
            else
                decisions.Add(Decision(entry.FullName, EvidenceRetentionAction.Preserved, StampUnreadableReason));
        }

        var ranked = candidates.OrderByDescending(candidate => candidate.Stamp)
            .ThenBy(candidate => candidate.Entry.Name, StringComparer.Ordinal).ToArray();
        for (var index = 0; index < ranked.Length; index++)
        {
            var (entry, stamp) = ranked[index];
            if (index < KeepNewest)
                decisions.Add(Decision(entry.FullName, EvidenceRetentionAction.Preserved, NewestReason));
            else if (now - stamp < MinimumAge)
                decisions.Add(Decision(entry.FullName, EvidenceRetentionAction.Preserved, WithinAgeReason));
            else
                decisions.Add(Reclaim(backupsDirectory.FullName, entry.FullName));
        }
    }

    private static EvidenceRetentionDecision Reclaim(string backupsPath, string path)
    {
        long attempted = 0;
        long reclaimed = 0;
        string? lockException = null;
        try
        {
            // Probe every regular file before making any changes to the backup copy.
            foreach (var (entry, attributes, length) in WalkBackup(backupsPath, path))
            {
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) continue;

                attempted = checked(attempted + length);
                try { using var probe = File.Open(entry, FileMode.Open, FileAccess.Read, FileShare.None); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    lockException ??= ex.GetType().Name;
                }
            }

            if (lockException is not null)
                return Decision(path, EvidenceRetentionAction.DeferredLocked, LockedReason, attempted, exceptionType: lockException);

            foreach (var (entry, attributes, length) in WalkBackup(backupsPath, path))
            {
                if ((attributes & FileAttributes.Directory) != 0)
                    Directory.Delete(entry);
                else if ((attributes & FileAttributes.ReparsePoint) != 0)
                    File.Delete(entry);
                else
                {
                    var deletion = StorageRetentionMaintenance.TryDeleteExclusive(entry);
                    if (!deletion.Success)
                        return Decision(path, EvidenceRetentionAction.DeferredLocked, LockedReason, attempted, reclaimed, deletion.ExceptionType);
                    reclaimed += length;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
        {
            return Decision(path, EvidenceRetentionAction.DeferredLocked, LockedReason, attempted, reclaimed, ex.GetType().Name);
        }

        return Decision(path, EvidenceRetentionAction.Deleted, PastAgeReason, attempted, reclaimed);
    }

    private static IEnumerable<(string Path, FileAttributes Attributes, long Length)> WalkBackup(string backupsPath, string path)
    {
        if ((File.GetAttributes(backupsPath) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException("The backups directory changed before reclamation.");

        return WalkDirectory(path);
    }

    private static IEnumerable<(string Path, FileAttributes Attributes, long Length)> WalkDirectory(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException("The backup directory changed before traversal.");

        // Complete the listing before the caller starts deleting entries from this directory.
        var children = new FileSystemEnumerable<(string Path, FileAttributes Attributes, long Length)>(path,
            static (ref FileSystemEntry entry) =>
            {
                var attributes = entry.Attributes;
                var length = (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0 ? entry.Length : 0;
                return (entry.ToFullPath(), attributes, length);
            }, AllEntries).ToArray();
        foreach (var child in children)
        {
            if ((child.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory)
            {
                foreach (var descendant in WalkDirectory(child.Path))
                    yield return descendant;
            }
            else
            {
                yield return child;
            }
        }

        yield return (path, FileAttributes.Directory, 0);
    }

    private static EvidenceRetentionDecision Decision(string path, EvidenceRetentionAction action, string reason,
        long attempted = 0, long reclaimed = 0, string? exceptionType = null) =>
        new(EvidenceArtifactFamily.BackupCopies, action, path, null, EvidenceOwnerResolution.Unrecorded, reason,
            BytesAttempted: attempted, BytesReclaimed: reclaimed, FailureExceptionType: exceptionType);
}
