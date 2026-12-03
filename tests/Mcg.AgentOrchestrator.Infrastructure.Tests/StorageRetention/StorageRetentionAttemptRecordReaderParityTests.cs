using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Xunit;

public sealed class StorageRetentionAttemptRecordReaderParityTests
{
    private const string GoalId = RetentionReclaimFixture.CompletedId;
    private const string AttemptId = "attempt-123";
    private const string Timestamp = "2026-08-21T12:00:00+00:00";
    private static readonly DateTimeOffset StartedAt = RetentionReclaimFixture.Now.AddDays(-30);

    [Fact]
    public void Read_RecordWithoutHolderMarker_CompletesWithoutDocument()
    {
        using var fixture = new RetentionReclaimFixture();
        var directory = Path.Combine(fixture.AttemptRoot(), GoalId);
        var metadata = Path.Combine(directory, AttemptId + ".attempt.json");
        var root = Encoding.UTF8.GetBytes(RecordJson(extra: """
            , "stdoutPath":"stdout.log", "stderrPath":"stderr.log", "exitCodePath":"exit.txt",
            "heartbeatPath":"heartbeat.json", "resultPath":"result.json", "metadataPath":"metadata.json",
            "executionDirectory":"execution",
            "unrelated":{"executionProtocol":"out-of-process"},
            "HolderContractVersion":1
            """));
        byte[] bytes = [.. " \r\n"u8, .. root, .. "\t \r\n"u8];

        var status = AttemptRecordForwardReader.Read(bytes, metadata, directory, GoalId, out var read);

        Assert.Equal(AttemptRecordForwardReader.ReadStatus.Completed, status);
        Assert.Null(read.Failure);
        var identity = Assert.IsType<RetentionAttemptIdentity>(read.Identity);
        Assert.Equal(AttemptId, identity.AttemptId);
        Assert.Equal(7, identity.Ordinal);
        Assert.Equal(StartedAt, identity.StartedAt);
        Assert.True(identity.Failed);
        Assert.True(identity.Reconciled);
        Assert.Equal<string>(
            new[] { "execution", "exit.txt", "heartbeat.json", "metadata.json", "result.json", "stderr.log", "stdout.log" }
                .Select(path => Path.Combine(directory, path)),
            Assert.IsAssignableFrom<IReadOnlyList<string>>(identity.DeclaredPaths));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(root)).ToLowerInvariant(), identity.LifecycleRevision);
    }

    [Theory]
    [InlineData("numeric-outcome", null)]
    [InlineData("string-outcome", null)]
    [InlineData("missing-reconciled-at", null)]
    [InlineData("unparseable-reconciled-at", null)]
    [InlineData("nested-checks", null)]
    [InlineData("test-result-normalized-peer", null)]
    [InlineData("byte-order-mark", null)]
    [InlineData("goal-id-mismatch", "attempt-metadata-canonical-identity-mismatch")]
    [InlineData("missing-required-field", "attempt-metadata-missing-authoritative-identity")]
    [InlineData("malformed-json", "attempt-metadata-unreadable:JsonReaderException")]
    [InlineData("trailing-garbage", "attempt-metadata-unreadable:JsonReaderException")]
    [InlineData("invalid-utf8", "attempt-metadata-unreadable:JsonReaderException")]
    [InlineData("duplicate-property-last-wins", null)]
    [InlineData("escaped-property-name", null)]
    [InlineData("case-variant-duplicate-paths", null)]
    [InlineData("unknown-escaped-value", null)]
    [InlineData("null-execution-protocol", null)]
    public void Read_FixtureRecord_MatchesDocumentReader(string variant, string? expectedFailure)
    {
        using var fixture = new RetentionReclaimFixture();
        var bytes = FixtureBytes(variant);
        var (metadata, directory) = WriteRecord(fixture, bytes);

        var expected = StorageRetentionMaintenance.ReadAttemptRecordWithDocumentForTests(metadata, directory, GoalId);
        var actual = StorageRetentionMaintenance.ReadAttemptRecordForTests(metadata, directory, GoalId);

        Assert.Equal(expectedFailure, expected.Failure);
        Assert.Equal(expectedFailure is null, expected.Identity is not null);
        AssertReadEqual(expected, actual);
        Assert.Equal(variant switch
        {
            "byte-order-mark" or "malformed-json" or "trailing-garbage" or "invalid-utf8"
                => AttemptRecordForwardReader.ReadStatus.Fallback,
            "null-execution-protocol" => AttemptRecordForwardReader.ReadStatus.HolderMarker,
            _ => AttemptRecordForwardReader.ReadStatus.Completed
        }, AttemptRecordForwardReader.Read(bytes, metadata, directory, GoalId, out _));
    }

    [Theory]
    [InlineData("non-object-root")]
    [InlineData("non-number-ordinal")]
    [InlineData("non-string-started-at")]
    [InlineData("invalid-escaped-root-name")]
    [InlineData("invalid-escaped-check-name")]
    public void Read_UnsupportedShape_PreservesDocumentException(string variant)
    {
        using var fixture = new RetentionReclaimFixture();
        // Keep the name long enough to bypass ValueTextEquals' short-name comparison.
        var invalidEscapedName = @"\uD800" + new string('x', 150);
        var json = variant switch
        {
            "non-object-root" => "[]",
            "non-number-ordinal" => """{"attemptId":"attempt-123","goalId":"expected","ordinal":"wrong-kind"}""",
            "non-string-started-at" => """{"attemptId":"attempt-123","goalId":"expected","ordinal":1,"startedAt":null}""",
            "invalid-escaped-root-name" => RecordJson(extra: $""", "{invalidEscapedName}":null"""),
            "invalid-escaped-check-name" => RecordJson(extra: $$""", "checks":[{"{{invalidEscapedName}}":null}]"""),
            _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, null)
        };
        var bytes = Encoding.UTF8.GetBytes(json);
        var (metadata, directory) = WriteRecord(fixture, bytes);

        Assert.Equal(AttemptRecordForwardReader.ReadStatus.Fallback,
            AttemptRecordForwardReader.Read(bytes, metadata, directory, GoalId, out _));
        var expected = Assert.Throws<InvalidOperationException>(() =>
            StorageRetentionMaintenance.ReadAttemptRecordWithDocumentForTests(metadata, directory, GoalId));
        var actual = Record.Exception(() =>
            StorageRetentionMaintenance.ReadAttemptRecordForTests(metadata, directory, GoalId));
        Assert.Equal(expected.GetType(), actual?.GetType());
    }

    [Theory]
    [InlineData("holder-contract-version")]
    [InlineData("execution-protocol-out-of-process")]
    public void Read_HolderMarkerRecord_UsesDocumentHolderCheck(string variant)
    {
        using var fixture = new RetentionReclaimFixture();
        var payload = fixture.WriteAttempt(GoalId, AttemptId, ordinal: 7, days: 30);
        var directory = Path.Combine(fixture.AttemptRoot(), GoalId);
        var metadata = Path.Combine(directory, AttemptId + ".attempt.json");
        var versioned = variant == "holder-contract-version";
        var attempt = new ConductorParallelAcceptanceAttempt(
            AttemptId, GoalId, GoalId[..8], 1, null, null, StartedAt, StartedAt, 0,
            versioned ? ConductorParallelAcceptanceAttemptOutcome.Passed : ConductorParallelAcceptanceAttemptOutcome.Running,
            Path.Combine(directory, "stdout.log"), Path.Combine(directory, "stderr.log"),
            Path.Combine(directory, "exit.txt"), Path.Combine(directory, "heartbeat.json"),
            Path.Combine(directory, "result.json"), metadata, ReconciledAt: StartedAt, Ordinal: 7)
        {
            HolderContractVersion = versioned ? 1 : 0
        };
        var json = (JsonObject)JsonSerializer.SerializeToNode(attempt, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.True(json.Remove(versioned ? "executionProtocol" : "holderContractVersion"));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(json);
        File.WriteAllBytes(metadata, bytes);
        File.SetLastWriteTimeUtc(metadata, StartedAt.UtcDateTime);

        using var document = JsonDocument.Parse(bytes);
        Assert.Equal(StartedAt, document.RootElement.GetProperty("reconciledAt").GetDateTimeOffset());
        Assert.True(StorageRetentionMaintenance.AcceptanceHolderPreventsRetention(document.RootElement));
        Assert.Equal(AttemptRecordForwardReader.ReadStatus.HolderMarker,
            AttemptRecordForwardReader.Read(bytes, metadata, directory, GoalId, out _));
        var expected = StorageRetentionMaintenance.ReadAttemptRecordWithDocumentForTests(metadata, directory, GoalId);
        var actual = StorageRetentionMaintenance.ReadAttemptRecordForTests(metadata, directory, GoalId);
        Assert.False(Assert.IsType<RetentionAttemptIdentity>(expected.Identity).Reconciled);
        AssertReadEqual(expected, actual);

        var result = FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, null, goals: [fixture.Goal(GoalId, GoalStatus.Completed)]);
        var decision = Assert.Single(result.Decisions, item =>
            item.Family == EvidenceArtifactFamily.AcceptanceGateAttempts && item.Path == directory);
        Assert.Equal(new EvidenceRetentionDecision(EvidenceArtifactFamily.AcceptanceGateAttempts,
            EvidenceRetentionAction.Preserved, directory, GoalId, EvidenceOwnerResolution.Unrecorded,
            "acceptance-holder-unsettled"), decision);
        Assert.True(File.Exists(payload));
    }

    private static void AssertReadEqual(StorageRetentionMaintenance.AttemptIdentityRead expected,
        StorageRetentionMaintenance.AttemptIdentityRead actual)
    {
        Assert.Equal(expected.Failure, actual.Failure);
        if (expected.Identity is null)
        {
            Assert.Null(actual.Identity);
            return;
        }

        var identity = Assert.IsType<RetentionAttemptIdentity>(actual.Identity);
        Assert.Equal(expected.Identity with { DeclaredPaths = null }, identity with { DeclaredPaths = null });
        if (expected.Identity.DeclaredPaths is { } paths)
            Assert.Equal<string>(paths, Assert.IsAssignableFrom<IReadOnlyList<string>>(identity.DeclaredPaths));
        else
            Assert.Null(identity.DeclaredPaths);
    }

    private static (string Metadata, string Directory) WriteRecord(RetentionReclaimFixture fixture, byte[] bytes)
    {
        var directory = Path.Combine(fixture.AttemptRoot(), GoalId);
        Directory.CreateDirectory(directory);
        var metadata = Path.Combine(directory, AttemptId + ".attempt.json");
        File.WriteAllBytes(metadata, bytes);
        return (metadata, directory);
    }

    private static byte[] FixtureBytes(string variant)
    {
        var json = variant switch
        {
            "numeric-outcome" or "byte-order-mark" or "invalid-utf8" => RecordJson(),
            "string-outcome" => RecordJson(outcome: ", \"outcome\":\"FaIlEd\""),
            "missing-reconciled-at" => RecordJson(reconciled: ""),
            "unparseable-reconciled-at" => RecordJson(reconciled: ", \"reconciledAt\":\"yesterday\""),
            "nested-checks" => RecordJson(extra: """
                , "checks":[null, {"stderrPath":"checks/stderr.log", "checks":[{"resultPath":"checks/nested.json"}]},
                    ["ignored"], {"normalizedTestResultPaths":[false,"checks/normalized.json"]}]
                """),
            "test-result-normalized-peer" => RecordJson(extra: """
                , "testResultPaths":[false, "suites/sample.trx", {"ignored":[]}, "suites/plain.log"]
                """),
            "goal-id-mismatch" => RecordJson(goalId: RetentionReclaimFixture.ActiveId),
            "missing-required-field" => RecordJson(outcome: ""),
            "malformed-json" => RecordJson(extra: """, "ignored":{"nested":[1,]}"""),
            "trailing-garbage" => RecordJson() + " {}",
            "duplicate-property-last-wins" => RecordJson(extra: """
                , "ordinal":9, "outcome":"passed", "stdoutPath":"first.log", "stdoutPath":"last.log",
                "checks":[{"stderrPath":"ignored.log"}], "checks":[{"stderrPath":"winner.log"}]
                """),
            "escaped-property-name" => RecordJson(extra: """
                , "\u006frdinal":8, "std\u006futPath":"escaped.log"
                """),
            "case-variant-duplicate-paths" => RecordJson(extra: """
                , "checks":[{"stderrPath":"LOWER.LOG"}], "normalizedTestResultPaths":["Lower.log"],
                "stderrPath":"lower.log", "StdoutPath":"ignored.log"
                """),
            "unknown-escaped-value" => RecordJson(extra: """, "ignored": [{"content":"\uD800"}]"""),
            "null-execution-protocol" => RecordJson(extra: """, "\u0065xecutionProtocol":null"""),
            _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, null)
        };
        var bytes = Encoding.UTF8.GetBytes(" \r\n" + json + "\t \r\n");
        return variant switch
        {
            "byte-order-mark" => [.. Encoding.UTF8.Preamble, .. bytes],
            "invalid-utf8" => [0xFF, .. bytes],
            _ => bytes
        };
    }

    private static string RecordJson(string goalId = GoalId, string outcome = ", \"outcome\":2",
        string reconciled = ", \"reconciledAt\":\"" + Timestamp + "\"", string extra = "") =>
        $$"""
        { "attemptId":"{{AttemptId}}", "goalId":"{{goalId}}", "ordinal":7, "startedAt":"{{Timestamp}}"
          {{outcome}}{{reconciled}}{{extra}}
        }
        """;
}
