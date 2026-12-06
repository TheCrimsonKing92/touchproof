using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal enum StandingRulingActivityKind
{
    Applied = 1,
    Corrected
}

internal sealed record StandingRulingActivity(
    StandingRulingActivityKind Kind,
    string GoalId,
    string RulingId,
    string? CorrelationKey,
    DateTimeOffset RecordedAt,
    string Detail)
{
    public static StandingRulingActivity Applied(string goalId, string rulingId, string? correlationKey, string detail) =>
        new(StandingRulingActivityKind.Applied, goalId, rulingId, correlationKey, default, detail);
}

internal sealed class StandingRulingActivityLog(string filePath, Func<DateTimeOffset>? utcNow = null)
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter<StandingRulingActivityKind>(allowIntegerValues: false) }
    };

    public async Task<IReadOnlyList<StandingRulingActivity>> ListAllAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            return [];
        }
    }

    public Task<StandingRulingMutationResult> AppendAsync(
        IReadOnlyList<StandingRulingActivity> entries, CancellationToken cancellationToken = default) =>
        entries.Count == 0
            ? Task.FromResult<StandingRulingMutationResult>(new(true, null))
            : AppendAsync(_ => entries, cancellationToken);

    public async Task RecordCorrectionsAsync(
        string goalId, string? correlationKey, string replacementText, TextWriter warnings)
    {
        if (correlationKey is null)
            return;

        var result = await AppendAsync(history => history
            .Where(entry => entry.Kind == StandingRulingActivityKind.Applied &&
                string.Equals(entry.GoalId, goalId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(entry.CorrelationKey, correlationKey, StringComparison.Ordinal))
            .Select(entry => entry.RulingId)
            .Distinct(StringComparer.Ordinal)
            .Select(rulingId => new StandingRulingActivity(
                StandingRulingActivityKind.Corrected, goalId, rulingId, correlationKey, default, replacementText))
            .ToArray(), CancellationToken.None).ConfigureAwait(false);
        if (!result.Succeeded)
            warnings.WriteLine(result.Failure);
    }

    public async Task<StandingRulingMutationResult> RecordRulingCorrectionAsync(
        string goalId, string rulingId, string replacementText, CancellationToken cancellationToken = default)
    {
        var eligible = false;
        var result = await AppendAsync(history =>
        {
            eligible = HasRefinerApplication(history, goalId, rulingId);
            return eligible
                ? [new(StandingRulingActivityKind.Corrected, goalId, rulingId, null, default, replacementText)]
                : [];
        }, cancellationToken).ConfigureAwait(false);

        return result.Succeeded && !eligible ? new(false, MissingRefinerApplication(goalId, rulingId)) : result;
    }

    public IReadOnlyDictionary<string, string> PrepareRulingCorrections(string goalId, IReadOnlyList<string> parts)
    {
        var corrections = ParseRulingCorrections(parts);
        if (corrections.Count == 0)
            return corrections;

        IReadOnlyList<StandingRulingActivity> history;
        try
        {
            history = LoadAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            throw new InvalidOperationException($"Could not read standing ruling activity at '{filePath}'. {ex.Message}", ex);
        }

        foreach (var rulingId in corrections.Keys)
        {
            if (!HasRefinerApplication(history, goalId, rulingId))
                throw new ArgumentException(MissingRefinerApplication(goalId, rulingId));
        }

        return corrections;
    }

    public void RecordRulingCorrections(
        string goalId, IReadOnlyDictionary<string, string> corrections, TextWriter output, TextWriter warnings)
    {
        foreach (var (rulingId, replacement) in corrections)
        {
            var result = RecordRulingCorrectionAsync(goalId, rulingId, replacement).GetAwaiter().GetResult();
            if (result.Succeeded)
                output.WriteLine($"Recorded standing ruling correction: goal={goalId} ruling={rulingId}.");
            else
                warnings.WriteLine(result.Failure);
        }
    }

    private static Dictionary<string, string> ParseRulingCorrections(IReadOnlyList<string> parts)
    {
        const string usage = "--correct-ruling requires <ruling-id>=<replacement>.";
        var corrections = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 2; index < parts.Count; index++)
        {
            if (!parts[index].Equals("--correct-ruling", StringComparison.OrdinalIgnoreCase))
                continue;

            if (++index == parts.Count || parts[index].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException(usage);

            var value = parts[index];
            var separator = value.IndexOf('=');
            if (separator <= 0)
                throw new ArgumentException(usage);

            var rulingId = value[..separator];
            var replacement = value[(separator + 1)..];
            if (string.IsNullOrWhiteSpace(rulingId) || string.IsNullOrWhiteSpace(replacement))
                throw new ArgumentException(usage);

            if (corrections.TryAdd(rulingId, replacement) || corrections[rulingId] == replacement)
                continue;

            throw new ArgumentException($"--correct-ruling specifies different replacements for standing ruling {rulingId}.");
        }

        return corrections;
    }

    private static bool HasRefinerApplication(IReadOnlyList<StandingRulingActivity> history, string goalId, string rulingId) =>
        history.Any(entry => entry.Kind == StandingRulingActivityKind.Applied &&
            string.Equals(entry.GoalId, goalId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(entry.RulingId, rulingId, StringComparison.Ordinal) &&
            entry.CorrelationKey is null);

    private static string MissingRefinerApplication(string goalId, string rulingId) =>
        $"Goal {goalId} has no refiner-applied entry for standing ruling {rulingId} with a null correlation key.";

    internal static bool CitesRulingId(string text, string rulingId)
    {
        for (var index = text.IndexOf(rulingId, StringComparison.Ordinal); index >= 0;
             index = text.IndexOf(rulingId, index + 1, StringComparison.Ordinal))
        {
            var end = index + rulingId.Length;
            if ((index == 0 || !char.IsLetterOrDigit(text[index - 1])) &&
                (end == text.Length || !char.IsLetterOrDigit(text[end])))
                return true;
        }
        return false;
    }

    private async Task<StandingRulingMutationResult> AppendAsync(
        Func<IReadOnlyList<StandingRulingActivity>, IReadOnlyList<StandingRulingActivity>> createEntries,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
            // Correction matching and its append use the same lease as ordinary appends.
            using var lease = new FileStream(filePath + ".bak.lock", FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose);
            var history = await LoadAsync(cancellationToken).ConfigureAwait(false);
            var entries = createEntries(history);
            if (entries.Count > 0)
            {
                var recordedAt = utcNow?.Invoke() ?? DateTimeOffset.UtcNow;
                var stamped = entries.Select(entry => entry with { RecordedAt = recordedAt }).ToArray();
                if (stamped.Any(entry => !IsValid(entry)))
                    return new(false, "Standing ruling activity requires valid records.");

                history.AddRange(stamped);
                await SaveAsync(history, cancellationToken).ConfigureAwait(false);
            }
            return new(true, null);
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            return new(false, $"Could not persist standing ruling activity at '{filePath}'. {ex.Message}");
        }
    }

    private async Task<List<StandingRulingActivity>> LoadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string json;
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, bufferSize: 4096, FileOptions.Asynchronous);
            using var reader = new StreamReader(stream);
            json = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return [];
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }

        if (string.IsNullOrWhiteSpace(json))
            return [];

        var history = JsonSerializer.Deserialize<List<StandingRulingActivity>>(json, SerializerOptions);
        if (history is null || history.Any(entry => !IsValid(entry)))
            throw new JsonException("The standing ruling activity document must contain an array of valid records.");

        return history;
    }

    private async Task SaveAsync(List<StandingRulingActivity> history, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(history, SerializerOptions);
        var temporaryPath = filePath + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporaryPath, json, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(filePath))
                File.Replace(temporaryPath, filePath, filePath + ".bak");
            else
                File.Move(temporaryPath, filePath);
        }
        catch
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
            throw;
        }
    }

    private static bool IsValid(StandingRulingActivity? entry) =>
        entry is not null && entry.Kind is StandingRulingActivityKind.Applied or StandingRulingActivityKind.Corrected &&
        !string.IsNullOrWhiteSpace(entry.GoalId) && !string.IsNullOrWhiteSpace(entry.RulingId) &&
        entry.RecordedAt != default && entry.Detail is not null;

    private static bool IsStorageFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or
            NotSupportedException or SecurityException;
}

internal sealed record StandingRulingActivityReport(
    DateTimeOffset? FirstRulingRecordedAt,
    IReadOnlyList<StandingRulingGoalActivity> Goals,
    IReadOnlyList<StandingRulingCorrectionTotal> Rulings)
{
    public static StandingRulingActivityReport Build(
        IReadOnlyList<StandingRuling> rulings,
        IReadOnlyList<CollaborationItem> items,
        IReadOnlyList<StandingRulingActivity> history)
    {
        var cutoff = rulings.Min(ruling => (DateTimeOffset?)ruling.RecordedAt);
        var clarifications = items.Where(item => item.Type == CollaborationItemType.Clarification &&
                !string.IsNullOrWhiteSpace(item.GoalId))
            .ToLookup(item => item.GoalId!, StringComparer.OrdinalIgnoreCase);
        var events = history.ToLookup(entry => entry.GoalId, StringComparer.OrdinalIgnoreCase);
        var goals = clarifications.Select(group => group.Key).Union(events.Select(group => group.Key),
            StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).Select(goalId =>
        {
            var itemsForGoal = clarifications[goalId];
            var before = itemsForGoal.Count(item => cutoff is null || item.RaisedAt < cutoff.Value);
            var applied = events[goalId].Count(entry => entry.Kind == StandingRulingActivityKind.Applied);
            return new StandingRulingGoalActivity(goalId, before, itemsForGoal.Count() - before,
                applied, events[goalId].Count() - applied);
        }).ToArray();

        var corrections = history.Where(entry => entry.Kind == StandingRulingActivityKind.Corrected)
            .ToLookup(entry => entry.RulingId, StringComparer.Ordinal);
        var totals = rulings.Select(ruling => ruling.Id).Union(history.Select(entry => entry.RulingId),
            StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(id => new StandingRulingCorrectionTotal(id, corrections[id].Count())).ToArray();
        return new StandingRulingActivityReport(cutoff, goals, totals);
    }
}

internal sealed record StandingRulingGoalActivity(
    string GoalId, int ClarificationsBefore, int ClarificationsAfter, int Applied, int Corrected);

internal sealed record StandingRulingCorrectionTotal(string RulingId, int Corrected);
