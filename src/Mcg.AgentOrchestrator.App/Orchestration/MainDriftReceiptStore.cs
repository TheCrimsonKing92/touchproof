using System.Text.Json;
using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class MainDriftReceiptStore(string orchestratorDirectory)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        NumberHandling = JsonNumberHandling.Strict,
        AllowDuplicateProperties = false
    };

    private readonly string _directory = Path.Combine(orchestratorDirectory, "main-drift-receipts");

    internal void Write(MainDriftReceipt receipt)
    {
        var destination = ReceiptPath(receipt.GoalId);
        var stored = new StoredReceipt(receipt.GoalId.Value, receipt.MainRevision, receipt.GoalRevision,
            receipt.MergeBase, receipt.ConflictPaths, receipt.Collisions);
        if (!HasValidData(stored))
            throw new ArgumentException("Invalid main drift receipt data.", nameof(receipt));

        Directory.CreateDirectory(_directory);
        var temporaryPath = Path.Combine(_directory, $"{Guid.NewGuid():N}.tmp");
        var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write);
        try
        {
            using (stream)
            {
                JsonSerializer.Serialize(stream, stored, JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, destination, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporaryPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    internal MainDriftReceipt? Read(GoalId goalId)
    {
        if (!OperatorControlReceiptStore.IsSafeIdentifier(goalId.Value))
            return null;

        try
        {
            using var stream = new FileStream(ReceiptPath(goalId), FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete);
            var stored = JsonSerializer.Deserialize<StoredReceipt>(stream, JsonOptions);
            if (stored is null || stored.GoalId != goalId.Value || !HasValidData(stored))
                return null;

            return new MainDriftReceipt(goalId, stored.MainRevision, stored.GoalRevision, stored.MergeBase,
                stored.ConflictPaths, stored.Collisions);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return null;
        }
    }

    internal void Remove(GoalId goalId)
    {
        try { File.Delete(ReceiptPath(goalId)); }
        catch (DirectoryNotFoundException) { }
    }

    internal IReadOnlyList<GoalId> ListGoalIds()
    {
        try
        {
            return Directory.EnumerateFiles(_directory, "*.json")
                .Select(Path.GetFileNameWithoutExtension)
                .Where(OperatorControlReceiptStore.IsSafeIdentifier)
                .Select(name => new GoalId(name!))
                .ToArray();
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }

    private string ReceiptPath(GoalId goalId)
    {
        if (!OperatorControlReceiptStore.IsSafeIdentifier(goalId.Value))
            throw new ArgumentException("A safe goal identifier is required.", nameof(goalId));

        return Path.Combine(_directory, goalId.Value + ".json");
    }

    private static bool HasValidData(StoredReceipt receipt) =>
        !string.IsNullOrWhiteSpace(receipt.MainRevision) &&
        !string.IsNullOrWhiteSpace(receipt.GoalRevision) &&
        !string.IsNullOrWhiteSpace(receipt.MergeBase) &&
        receipt.ConflictPaths is not null && receipt.ConflictPaths.All(path => !string.IsNullOrEmpty(path)) &&
        receipt.Collisions is not null && receipt.Collisions.All(collision => collision is not null &&
            !string.IsNullOrWhiteSpace(collision.Identifier) && !string.IsNullOrEmpty(collision.GoalPath) &&
            !string.IsNullOrWhiteSpace(collision.MainCommit) && !string.IsNullOrEmpty(collision.MainPath));

    private sealed record StoredReceipt(string GoalId, string MainRevision, string GoalRevision, string MergeBase,
        IReadOnlyList<string> ConflictPaths, IReadOnlyList<MainDriftSymbolCollision> Collisions);
}
