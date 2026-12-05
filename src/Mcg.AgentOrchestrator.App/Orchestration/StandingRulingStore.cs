using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record StandingRulingMutationResult(bool Succeeded, string? Failure);

internal sealed class StandingRulingStore(string filePath, Func<DateTimeOffset>? utcNow = null)
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter<StandingRulingStatus>(allowIntegerValues: false) }
    };

    public Task<StandingRulingMutationResult> RecordAsync(
        StandingRuling ruling, CancellationToken cancellationToken = default) =>
        MutateAsync(rulings =>
        {
            if (!IsValid(ruling) || ruling.Status != StandingRulingStatus.Active)
                return "A new standing ruling must have valid fields and active status.";
            if (rulings.Any(existing => existing.Id == ruling.Id))
                return $"Standing ruling '{ruling.Id}' already exists.";

            rulings.Add(ruling);
            return null;
        }, cancellationToken);

    public Task<StandingRulingMutationResult> SupersedeAsync(
        string id, string replacementId, string reason, CancellationToken cancellationToken = default) =>
        ChangeStatusAsync(id, StandingRulingStatus.Superseded, reason, replacementId, cancellationToken);

    public Task<StandingRulingMutationResult> RetireAsync(
        string id, string reason, CancellationToken cancellationToken = default) =>
        ChangeStatusAsync(id, StandingRulingStatus.Retired, reason, null, cancellationToken);

    public async Task<IReadOnlyList<StandingRuling>> ListAllAsync(CancellationToken cancellationToken = default)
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

    public async Task<IReadOnlyList<StandingRuling>> FindCoveringAsync(
        string? forkKind, string? topicKey, string? questionText, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(forkKind) || string.IsNullOrWhiteSpace(topicKey) ||
            string.IsNullOrWhiteSpace(questionText))
        {
            return [];
        }

        var normalizedTopic = NormalizePatternText(topicKey);
        var normalizedQuestion = NormalizePatternText(questionText);
        var rulings = await ListAllAsync(cancellationToken).ConfigureAwait(false);
        return rulings.Where(ruling =>
                ruling.Status == StandingRulingStatus.Active &&
                ruling.Scope.ForkKinds.Contains(forkKind, StringComparer.OrdinalIgnoreCase) &&
                (ruling.Scope.TopicKeys is not { Count: > 0 } keys ||
                    keys.Contains(topicKey, StringComparer.OrdinalIgnoreCase)) &&
                MatchesPattern(ruling.QuestionPattern, normalizedTopic, normalizedQuestion))
            .OrderBy(ruling => ruling.RecordedAt)
            .ThenBy(ruling => ruling.Id, StringComparer.Ordinal)
            .ToArray();
    }

    internal static StandingRuling? SelectEffective(
        IReadOnlyList<StandingRuling> covering, out IReadOnlyList<string> conflictIds)
    {
        conflictIds = [];
        if (covering.Count == 0)
            return null;

        var first = covering[0];
        if (covering.All(ruling => string.Equals(ruling.Decision.Trim(), first.Decision.Trim(), StringComparison.Ordinal)))
            return first;

        conflictIds = covering.Select(ruling => ruling.Id).ToArray();
        return null;
    }

    private Task<StandingRulingMutationResult> ChangeStatusAsync(
        string id, StandingRulingStatus status, string reason, string? replacementId, CancellationToken cancellationToken) =>
        MutateAsync(rulings =>
        {
            if (string.IsNullOrWhiteSpace(reason))
                return "A standing ruling status change requires a reason.";

            var index = rulings.FindIndex(ruling => ruling.Id == id && ruling.Status == StandingRulingStatus.Active);
            if (index < 0)
                return $"Standing ruling '{id}' does not exist or is inactive.";

            if (status == StandingRulingStatus.Superseded &&
                (id == replacementId || !rulings.Any(ruling =>
                    ruling.Id == replacementId && ruling.Status == StandingRulingStatus.Active)))
            {
                return "Supersession requires a distinct, existing active replacement ruling.";
            }

            rulings[index] = rulings[index] with
            {
                Status = status,
                StatusReason = reason,
                SupersededById = replacementId,
                StatusChangedAt = utcNow?.Invoke() ?? DateTimeOffset.UtcNow
            };
            return null;
        }, cancellationToken);

    private async Task<StandingRulingMutationResult> MutateAsync(
        Func<List<StandingRuling>, string?> change, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
            // Keep the read and replacement in one writer's lease, including across store instances.
            using var lease = new FileStream(filePath + ".bak.lock", FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose);
            var rulings = await LoadAsync(cancellationToken).ConfigureAwait(false);
            var failure = change(rulings);
            if (failure is not null)
                return new(false, failure);

            await SaveAsync(rulings, cancellationToken).ConfigureAwait(false);
            return new(true, null);
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            return new(false, $"Could not persist standing rulings at '{filePath}'. {ex.Message}");
        }
    }

    private async Task<List<StandingRuling>> LoadAsync(CancellationToken cancellationToken)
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

        var rulings = JsonSerializer.Deserialize<List<StandingRuling>>(json, SerializerOptions);
        if (rulings is null || rulings.Any(ruling => !IsValid(ruling)))
            throw new JsonException("The standing rulings document must contain an array of valid rulings.");

        var ids = rulings.Select(ruling => ruling.Id).ToHashSet(StringComparer.Ordinal);
        if (ids.Count != rulings.Count ||
            rulings.Any(ruling => ruling.SupersededById is { } replacement && !ids.Contains(replacement)))
        {
            throw new JsonException("Standing ruling ids must be unique and every replacement must exist.");
        }

        return rulings;
    }

    private async Task SaveAsync(List<StandingRuling> rulings, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(rulings, SerializerOptions);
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

    private static bool IsValid(StandingRuling? ruling)
    {
        if (ruling is null || string.IsNullOrWhiteSpace(ruling.Id) || ruling.QuestionPattern is null ||
            string.IsNullOrWhiteSpace(ruling.Decision) || string.IsNullOrWhiteSpace(ruling.SourceAnswerId) ||
            string.IsNullOrWhiteSpace(ruling.SourceGoalId) || string.IsNullOrWhiteSpace(ruling.DecidedBy) ||
            ruling.RecordedAt == default ||
            ruling.Scope is not { ForkKinds.Count: > 0 } scope || string.IsNullOrWhiteSpace(scope.Description) ||
            scope.ForkKinds.Any(string.IsNullOrWhiteSpace) || scope.TopicKeys?.Any(string.IsNullOrWhiteSpace) == true)
        {
            return false;
        }

        return ruling.Status switch
        {
            StandingRulingStatus.Active =>
                ruling.StatusReason is null && ruling.SupersededById is null && ruling.StatusChangedAt is null,
            StandingRulingStatus.Superseded =>
                !string.IsNullOrWhiteSpace(ruling.StatusReason) && !string.IsNullOrWhiteSpace(ruling.SupersededById) &&
                ruling.SupersededById != ruling.Id,
            StandingRulingStatus.Retired =>
                !string.IsNullOrWhiteSpace(ruling.StatusReason) && ruling.SupersededById is null,
            _ => false
        };
    }

    private static bool MatchesPattern(string pattern, string normalizedTopic, string normalizedQuestion)
    {
        var normalizedPattern = NormalizePatternText(pattern);
        return normalizedPattern.Length > 0 &&
            (string.Equals(normalizedPattern, normalizedTopic, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalizedPattern, normalizedQuestion, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizePatternText(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static bool IsStorageFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or
            NotSupportedException or SecurityException;
}
