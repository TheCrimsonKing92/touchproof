using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class QuiescenceRequiredCommitRecord
{
    private const string FileName = "quiescence-required-commits.json";
    private const int Version = 1;
    private const string QuiescenceRefusal = "Exited child's relaunch log does not prove quiescence.";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private QuiescenceRequiredCommitRecord(string path) => Path = System.IO.Path.GetFullPath(path);

    internal string Path { get; }

    internal static QuiescenceRequiredCommitRecord ForOrchestratorDirectory(string directory) =>
        ForContinuityDirectory(System.IO.Path.Combine(directory, "continuity"));

    internal static QuiescenceRequiredCommitRecord ForContinuityDirectory(string directory) =>
        new(System.IO.Path.Combine(directory, FileName));

    internal bool IsSet()
    {
        FileStream stream;
        try
        {
            stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }

        using (stream)
        {
            Contents? contents;
            try
            {
                contents = JsonSerializer.Deserialize<Contents>(stream, JsonOptions);
            }
            catch (JsonException error)
            {
                throw new InvalidDataException("Invalid or unsupported quiescence record.", error);
            }

            if (contents is not { Version: Version, RecordedAtUtc: { } recordedAtUtc } ||
                recordedAtUtc.Offset != TimeSpan.Zero)
                throw new InvalidDataException("Invalid or unsupported quiescence record.");

            ValidateCommit(contents.Commit);
            return true;
        }
    }

    internal void Set(string commit, DateTimeOffset recordedAt)
    {
        ValidateCommit(commit);
        var contents = new Contents(Version, commit, recordedAt.ToUniversalTime());
        AtomicFile.WriteAllBytes(Path, JsonSerializer.SerializeToUtf8Bytes(contents, JsonOptions), flushToDisk: true);
    }

    internal bool Clear()
    {
        try
        {
            _ = File.GetAttributes(Path);
            File.Delete(Path);
            return true;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    internal void ObserveHandoff(ConductorHandoffSchemaUpgrade.Outcome outcome, string commit, int attempt,
        DateTimeOffset utcNow, Action<string> emit)
    {
        if (outcome is { Failed: true, SetupStarted: false, Online: false, Detail: QuiescenceRefusal })
        {
            try
            {
                Set(commit, utcNow);
                emit($"LOOP_HANDOFF_QUIESCENCE_REQUIRED_RECORDED attempt={attempt} successor={commit} reason={outcome.Reason}");
            }
            catch (Exception error) when (IsPersistenceFailure(error))
            {
                emit($"LOOP_HANDOFF_QUIESCENCE_RECORD_FAILED attempt={attempt} successor={commit} error={Describe(error)}");
            }
        }
        else if (!outcome.Failed)
        {
            try
            {
                if (Clear())
                    emit($"LOOP_HANDOFF_QUIESCENCE_REQUIRED_CLEARED attempt={attempt} successor={commit}");
            }
            catch (Exception error) when (IsPersistenceFailure(error))
            {
                emit($"LOOP_HANDOFF_QUIESCENCE_CLEAR_FAILED attempt={attempt} successor={commit} error={Describe(error)}");
                throw;
            }
        }
    }

    private static void ValidateCommit(string? commit)
    {
        if (commit is not { Length: 40 or 64 } || !commit.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("The quiescence record requires a full Git commit ID.");
    }

    private static bool IsPersistenceFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException or System.Security.SecurityException;

    private static string Describe(Exception error) =>
        $"{error.GetType().Name}:{OneLineText.Flatten(error.Message, new(CollapseCrLf: false, ReplaceTab: false, ReplaceNel: false)).Trim()}";

    private sealed record Contents(int Version, string? Commit, DateTimeOffset? RecordedAtUtc);
}
