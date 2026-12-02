using System.Text.Json;
using Xunit;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class AcceptanceTestRunPreparationOwnerRecordTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("mcg-owner-preparation-");

    [Fact]
    public async Task LocalTelemetryPreparationPublishesEachReceiptBeforeLaunch()
    {
        var goalDirectory = _root.CreateSubdirectory("goal").FullName;
        var nested = Directory.CreateDirectory(Path.Combine(goalDirectory, "nested")).FullName;
        var first = Path.Combine(goalDirectory, "first.trx");
        var second = Path.Combine(nested, "second.trx");
        var telemetry = new GoalAcceptanceVerifier.DotnetTestTelemetry([first, second], []);
        await using var context = CreateOwner(goalDirectory, "attempt");
        File.WriteAllText(first, "stale TRX");
        File.WriteAllText(second, "stale TRX");

        GoalAcceptanceVerifierTestTelemetry.PrepareTestTelemetryForRun(telemetry, context);

        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));
        var firstRecord = AssertRecord(goalDirectory, "first.trx");
        var secondRecord = AssertRecord(nested, "nested/second.trx");
        var firstBytes = File.ReadAllBytes(firstRecord);
        var secondBytes = File.ReadAllBytes(secondRecord);
        File.SetLastWriteTimeUtc(firstRecord, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var firstWriteTime = File.GetLastWriteTimeUtc(firstRecord);

        GoalAcceptanceVerifierTestTelemetry.PrepareTestTelemetryForRun(telemetry, context);

        Assert.Equal(firstRecord, AssertRecord(goalDirectory, "first.trx"));
        Assert.Equal(secondRecord, AssertRecord(nested, "nested/second.trx"));
        Assert.Equal(firstBytes, File.ReadAllBytes(firstRecord));
        Assert.Equal(secondBytes, File.ReadAllBytes(secondRecord));
        Assert.Equal(firstWriteTime, File.GetLastWriteTimeUtc(firstRecord));
        Assert.Empty(Directory.GetFiles(goalDirectory, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task FailedPublicationStopsPreparationBeforeClearingTheStaleReceipt()
    {
        var goalDirectory = _root.CreateSubdirectory("goal").FullName;
        var receipt = Path.Combine(goalDirectory, "case.trx");
        var telemetry = new GoalAcceptanceVerifier.DotnetTestTelemetry([receipt], []);
        await using var context = CreateOwner(goalDirectory, "attempt");
        GoalAcceptanceVerifierTestTelemetry.PrepareTestTelemetryForRun(telemetry, context);
        var record = AssertRecord(goalDirectory, "case.trx");
        File.WriteAllText(record, "{");
        File.WriteAllText(receipt, "stale TRX");

        Assert.Throws<IOException>(() => GoalAcceptanceVerifierTestTelemetry.PrepareTestTelemetryForRun(telemetry, context));
        Assert.Equal("stale TRX", File.ReadAllText(receipt));
        Assert.Equal("{", File.ReadAllText(record));
    }

    [Fact]
    public async Task LocalTelemetryOutsideTheGoalAndOperatorRunsPublishNoRecords()
    {
        var goalDirectory = _root.CreateSubdirectory("goal").FullName;
        var operatorDirectory = _root.CreateSubdirectory("operator").FullName;
        var receipt = Path.Combine(operatorDirectory, "case.trx");
        var telemetry = new GoalAcceptanceVerifier.DotnetTestTelemetry([receipt], []);
        await using var context = CreateOwner(goalDirectory, "attempt");
        await using var operatorContext = CreateOwner(operatorDirectory, "operator-attempt");

        GoalAcceptanceVerifierTestTelemetry.PrepareTestTelemetryForRun(telemetry, context);
        GoalAcceptanceVerifierTestTelemetry.PrepareTestTelemetryForRun(telemetry, operatorContext);

        Assert.True(File.Exists(Path.Combine(operatorDirectory, ".mtp-run-ownership.json")));
        Assert.Empty(Directory.GetFiles(_root.FullName, "*.artifact-owner.json", SearchOption.AllDirectories));
    }

    private AcceptanceAttemptExecutionOwner CreateOwner(string goalDirectory, string attemptId) =>
        new(new AcceptanceAttemptIdentity(attemptId, Path.GetFileName(goalDirectory), _root.FullName,
            "candidate", "main", "commit", Path.Combine(goalDirectory, attemptId), null, Environment.ProcessId, null),
            new AcceptanceGateEngineSettings());

    private static string AssertRecord(string directory, string identity)
    {
        var path = Assert.Single(Directory.GetFiles(directory, "*.artifact-owner.json"));
        using var record = JsonDocument.Parse(File.ReadAllBytes(path));
        Assert.Equal("goal", record.RootElement.GetProperty("goalId").GetString());
        Assert.Equal("attempt", record.RootElement.GetProperty("attemptId").GetString());
        Assert.Equal(identity, record.RootElement.GetProperty("artifactIdentity").GetString());
        return path;
    }

    public void Dispose() => _root.Delete(recursive: true);
}
