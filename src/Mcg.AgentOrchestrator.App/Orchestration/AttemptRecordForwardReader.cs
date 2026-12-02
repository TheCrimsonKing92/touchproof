using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using static Mcg.AgentOrchestrator.App.Orchestration.StorageRetentionMaintenance;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class AttemptRecordForwardReader
{
    internal enum ReadStatus
    {
        Completed,
        HolderMarker,
        Fallback
    }

    private enum IdentityProperty { AttemptId, GoalId, Ordinal, StartedAt, Outcome, ReconciledAt }

    private static readonly byte[][] IdentityNames =
        ["attemptId"u8.ToArray(), "goalId"u8.ToArray(), "ordinal"u8.ToArray(), "startedAt"u8.ToArray(),
            "outcome"u8.ToArray(), "reconciledAt"u8.ToArray()];

    private const int NormalizedPaths = 7;
    private const int Checks = 8;
    private const int TestResults = 9;
    private static readonly string[] PathNames =
        ["stdoutPath", "stderrPath", "exitCodePath", "heartbeatPath", "resultPath", "metadataPath",
            "executionDirectory", "normalizedTestResultPaths", "checks", "testResultPaths"];
    private static readonly byte[][] PathNamesUtf8 = Array.ConvertAll(PathNames, name => Encoding.UTF8.GetBytes(name));

    internal static ReadOnlySpan<string> DeclaredPathProperties => PathNames.AsSpan(0, NormalizedPaths);

    internal static ReadStatus Read(ReadOnlySpan<byte> bytes, string path, string goalDirectory,
        string expectedGoalId, out AttemptIdentityRead result)
    {
        result = default;
        if (!Utf8.IsValid(bytes) || bytes.StartsWith(Encoding.UTF8.Preamble))
            return ReadStatus.Fallback;

        try
        {
            var reader = new Utf8JsonReader(bytes);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return ReadStatus.Fallback;

            var rootStart = (int)reader.TokenStartIndex;
            Span<ValueSlice> identity = stackalloc ValueSlice[IdentityNames.Length];
            Span<ValueSlice> paths = stackalloc ValueSlice[PathNames.Length];
            identity.Clear();
            paths.Clear();
            var hasHolderMarker = ReadObjectProperties(ref reader, identity, paths);
            var rootEnd = (int)reader.BytesConsumed;
            if (reader.Read())
                return ReadStatus.Fallback;
            if (hasHolderMarker)
                return ReadStatus.HolderMarker;

            result = BuildIdentity(bytes, bytes[rootStart..rootEnd], identity, paths, path, goalDirectory, expectedGoalId);
            return ReadStatus.Completed;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // The document reader supplies the original failure or exception for these inputs.
            return ReadStatus.Fallback;
        }
    }

    private static bool ReadObjectProperties(ref Utf8JsonReader reader, scoped Span<ValueSlice> identity,
        scoped Span<ValueSlice> paths)
    {
        var hasHolderMarker = false;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            // ValueTextEquals can reject a long escaped name by length before checking its escapes.
            if (reader.ValueIsEscaped)
                _ = reader.GetString();

            if (!identity.IsEmpty)
            {
                hasHolderMarker |= reader.ValueTextEquals("holderContractVersion"u8) ||
                    reader.ValueTextEquals("executionProtocol"u8);
                var identityIndex = FindProperty(ref reader, IdentityNames);
                if (identityIndex >= 0)
                {
                    identity[identityIndex] = ReadPropertyValue(ref reader);
                    continue;
                }
            }

            var pathIndex = FindProperty(ref reader, PathNamesUtf8);
            if (pathIndex >= 0)
                paths[pathIndex] = ReadPropertyValue(ref reader);
            else
                reader.Skip();
        }
        return hasHolderMarker;
    }

    private static int FindProperty(ref Utf8JsonReader reader, byte[][] names)
    {
        for (var index = 0; index < names.Length; index++)
            if (reader.ValueTextEquals(names[index])) return index;
        return -1;
    }

    private static ValueSlice ReadPropertyValue(ref Utf8JsonReader reader)
    {
        reader.Read();
        var start = (int)reader.TokenStartIndex;
        reader.Skip();
        return new(start, (int)reader.BytesConsumed - start);
    }

    private static AttemptIdentityRead BuildIdentity(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> root,
        ReadOnlySpan<ValueSlice> identity, ReadOnlySpan<ValueSlice> paths, string path, string goalDirectory,
        string expectedGoalId)
    {
        // Resolve duplicates before interpreting values, in the same order as the document reader.
        var attemptIdValue = identity[(int)IdentityProperty.AttemptId].Read(bytes);
        var goalIdValue = identity[(int)IdentityProperty.GoalId].Read(bytes);
        var ordinalValue = identity[(int)IdentityProperty.Ordinal].Read(bytes);
        var startedAtValue = identity[(int)IdentityProperty.StartedAt].Read(bytes);
        var outcomeValue = identity[(int)IdentityProperty.Outcome].Read(bytes);
        if (attemptIdValue.TokenType != JsonTokenType.String || goalIdValue.TokenType != JsonTokenType.String ||
            ordinalValue.TokenType == JsonTokenType.None || !ordinalValue.TryGetInt32(out var ordinal) ||
            startedAtValue.TokenType == JsonTokenType.None || !startedAtValue.TryGetDateTimeOffset(out var startedAt) ||
            outcomeValue.TokenType == JsonTokenType.None)
        {
            return new(null, MissingAttemptIdentity);
        }

        var attemptId = attemptIdValue.GetString()!;
        if (!MatchesAttemptRecordIdentity(path, goalDirectory, expectedGoalId, attemptId, goalIdValue.GetString()))
            return new(null, MismatchedAttemptIdentity);

        var failed = outcomeValue.TokenType == JsonTokenType.Number && outcomeValue.TryGetInt32(out var numeric)
            ? numeric == (int)ConductorParallelAcceptanceAttemptOutcome.Failed
            : outcomeValue.TokenType == JsonTokenType.String &&
              outcomeValue.GetString()?.Equals("failed", StringComparison.OrdinalIgnoreCase) == true;
        var reconciledAt = identity[(int)IdentityProperty.ReconciledAt].Read(bytes);
        var reconciled = reconciledAt.TokenType == JsonTokenType.String && reconciledAt.TryGetDateTimeOffset(out _);
        var declaredPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddPaths(bytes, paths, goalDirectory, declaredPaths);
        var lifecycleRevision = Convert.ToHexStringLower(SHA256.HashData(root));
        return new(new RetentionAttemptIdentity(attemptId, ordinal, startedAt, failed, reconciled,
            declaredPaths.Count == 0 ? null : declaredPaths.OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray(),
            lifecycleRevision), null);
    }

    private static void AddPaths(ReadOnlySpan<byte> bytes, ReadOnlySpan<ValueSlice> properties,
        string goalDirectory, HashSet<string> paths)
    {
        // Add in document-reader order so case-insensitive duplicates keep the same spelling.
        for (var index = 0; index < NormalizedPaths; index++)
        {
            var value = properties[index].Read(bytes);
            if (value.TokenType == JsonTokenType.String)
                AddDeclaredPath(paths, goalDirectory, value.GetString());
        }

        var normalized = properties[NormalizedPaths].Read(bytes);
        if (normalized.TokenType == JsonTokenType.StartArray)
        {
            while (normalized.Read() && normalized.TokenType != JsonTokenType.EndArray)
            {
                if (normalized.TokenType == JsonTokenType.String)
                    AddDeclaredPath(paths, goalDirectory, normalized.GetString());
                else
                    normalized.Skip();
            }
        }

        var checksBytes = properties[Checks].GetBytes(bytes);
        var checks = properties[Checks].Read(bytes);
        if (checks.TokenType == JsonTokenType.StartArray)
        {
            Span<ValueSlice> checkPaths = stackalloc ValueSlice[PathNames.Length];
            while (checks.Read() && checks.TokenType != JsonTokenType.EndArray)
            {
                if (checks.TokenType == JsonTokenType.StartObject)
                {
                    checkPaths.Clear();
                    ReadObjectProperties(ref checks, [], checkPaths);
                    // Sorting individual checks cannot change which spelling wins across checks.
                    AddPaths(checksBytes, checkPaths, goalDirectory, paths);
                }
                else
                    checks.Skip();
            }
        }

        var testResults = properties[TestResults].Read(bytes);
        if (testResults.TokenType == JsonTokenType.StartArray)
        {
            while (testResults.Read() && testResults.TokenType != JsonTokenType.EndArray)
            {
                if (testResults.TokenType == JsonTokenType.String)
                {
                    foreach (var peer in NormalizedTestResultRetentionPaths.WithNormalizedPeer(testResults.GetString()))
                        AddDeclaredPath(paths, goalDirectory, peer);
                }
                else
                    testResults.Skip();
            }
        }
    }

    private readonly record struct ValueSlice(int Start, int Length)
    {
        internal ReadOnlySpan<byte> GetBytes(ReadOnlySpan<byte> bytes) => bytes.Slice(Start, Length);

        internal Utf8JsonReader Read(ReadOnlySpan<byte> bytes)
        {
            var reader = new Utf8JsonReader(GetBytes(bytes));
            if (Length != 0) reader.Read();
            return reader;
        }
    }
}
