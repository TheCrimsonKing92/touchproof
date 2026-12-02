using Microsoft.Data.Sqlite;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class OrchestratorAttemptRootLeakGuardTests
{
    [Fact]
    public void NewNonGoalEntriesAreFlaggedAndExistingEntriesAreIgnored()
    {
        var repository = Path.Combine(Path.GetTempPath(), $"mcg-attempt-root-guard-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(repository, ".git"));
        try
        {
            var createdByThisProcess = "feedfacefeedfacefeedfacefeedface";
            GoalAcceptanceVerifier.ResolveOwnerResultsPrefix(repository, new GoalId(createdByThisProcess), "gate");
            var root = Path.Combine(repository, ".orchestrator", "acceptance-gate-attempts");
            var createdByAnotherProcess = Path.Combine(root, "other-process");
            var unmarked = Path.Combine(root, "unmarked");
            Directory.CreateDirectory(createdByAnotherProcess);
            Directory.CreateDirectory(unmarked);
            File.WriteAllText(
                Path.Combine(createdByAnotherProcess, AcceptanceOwnerResultsRoot.OwnerResultsCreatorFileName),
                $"{Environment.ProcessId}:0");

            var baseline = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "old-fixture" };
            var current = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "old-fixture", createdByThisProcess, "other-process", "unmarked", "operator",
                "aabbccddaabbccddaabbccddaabbccdd"
            };
            var goals = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "aabbccddaabbccddaabbccddaabbccdd"
            };

            Assert.Equal([createdByThisProcess], OrchestratorAttemptRootLeakGuardFixture.FindLeaks(root, baseline, current, goals));
            Assert.Equal(
                ["other-process", "unmarked"],
                OrchestratorAttemptRootLeakGuardFixture.FindIgnoredEntries(root, baseline, current, goals));
            using var diagnostics = new StringWriter();
            OrchestratorAttemptRootLeakGuardFixture.WriteIgnoredEntries(
                diagnostics, "acceptance-gate-attempts", root, baseline, current, goals);
            Assert.Equal(
                $"attempt-root-leak-guard ignored root=acceptance-gate-attempts entry=other-process reason=creator-not-current-process{Environment.NewLine}" +
                $"attempt-root-leak-guard ignored root=acceptance-gate-attempts entry=unmarked reason=creator-not-current-process{Environment.NewLine}",
                diagnostics.ToString());
        }
        finally
        {
            Directory.Delete(repository, recursive: true);
        }
    }

    [Fact]
    public void MissingAttemptRootSnapshotsAsEmpty()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"mcg-absent-attempt-root-{Guid.NewGuid():N}");
        Assert.Empty(OrchestratorAttemptRootLeakGuardFixture.Snapshot(missing));
    }

    [Fact]
    public void GoalIdsComeFromReadOnlyStateDbAndMissingDbSkips()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mcg-attempt-root-guard-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var database = Path.Combine(root, "state.db");
        try
        {
            Assert.False(OrchestratorAttemptRootLeakGuardFixture.TryReadGoalIds(database, out _));
            using (var connection = new SqliteConnection($"Data Source={database};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE goals (id TEXT PRIMARY KEY); INSERT INTO goals (id) VALUES ('aabbccddaabbccddaabbccddaabbccdd');";
                command.ExecuteNonQuery();
            }

            Assert.True(OrchestratorAttemptRootLeakGuardFixture.TryReadGoalIds(database, out var goals));
            Assert.Contains("aabbccddaabbccddaabbccddaabbccdd", goals);
            Assert.Empty(OrchestratorAttemptRootLeakGuardFixture.FindLeaks(
                root,
                new HashSet<string>(),
                new HashSet<string> { "aabbccddaabbccddaabbccddaabbccdd", "operator" },
                goals));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DisposalRecordsOneStepDiagnosticWhenCreatorMarkerCheckThrows()
    {
        var repository = Directory.CreateTempSubdirectory("mcg-attempt-root-guard-").FullName;
        try
        {
            var state = CreateStateDb(repository);
            var racingEntry = Path.Combine(state, "acceptance-gate-attempts", "racing-entry");
            var failure = new IOException("forced creator-marker read race");
            using var diagnostics = new StringWriter();
            var fixture = new OrchestratorAttemptRootLeakGuardFixture(
                repository, diagnostics, entry => entry == racingEntry ? throw failure : false);
            Directory.CreateDirectory(racingEntry);

            await fixture.DisposeAsync();

            var line = Assert.Single(diagnostics.ToString().Split(Environment.NewLine),
                candidate => candidate.StartsWith(AssemblyCleanupFailureDiagnostic.Prefix + " ", StringComparison.Ordinal));
            Assert.Equal(nameof(OrchestratorAttemptRootLeakGuardFixture),
                AssemblyCleanupFailureDiagnosticTests.ReadField(line, "fixture"));
            Assert.Equal("leak-detection:acceptance-gate-attempts",
                AssemblyCleanupFailureDiagnosticTests.ReadField(line, "step"));
            Assert.Equal(typeof(IOException).FullName,
                AssemblyCleanupFailureDiagnosticTests.ReadField(line, "exceptionType"));
            Assert.Equal(failure.Message, AssemblyCleanupFailureDiagnosticTests.ReadField(line, "message"));
            Assert.False(string.IsNullOrWhiteSpace(failure.StackTrace));
            Assert.Equal(failure.StackTrace, AssemblyCleanupFailureDiagnosticTests.ReadField(line, "stackTrace"));
        }
        finally
        {
            Directory.Delete(repository, recursive: true);
        }
    }

    [Fact]
    public async Task DisposalThrowsInvariantNamingRealLeak()
    {
        var repository = Directory.CreateTempSubdirectory("mcg-attempt-root-guard-").FullName;
        try
        {
            var state = CreateStateDb(repository);
            using var diagnostics = new StringWriter();
            var fixture = new OrchestratorAttemptRootLeakGuardFixture(
                repository, diagnostics, AcceptanceOwnerResultsRoot.WasOwnerResultsDirectoryCreatedByCurrentProcess);
            AcceptanceOwnerResultsRoot.CreateOwnerResultsDirectory(
                Path.Combine(state, "acceptance-gate-attempts", "leaked-entry"));

            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.DisposeAsync().AsTask());

            Assert.StartsWith("Test assembly created non-goal entries in live attempt roots: " +
                "acceptance-gate-attempts/leaked-entry created=", failure.Message, StringComparison.Ordinal);
            Assert.EndsWith($" children={AcceptanceOwnerResultsRoot.OwnerResultsCreatorFileName}",
                failure.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(repository, recursive: true);
        }
    }

    [Fact]
    public async Task ObservationFailureInOneRootStillExaminesOtherRootAndKeepsBaselineExclusions()
    {
        var repository = Directory.CreateTempSubdirectory("mcg-attempt-root-guard-").FullName;
        try
        {
            const string goalId = "aabbccddaabbccddaabbccddaabbccdd";
            var state = CreateStateDb(repository, goalId);
            var otherRoot = Path.Combine(state, "pre-review-evidence-attempts");
            AcceptanceOwnerResultsRoot.CreateOwnerResultsDirectory(Path.Combine(otherRoot, "baseline-entry"));
            var racingEntry = Path.Combine(state, "acceptance-gate-attempts", "racing-entry");
            var otherLeak = Path.Combine(otherRoot, "other-root-leak");
            var unmarkedEntry = Path.Combine(otherRoot, "unmarked-entry");
            var examined = new List<string>();
            using var diagnostics = new StringWriter();
            var fixture = new OrchestratorAttemptRootLeakGuardFixture(repository, diagnostics, entry =>
            {
                examined.Add(entry);
                return entry == racingEntry
                    ? throw new IOException("forced creator-marker read race")
                    : AcceptanceOwnerResultsRoot.WasOwnerResultsDirectoryCreatedByCurrentProcess(entry);
            });
            Directory.CreateDirectory(racingEntry);
            AcceptanceOwnerResultsRoot.CreateOwnerResultsDirectory(Path.Combine(otherRoot, "operator"));
            AcceptanceOwnerResultsRoot.CreateOwnerResultsDirectory(Path.Combine(otherRoot, goalId));
            AcceptanceOwnerResultsRoot.CreateOwnerResultsDirectory(otherLeak);
            Directory.CreateDirectory(unmarkedEntry);

            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.DisposeAsync().AsTask());

            Assert.StartsWith("Test assembly created non-goal entries in live attempt roots: " +
                "pre-review-evidence-attempts/other-root-leak created=", failure.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("; ", failure.Message, StringComparison.Ordinal);
            string[] expectedEntries = [racingEntry, otherLeak, unmarkedEntry];
            Assert.Equal(expectedEntries, examined.Order(StringComparer.Ordinal));
            var lines = diagnostics.ToString().Split(Environment.NewLine);
            var step = Assert.Single(lines, line =>
                line.StartsWith(AssemblyCleanupFailureDiagnostic.Prefix + " ", StringComparison.Ordinal) &&
                line.Contains(" step=", StringComparison.Ordinal));
            Assert.Equal("leak-detection:acceptance-gate-attempts",
                AssemblyCleanupFailureDiagnosticTests.ReadField(step, "step"));
            Assert.Contains(
                "attempt-root-leak-guard ignored root=pre-review-evidence-attempts entry=unmarked-entry reason=creator-not-current-process",
                lines);
        }
        finally
        {
            Directory.Delete(repository, recursive: true);
        }
    }

    private static string CreateStateDb(string repository, string? goalId = null)
    {
        var state = Directory.CreateDirectory(Path.Combine(repository, ".orchestrator")).FullName;
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(state, "state.db"),
            Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE goals (id TEXT PRIMARY KEY)";
        command.ExecuteNonQuery();
        if (goalId is not null)
        {
            command.CommandText = "INSERT INTO goals (id) VALUES ($goalId)";
            command.Parameters.AddWithValue("$goalId", goalId);
            command.ExecuteNonQuery();
        }

        return state;
    }
}
