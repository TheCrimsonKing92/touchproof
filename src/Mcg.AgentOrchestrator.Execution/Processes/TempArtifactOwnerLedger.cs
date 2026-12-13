using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal enum TempArtifactKind { Capture, Digest }

internal readonly record struct TempArtifactOwner(int ProcessId, DateTimeOffset StartedAt);

internal sealed record TempArtifactOwnerRecord(int Version, TempArtifactKind Kind, string Path,
    TempArtifactOwner? Owner, DateTime? CreationTimeUtc, DateTime? LastWriteTimeUtc);

internal sealed class TempArtifactOwnerLedger
{
    private const int RecordVersion = 1;
    private const string UnknownOwner = "unknown";
    private static readonly Lazy<TempArtifactOwner> CurrentOwner = new(() =>
    {
        using var process = Process.GetCurrentProcess();
        return new(process.Id, process.StartTime.ToUniversalTime());
    });

    internal static readonly AsyncLocal<Action<string>?> BeforeRecordWrite = new();
    private readonly string _parent;
    private readonly string _root;

    internal TempArtifactOwnerLedger(string parent)
    {
        _parent = Path.GetFullPath(parent);
        _root = Path.Combine(_parent, "artifact-owners");
    }

    internal (string Stdout, string Stderr) ReserveCapturePaths()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_parent, "acceptance-capture")).FullName;
        var stdout = Path.Combine(directory, $"mcg-acc-{Guid.NewGuid():N}.out");
        var stderr = Path.Combine(directory, $"mcg-acc-{Guid.NewGuid():N}.err");
        var owner = CurrentOwner.Value;
        RecordCreated(TempArtifactKind.Capture, stdout, owner);
        try
        {
            RecordCreated(TempArtifactKind.Capture, stderr, owner);
            return (stdout, stderr);
        }
        catch (Exception error)
        {
            RollBackRecord(stdout, owner, error);
            throw;
        }
    }

    internal string CreateDigestDirectory()
    {
        var directory = Path.Combine(_parent, "worktree-digest", $"mcg-worktree-digest-{Guid.NewGuid():N}");
        var owner = CurrentOwner.Value;
        RecordCreated(TempArtifactKind.Digest, directory, owner);
        try
        {
            return Directory.CreateDirectory(directory).FullName;
        }
        catch (Exception error)
        {
            RollBackRecord(directory, owner, error);
            throw;
        }
    }

    internal void DeleteDigestDirectory(string path)
    {
        RecursiveDirectoryRemoval.Delete(path);
        Forget(path, CurrentOwner.Value);
    }

    internal void RecordCreated(TempArtifactKind kind, string path, TempArtifactOwner owner) =>
        Write(new(RecordVersion, kind, Path.GetFullPath(path), owner, null, null));

    internal void RecordUnknown(TempArtifactKind kind, string path, DateTime created, DateTime written) =>
        Write(new(RecordVersion, kind, Path.GetFullPath(path), null, created, written));

    internal void Forget(string path, TempArtifactOwner? owner)
    {
        try { File.Delete(Path.Combine(DirectoryFor(owner), RecordName(path))); }
        catch (DirectoryNotFoundException) { }
    }

    internal void RemoveEmptyOwnerDirectory(TempArtifactOwner owner)
    {
        try { Directory.Delete(DirectoryFor(owner)); }
        catch (DirectoryNotFoundException) { }
    }

    internal List<TempArtifactOwner> ReadOwners(Action<string> report)
    {
        var owners = new List<TempArtifactOwner>();
        foreach (var entry in ListEntries(_root, "*", report))
        {
            var name = Path.GetFileName(entry);
            if (name == UnknownOwner) continue;
            var parts = name.Split('-');
            if (parts.Length != 2 ||
                !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0 ||
                !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) ||
                ticks <= 0 || ticks > DateTimeOffset.MaxValue.Ticks)
            {
                report($"invalid owner directory {entry}");
                continue;
            }

            var owner = new TempArtifactOwner(pid, new DateTimeOffset(ticks, TimeSpan.Zero));
            if (!string.Equals(name, FormattableString.Invariant($"{pid}-{ticks}"), StringComparison.Ordinal) ||
                !IsOrdinaryEntry(entry, directory: true, report))
                continue;
            owners.Add(owner);
        }
        return owners;
    }

    internal IEnumerable<string> ReadRecordKeys(TempArtifactOwner? owner, Action<string> report) =>
        ListEntries(DirectoryFor(owner), "*.json", report).Select(entry => Path.GetFileName(entry));

    internal IEnumerable<TempArtifactOwnerRecord?> ReadRecords(
        TempArtifactOwner? owner, Action<string> report)
    {
        foreach (var entry in ListEntries(DirectoryFor(owner), "*.json", report))
            yield return ReadRecord(entry, owner, report);
    }

    internal static string RecordName(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows())
            fullPath = fullPath.ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullPath))) + ".json";
    }

    // Only the two reap entry points need to serialize with other conductors. Creators
    // publish their unique path's record before the artifact can be discovered.
    internal T SerializeReap<T>(Func<T> reap)
    {
        var name = "mcg-temp-artifact-reap-" + RecordName(_root);
        using var mutex = new Mutex(initiallyOwned: false, OperatingSystem.IsWindows() ? @"Global\" + name : name);
        try { mutex.WaitOne(); }
        catch (AbandonedMutexException) { }
        try { return reap(); }
        finally { mutex.ReleaseMutex(); }
    }

    private void Write(TempArtifactOwnerRecord record)
    {
        var target = Path.Combine(DirectoryFor(record.Owner), RecordName(record.Path));
        BeforeRecordWrite.Value?.Invoke(target);
        AtomicFile.WriteAllBytes(target, JsonSerializer.SerializeToUtf8Bytes(record), flushToDisk: true);
    }

    private void RollBackRecord(string path, TempArtifactOwner owner, Exception error)
    {
        try { Forget(path, owner); }
        catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
        {
            error.Data["TempArtifactOwnerLedger.RollbackFailure"] = cleanupError;
        }
    }

    private string DirectoryFor(TempArtifactOwner? owner) => Path.Combine(_root, owner is { } known
        ? FormattableString.Invariant($"{known.ProcessId}-{known.StartedAt.UtcTicks}") : UnknownOwner);

    private static IReadOnlyList<string> ListEntries(string directory, string pattern, Action<string> report)
    {
        if (!IsOrdinaryEntry(directory, directory: true, report))
            return [];
        try { return Directory.GetFileSystemEntries(directory, pattern); }
        catch (DirectoryNotFoundException) { return []; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            report($"could not list ledger {directory} ({error.GetType().Name})");
            return [];
        }
    }

    private static TempArtifactOwnerRecord? ReadRecord(string entry, TempArtifactOwner? owner, Action<string> report)
    {
        if (!IsOrdinaryEntry(entry, directory: false, report))
            return null;
        try
        {
            using var stream = new FileStream(entry, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var record = JsonSerializer.Deserialize<TempArtifactOwnerRecord>(stream);
            if (record is null || record.Version != RecordVersion || !Enum.IsDefined(record.Kind) ||
                record.Owner != owner || string.IsNullOrWhiteSpace(record.Path) || !Path.IsPathFullyQualified(record.Path) ||
                !string.Equals(Path.GetFileName(entry), RecordName(record.Path), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid temp artifact record.");
            return record;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException)
        {
            report($"could not read ledger record {entry} ({error.GetType().Name})");
            return null;
        }
    }

    private static bool IsOrdinaryEntry(string path, bool directory, Action<string> report)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) == 0 &&
                attributes.HasFlag(FileAttributes.Directory) == directory)
                return true;
            report($"invalid ledger entry {path}");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            report($"could not inspect ledger entry {path} ({error.GetType().Name})");
        }
        return false;
    }
}
