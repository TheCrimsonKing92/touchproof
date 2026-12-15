using System.Security.Cryptography;
using System.Text;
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

    internal bool Contains(string commit)
    {
        var normalized = NormalizeCommit(commit);
        return Read().Contains(normalized);
    }

    internal void Record(string commit) => Update(commit, add: true);

    internal bool Clear(string commit) => Update(commit, add: false);

    internal void ObserveHandoff(ConductorHandoffSchemaUpgrade.Outcome outcome, string commit, int attempt,
        Action<string> emit)
    {
        if (outcome is { Failed: true, SetupStarted: false, Online: false, Detail: QuiescenceRefusal })
        {
            try
            {
                Record(commit);
                emit($"LOOP_HANDOFF_QUIESCENCE_REQUIRED_RECORDED attempt={attempt} successor={commit} reason={outcome.Reason}");
            }
            catch (Exception error) when (IsPersistenceFailure(error))
            {
                emit($"LOOP_HANDOFF_QUIESCENCE_RECORD_FAILED attempt={attempt} successor={commit} error={Describe(error)}");
            }
        }
        else if (outcome.Applied)
        {
            try
            {
                if (Clear(commit))
                    emit($"LOOP_HANDOFF_QUIESCENCE_REQUIRED_CLEARED attempt={attempt} successor={commit}");
            }
            catch (Exception error) when (IsPersistenceFailure(error))
            {
                emit($"LOOP_HANDOFF_QUIESCENCE_CLEAR_FAILED attempt={attempt} successor={commit} error={Describe(error)}");
            }
        }
    }

    private bool Update(string commit, bool add)
    {
        var normalized = NormalizeCommit(commit);
        var identity = OperatingSystem.IsWindows() ? Path.ToUpperInvariant() : Path;
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        var prefix = OperatingSystem.IsWindows() ? @"Global\" : "";
        using var writer = new Mutex(false, prefix + "mcg-quiescence-required-commits-" + key);
        try
        {
            if (!writer.WaitOne(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Timed out waiting for the quiescence record writer.");
        }
        catch (AbandonedMutexException)
        {
            // The previous writer exited. Only the published version is authoritative.
        }

        try
        {
            var commits = Read();
            var changed = add ? commits.Add(normalized) : commits.Remove(normalized);
            if (changed)
            {
                var contents = new Contents(Version, commits.Order(StringComparer.Ordinal).ToArray());
                AtomicFile.WriteAllBytes(Path, JsonSerializer.SerializeToUtf8Bytes(contents, JsonOptions), flushToDisk: true);
            }
            return changed;
        }
        finally
        {
            writer.ReleaseMutex();
        }
    }

    private HashSet<string> Read()
    {
        FileStream stream;
        try
        {
            stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(StringComparer.Ordinal);
        }

        using (stream)
        {
            var contents = JsonSerializer.Deserialize<Contents>(stream, JsonOptions);
            if (contents is not { Version: Version, Commits: not null })
                throw new InvalidDataException("Invalid or unsupported quiescence record.");

            return contents.Commits.Select(NormalizeCommit).ToHashSet(StringComparer.Ordinal);
        }
    }

    private static string NormalizeCommit(string? commit) =>
        commit is { Length: 40 or 64 } && commit.All(char.IsAsciiHexDigit)
            ? commit.ToLowerInvariant()
            : throw new InvalidDataException("The quiescence record requires a full Git commit ID.");

    private static bool IsPersistenceFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or
            TimeoutException or System.Security.SecurityException or WaitHandleCannotBeOpenedException;

    private static string Describe(Exception error) =>
        $"{error.GetType().Name}:{OneLineText.Flatten(error.Message, new(CollapseCrLf: false, ReplaceTab: false, ReplaceNel: false)).Trim()}";

    private sealed record Contents(int Version, string[] Commits);
}
