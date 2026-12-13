using System.IO.Enumeration;
using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record TempArtifactReapResult(int RemovedFiles, int RemovedFolders, long BytesReclaimed,
    int RetainedFresh, int RetainedHeld, int Failed, int EntriesEnumerated = 0)
{
    internal string SummaryLine => $"temp-artifact-janitor entries_enumerated={EntriesEnumerated} removed_files={RemovedFiles} removed_folders={RemovedFolders} bytes={BytesReclaimed} retained_fresh={RetainedFresh} retained_held={RetainedHeld} failed={Failed}";
}

internal sealed record TempArtifactJanitorReport(TempArtifactReapResult Reap, int RecordsRemoved,
    IReadOnlyList<string> Diagnostics, int? UnknownArtifactsDiscovered = null);

internal static partial class TempRootJanitor
{
    private static readonly Regex CaptureName = new(@"^mcg-acc-[0-9a-f]{32}\.(out|err)$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex DigestName = new(@"^mcg-worktree-digest-[0-9a-f]{32}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly StringComparer ArtifactPathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static readonly AsyncLocal<Action<string>?> TempLocationEnumerated = new();

    internal static TempArtifactReapResult ReapLeakedTempArtifacts(string tempRoot,
        string orchestratorTempParent, TimeProvider clock, TimeSpan? minimumAge = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tempRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(orchestratorTempParent);
        ArgumentNullException.ThrowIfNull(clock);
        var cutoff = ArtifactCutoff(clock, minimumAge);
        var pass = new ArtifactPass();
        foreach (var (kind, path) in DiscoverArtifacts(ArtifactLocations(tempRoot, orchestratorTempParent), pass))
            ReapArtifact(kind, path, cutoff, pass);
        return pass.Result;
    }

    internal static TempArtifactJanitorReport ReapRecordedArtifacts(string tempRoot, string orchestratorTempParent,
        TempArtifactOwnerLedger ledger, IReadOnlyList<TempArtifactOwner> endedOwners) => ledger.SerializeReap(() =>
    {
        var pass = new ArtifactPass();
        ReapEndedOwners(ledger, endedOwners, ArtifactLocations(tempRoot, orchestratorTempParent), pass);
        return pass.Report();
    });

    internal static TempArtifactJanitorReport ReconcileTempArtifacts(string tempRoot, string orchestratorTempParent,
        TempArtifactOwnerLedger ledger, IReadOnlyList<TempArtifactOwner> endedOwners, TimeProvider clock) => ledger.SerializeReap(() =>
    {
        var pass = new ArtifactPass();
        var locations = ArtifactLocations(tempRoot, orchestratorTempParent);
        // Read the ledger after discovery. A creator can publish concurrently, but a
        // path we just saw must have had its record published before it appeared.
        var discovered = DiscoverArtifacts(locations, pass).ToArray();
        var knownRecords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ledgerListFailed = false;
        void ReportIncompleteLedger(string diagnostic)
        {
            ledgerListFailed = true;
            pass.ReportFailure(diagnostic);
        }
        foreach (var owner in ledger.ReadOwners(ReportIncompleteLedger))
            knownRecords.UnionWith(ledger.ReadRecordKeys(owner, ReportIncompleteLedger));
        knownRecords.UnionWith(ledger.ReadRecordKeys(null, ReportIncompleteLedger));

        var unknownCount = 0;
        foreach (var (kind, path) in discovered)
        {
            if (ledgerListFailed || knownRecords.Contains(TempArtifactOwnerLedger.RecordName(path))) continue;
            try
            {
                if (ValidateRecordedPath(kind, path, locations) is not { } info) continue;
                ledger.RecordUnknown(kind, path, info.CreationTimeUtc, info.LastWriteTimeUtc);
                unknownCount++;
            }
            catch (Exception error) when (IsArtifactFileSystemFailure(error))
            {
                pass.ReportFailure($"could not record unknown artifact {path} ({error.Message})");
            }
        }

        ReapEndedOwners(ledger, endedOwners, locations, pass);
        ReapOwnerRecords(ledger, null, locations, ArtifactCutoff(clock), pass);
        return pass.Report(unknownCount);
    });

    private static void ReapEndedOwners(TempArtifactOwnerLedger ledger, IReadOnlyList<TempArtifactOwner> owners,
        IReadOnlyList<string> locations, ArtifactPass pass)
    {
        foreach (var owner in owners)
        {
            if (!ReapOwnerRecords(ledger, owner, locations, cutoff: null, pass)) continue;
            try { ledger.RemoveEmptyOwnerDirectory(owner); }
            catch (Exception error) when (IsArtifactFileSystemFailure(error))
            {
                pass.ReportFailure($"could not remove owner directory for {owner.ProcessId} ({error.Message})");
            }
        }
    }

    private static bool ReapOwnerRecords(TempArtifactOwnerLedger ledger, TempArtifactOwner? owner,
        IReadOnlyList<string> locations, DateTime? cutoff, ArtifactPass pass)
    {
        var allRemoved = true;
        var failuresBefore = pass.Failed;
        foreach (var record in ledger.ReadRecords(owner, pass.ReportFailure))
        {
            if (record is null) continue;
            try
            {
                var info = ValidateRecordedPath(record.Kind, record.Path, locations);
                if (info is not null)
                {
                    var outcome = ReapArtifact(record.Kind, info.FullName, cutoff, pass);
                    if (outcome is not (ArtifactOutcome.Removed or ArtifactOutcome.Absent))
                    {
                        allRemoved = false;
                        if (outcome is ArtifactOutcome.Held or ArtifactOutcome.Failed)
                            pass.Diagnostics.Add($"artifact {outcome.ToString().ToLowerInvariant()} {record.Path}");
                        continue;
                    }
                }

                ledger.Forget(record.Path, owner);
                pass.RecordsRemoved++;
            }
            catch (Exception error) when (IsArtifactFileSystemFailure(error))
            {
                pass.ReportFailure($"could not reconcile artifact {record.Path} ({error.Message})");
            }
        }
        return allRemoved && pass.Failed == failuresBefore;
    }

    private static FileSystemInfo? ValidateRecordedPath(TempArtifactKind kind, string path, IReadOnlyList<string> locations)
    {
        var fullPath = Path.GetFullPath(path);
        if (!locations.Contains(Path.GetDirectoryName(fullPath), ArtifactPathComparer) ||
            !MatchesArtifactName(kind, fullPath))
            throw new InvalidDataException("Path is outside the temp locations or does not match the artifact kind.");

        try
        {
            for (var directory = Path.GetDirectoryName(fullPath); directory is not null; directory = Path.GetDirectoryName(directory))
            {
                if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("Artifact is accessed through a reparse point.");
            }
            var attributes = File.GetAttributes(fullPath);
            if (attributes.HasFlag(FileAttributes.ReparsePoint) ||
                attributes.HasFlag(FileAttributes.Directory) != (kind == TempArtifactKind.Digest))
                throw new InvalidDataException("Artifact is a reparse point or its on-disk type does not match its record.");

            return kind == TempArtifactKind.Capture ? new FileInfo(fullPath) : new DirectoryInfo(fullPath);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static IEnumerable<(TempArtifactKind Kind, string Path)> DiscoverArtifacts(
        IReadOnlyList<string> locations, ArtifactPass pass)
    {
        foreach (var location in locations)
        {
            if (!Directory.Exists(location)) continue;
            TempLocationEnumerated.Value?.Invoke(location);
            IEnumerator<(string Path, bool IsDirectory)> entries;
            try
            {
                entries = new FileSystemEnumerable<(string, bool)>(location,
                    (ref FileSystemEntry entry) => (entry.ToFullPath(), entry.IsDirectory),
                    new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }).GetEnumerator();
            }
            catch (Exception error) when (IsArtifactFileSystemFailure(error))
            {
                pass.ReportFailure($"could not open temp location {location} ({error.Message})");
                continue;
            }
            using (entries)
            {
                while (true)
                {
                    try { if (!entries.MoveNext()) break; }
                    catch (Exception error) when (IsArtifactFileSystemFailure(error))
                    {
                        pass.ReportFailure($"could not enumerate temp location {location} ({error.Message})");
                        break;
                    }
                    var (path, isDirectory) = entries.Current;
                    pass.EntriesEnumerated++;
                    var kind = isDirectory ? TempArtifactKind.Digest : TempArtifactKind.Capture;
                    if (MatchesArtifactName(kind, path))
                        yield return (kind, path);
                }
            }
        }
    }

    private static string[] ArtifactLocations(string root, string parent) =>
        new[] { root, parent, Path.Combine(parent, "acceptance-capture"), Path.Combine(parent, "worktree-digest") }
            .Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
            .Distinct(ArtifactPathComparer).ToArray();

    private static bool MatchesArtifactName(TempArtifactKind kind, string path) =>
        (kind == TempArtifactKind.Capture ? CaptureName : DigestName).IsMatch(Path.GetFileName(path));

    private static DateTime ArtifactCutoff(TimeProvider clock, TimeSpan? minimumAge = null) =>
        clock.GetUtcNow().UtcDateTime - (minimumAge ?? TimeSpan.FromHours(1));

    private static ArtifactOutcome ReapArtifact(TempArtifactKind kind, string path, DateTime? cutoff, ArtifactPass pass)
    {
        ArtifactOutcome outcome;
        long bytes;
        try
        {
            (outcome, bytes) = kind == TempArtifactKind.Capture
                ? ReapCapture(path, cutoff)
                : ReapDigest(path, cutoff, pass);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            (outcome, bytes) = (MissingArtifactOutcome(path), 0);
        }
        catch (Exception error) when ((kind == TempArtifactKind.Capture && error is IOException or UnauthorizedAccessException) ||
            error is IOException sharing && IsSharingViolation(sharing.HResult))
        {
            (outcome, bytes) = (ArtifactOutcome.Held, 0);
        }
        catch (Exception error) when (IsArtifactFileSystemFailure(error))
        {
            (outcome, bytes) = (ArtifactOutcome.Failed, 0);
        }

        switch (outcome)
        {
            case ArtifactOutcome.Removed:
                if (kind == TempArtifactKind.Capture) pass.RemovedFiles++;
                else pass.RemovedFolders++;
                pass.Bytes += bytes;
                break;
            case ArtifactOutcome.Fresh: pass.Fresh++; break;
            case ArtifactOutcome.Held: pass.Held++; break;
            case ArtifactOutcome.Failed: pass.Failed++; break;
        }
        return outcome;
    }

    private static (ArtifactOutcome Outcome, long Bytes) ReapCapture(string path, DateTime? cutoff)
    {
        var info = new FileInfo(path);
        if (NewestTime(info.CreationTimeUtc, info.LastWriteTimeUtc) > cutoff)
            return (ArtifactOutcome.Fresh, 0);
        var length = info.Length;
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        File.Delete(path);
        return (ArtifactOutcome.Removed, length);
    }

    private static (ArtifactOutcome Outcome, long Bytes) ReapDigest(string path, DateTime? cutoff, ArtifactPass pass)
    {
        var info = new DirectoryInfo(path);
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return (ArtifactOutcome.Failed, 0);
        var newest = NewestTime(info.CreationTimeUtc, info.LastWriteTimeUtc);
        var files = new List<string>();
        var walk = DirectorySizeWalker.Default.MeasureDirectory(path, entry =>
        {
            pass.EntriesEnumerated++;
            if (entry.IsReparsePoint)
                throw new IOException("Digest folder contains a reparse point.");
            newest = NewestTime(newest, NewestTime(entry.CreationTimeUtc, entry.LastWriteTimeUtc));
            if (!entry.IsDirectory) files.Add(entry.Path!);
            return true;
        }, stopOnFailure: true);
        walk.FirstFailure?.Throw();
        if (walk.ReparsePoints != 0)
            return (ArtifactOutcome.Failed, 0);
        if (newest > cutoff)
            return (ArtifactOutcome.Fresh, 0);

        var leases = new List<FileStream>();
        try
        {
            foreach (var file in files)
                leases.Add(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None));
        }
        finally
        {
            foreach (var lease in leases) lease.Dispose();
        }
        var deletion = DeleteTree(path);
        return deletion.Status switch
        {
            TempRootJanitorDeleteStatus.Deleted => (ArtifactOutcome.Removed, walk.Bytes),
            TempRootJanitorDeleteStatus.AlreadyAbsent => (MissingArtifactOutcome(path), 0),
            _ when IsSharingViolation(deletion.ExceptionHResult) => (ArtifactOutcome.Held, 0),
            _ => (ArtifactOutcome.Failed, 0)
        };
    }

    private static ArtifactOutcome MissingArtifactOutcome(string path)
    {
        try { File.GetAttributes(path); }
        catch (FileNotFoundException) { return ArtifactOutcome.Absent; }
        catch (DirectoryNotFoundException) { return ArtifactOutcome.Absent; }
        catch (Exception error) when (IsArtifactFileSystemFailure(error)) { }
        return ArtifactOutcome.Failed;
    }

    private static bool IsArtifactFileSystemFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException;

    private static DateTime NewestTime(DateTime first, DateTime second) => first >= second ? first : second;

    private static bool IsSharingViolation(int? hresult) =>
        hresult is { } value && (value & 0xffff) is 32 or 33;

    private enum ArtifactOutcome { Removed, Absent, Fresh, Held, Failed }

    private sealed class ArtifactPass
    {
        internal int RemovedFiles, RemovedFolders, Fresh, Held, Failed, EntriesEnumerated, RecordsRemoved;
        internal long Bytes;
        internal readonly List<string> Diagnostics = [];
        internal TempArtifactReapResult Result =>
            new(RemovedFiles, RemovedFolders, Bytes, Fresh, Held, Failed, EntriesEnumerated);
        internal TempArtifactJanitorReport Report(int? unknown = null) => new(Result, RecordsRemoved, Diagnostics, unknown);
        internal void ReportFailure(string diagnostic)
        {
            Failed++;
            Diagnostics.Add(diagnostic);
        }
    }
}
