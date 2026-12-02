using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class AcceptanceArtifactOwnerRecord
{
    private const int SchemaVersion = 1;
    private const string Kind = "acceptance-artifact-owner";
    private const string Suffix = ".artifact-owner.json";
    private const int KeyLength = 16;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal sealed record Owner(string GoalId, string AttemptId, string GoalDirectory);
    private sealed record Payload(int SchemaVersion, string Kind, string GoalId, string AttemptId, string ArtifactIdentity);

    internal enum Fault
    {
        Malformed,
        UnsupportedFormat,
        IdentityMismatch,
        Conflicting
    }

    internal sealed record ReadResult(string? AttemptId, Fault? RecordFault);

    internal static Owner? OwnerFor(IAcceptanceRunExecutionContext? context) =>
        context is AcceptanceAttemptExecutionOwner attempt
            ? OwnerFor(attempt.Identity.GoalId, attempt.Identity.AttemptId, attempt.ArtifactResultsPrefix)
            : null;

    internal static Owner? OwnerFor(string goalId, string attemptId, string? resultsPrefix)
    {
        if (resultsPrefix is null || goalId.Equals("operator", StringComparison.OrdinalIgnoreCase))
            return null;

        var directory = Path.GetDirectoryName(Path.GetFullPath(resultsPrefix));
        return directory is not null &&
            Path.GetFileName(directory).Equals(goalId, StringComparison.OrdinalIgnoreCase)
            ? new Owner(goalId, attemptId, directory)
            : null;
    }

    internal static void Publish(Owner owner, string artifactPath, Action<string, string>? commit = null)
    {
        var fullPath = Path.GetFullPath(artifactPath);
        var identity = RelativeIdentity(owner.GoalDirectory, fullPath);
        if (identity is null)
            return;

        var directory = Path.GetDirectoryName(fullPath)!;
        var payload = new Payload(SchemaVersion, Kind, owner.GoalId, owner.AttemptId, identity);
        var finalPath = Path.Combine(directory, CommittedName(payload));
        var bytes = Serialize(payload);
        if (File.Exists(finalPath))
        {
            ConfirmExistingRecord();
            return;
        }

        var temporaryPath = Path.Combine(directory, $".artifact-owner-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temporaryPath, bytes);
            if (commit is null)
                File.Move(temporaryPath, finalPath, overwrite: false);
            else
                commit(temporaryPath, finalPath);
        }
        catch (IOException) when (File.Exists(finalPath))
        {
            ConfirmExistingRecord();
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }

        void ConfirmExistingRecord()
        {
            var existing = File.ReadAllBytes(finalPath);
            if (existing.AsSpan().SequenceEqual(bytes))
                return;

            // Case variants of the same tuple share the first publisher's committed spelling.
            var (record, fault) = Parse(existing);
            if (fault is null && record is not null &&
                Equal(record.GoalId, payload.GoalId) && Equal(record.AttemptId, payload.AttemptId) &&
                Equal(record.ArtifactIdentity, payload.ArtifactIdentity) &&
                existing.AsSpan().SequenceEqual(Serialize(record)))
                return;

            throw new IOException($"The committed artifact owner record differs from this publication: {finalPath}");
        }
    }

    internal static bool IsCommittedPath(string path)
    {
        var name = Path.GetFileName(path).AsSpan();
        return name.Length == 2 * KeyLength + 1 + Suffix.Length &&
            name[KeyLength] == '.' && name.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase) &&
            IsHexKey(name[..KeyLength]) && IsHexKey(name.Slice(KeyLength + 1, KeyLength));
    }

    internal sealed class ReadScope(string goalDirectory, string goalId)
    {
        private readonly string _goalDirectory = Path.GetFullPath(goalDirectory);
        private readonly Dictionary<string, ILookup<string, string>> _recordsByDirectory = new(StringComparer.OrdinalIgnoreCase);

        internal bool HasCommittedRecords(string artifactPath) => Candidates(artifactPath).Paths.Any();

        internal ReadResult Read(string artifactPath)
        {
            var (identity, paths) = Candidates(artifactPath);
            string? attemptId = null;
            Fault? fault = null;
            foreach (var path in paths)
            {
                var (recordedAttempt, problem) = ReadCommittedRecord(path, identity);
                if (recordedAttempt is not null)
                {
                    if (attemptId is not null && !Equal(attemptId, recordedAttempt))
                        problem = Fault.Conflicting;
                    else
                        attemptId = recordedAttempt;
                }

                if (problem is { } encountered && (fault is null || encountered < fault.Value))
                    fault = encountered;
            }

            return new ReadResult(attemptId, fault);
        }

        // Whole-directory reclaim also inspects sidecars whose artifacts have already aged out.
        internal ReadResult ReadCommittedRecord(string path, string? artifactIdentity = null)
        {
            var (record, fault) = ReadPayload(path);
            if (record is null)
                return new ReadResult(null, fault);

            var recordIdentity = RelativeIdentity(_goalDirectory, Path.GetFullPath(path));
            if (recordIdentity is null || !Equal(record.GoalId, goalId) ||
                !Equal(Path.GetFileName(path), CommittedName(record)) ||
                !string.Equals(Path.GetDirectoryName(recordIdentity), Path.GetDirectoryName(record.ArtifactIdentity),
                    StringComparison.OrdinalIgnoreCase) ||
                (artifactIdentity is not null && !Equal(record.ArtifactIdentity, artifactIdentity)))
                return new ReadResult(null, Fault.IdentityMismatch);

            return new ReadResult(record.AttemptId, null);
        }

        private (string Identity, IEnumerable<string> Paths) Candidates(string path)
        {
            var fullPath = Path.GetFullPath(path);
            if (RelativeIdentity(_goalDirectory, fullPath) is not { } identity)
                return (string.Empty, []);

            var directory = Path.GetDirectoryName(fullPath)!;
            if (!_recordsByDirectory.TryGetValue(directory, out var records))
            {
                IEnumerable<string> files;
                try
                {
                    files = Directory.GetFiles(directory, "*" + Suffix, new EnumerationOptions
                    {
                        AttributesToSkip = 0,
                        IgnoreInaccessible = false,
                        MatchCasing = MatchCasing.CaseInsensitive
                    });
                }
                catch (DirectoryNotFoundException)
                {
                    files = [];
                }

                records = files.Where(IsCommittedPath).ToLookup(
                    file => Path.GetFileName(file)[..KeyLength], StringComparer.OrdinalIgnoreCase);
                _recordsByDirectory.Add(directory, records);
            }

            return (identity, records.Count == 0 ? [] : records[Key(identity)]);
        }
    }

    private static (Payload? Record, Fault? Problem) ReadPayload(string path)
    {
        try
        {
            return Parse(File.ReadAllBytes(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, Fault.Malformed);
        }
    }

    private static (Payload? Record, Fault? Problem) Parse(byte[] bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes);
            var element = document.RootElement;
            if (element.ValueKind != JsonValueKind.Object ||
                !element.TryGetProperty("schemaVersion", out var version) ||
                version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var schemaVersion) ||
                TextProperty(element, "kind") is not { } kind)
                return (null, Fault.Malformed);

            if (schemaVersion != SchemaVersion || kind != Kind)
                return (null, Fault.UnsupportedFormat);

            if (TextProperty(element, "goalId") is not { } goalId ||
                TextProperty(element, "attemptId") is not { } attemptId ||
                TextProperty(element, "artifactIdentity") is not { } identity)
                return (null, Fault.Malformed);

            return (new Payload(schemaVersion, kind, goalId, attemptId, identity), null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return (null, Fault.Malformed);
        }
    }

    private static string? TextProperty(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String &&
        property.GetString() is { } value && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;

    private static string? RelativeIdentity(string goalDirectory, string fullPath)
    {
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(goalDirectory));
        var prefix = Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar;
        return fullPath.Length > prefix.Length && fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? fullPath[prefix.Length..].Replace(Path.DirectorySeparatorChar, '/')
            : null;
    }

    private static bool IsHexKey(ReadOnlySpan<char> key)
    {
        foreach (var character in key)
            if (!char.IsAsciiHexDigit(character))
                return false;
        return true;
    }

    private static byte[] Serialize(Payload payload) => JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
    private static string CommittedName(Payload record) =>
        $"{Key(record.ArtifactIdentity)}.{OwnerKey(record.GoalId, record.AttemptId)}{Suffix}";
    private static bool Equal(string left, string right) => StringComparer.OrdinalIgnoreCase.Equals(left, right);
    private static string OwnerKey(string goalId, string attemptId) => Key(goalId + "\0" + attemptId);
    private static string Key(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.ToUpperInvariant())))[..KeyLength];
}
