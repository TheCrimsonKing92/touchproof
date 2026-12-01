using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: diagnostics use private writers and the leak guard uses a unique temporary repository and database.
public sealed class AssemblyCleanupFailureDiagnosticTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsyncRethrowsOriginalExceptionAfterWritingSelectableLine(bool asynchronous)
    {
        const string message = "known \"quoted\" C:\\path\r\nsecond line";
        var original = new InvalidOperationException(message);
        using var stderr = new StringWriter();
        Func<ValueTask> cleanup = asynchronous
            ? () => ThrowKnownAsync(original)
            : () => { ThrowKnown(original); return ValueTask.CompletedTask; };

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => AssemblyCleanupFailureDiagnostic.RunAsync("ProbeFixture", cleanup, stderr).AsTask());

        Assert.Same(original, thrown);
        Assert.Equal(message, thrown.Message);
        var output = stderr.ToString();
        using var reader = new StringReader(output);
        var line = reader.ReadLine();
        Assert.NotNull(line);
        Assert.Null(reader.ReadLine());
        Assert.StartsWith("assembly-temp-cleanup-failure ", line, StringComparison.Ordinal);
        Assert.Equal("ProbeFixture", ReadField(line, "fixture"));
        Assert.Equal(typeof(InvalidOperationException).FullName, ReadField(line, "exceptionType"));
        Assert.Equal(message, ReadField(line, "message"));

        var stackTrace = ReadField(line, "stackTrace");
        using var capturedTrace = new StringReader(stackTrace);
        using var thrownTrace = new StringReader(thrown.StackTrace!);
        var firstFrame = capturedTrace.ReadLine();
        Assert.NotNull(firstFrame);
        Assert.Contains(nameof(ThrowKnown), firstFrame, StringComparison.Ordinal);
        Assert.Equal(thrownTrace.ReadLine(), firstFrame);
        Assert.Equal(new[] { line }, AcceptanceAssemblyCleanupEvidence.SelectStderrLines(output, null));
    }

    [Fact]
    public async Task WriterFailureStillRethrowsOriginal()
    {
        var original = new InvalidOperationException("cleanup failed");
        using var stderr = new FailingWriter();

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => AssemblyCleanupFailureDiagnostic.RunAsync(
                "ProbeFixture", () => ValueTask.FromException(original), stderr).AsTask());

        Assert.Same(original, thrown);
        Assert.True(stderr.WriteAttempted);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("cpu-sampler-flush")]
    [InlineData("teardown-telemetry")]
    [InlineData("open-connection-report")]
    [InlineData("holder-report")]
    public async Task DisposeAsyncDiagnosesThrowingStepsAndStillDisposesTracker(string? throwingStep)
    {
        const string holderMessage = "holder report detail";
        var failures = new Dictionary<string, Exception>
        {
            ["cpu-sampler-flush"] = new InvalidOperationException("CPU sampler failed"),
            ["teardown-telemetry"] = new IOException("Teardown writer failed"),
            ["open-connection-report"] = new ArgumentException("Open connection lookup failed"),
            ["holder-report"] = new NotSupportedException("Holder report failed")
        };
        var attempted = new List<string>();
        var outcome = TempRootDeleteOutcome.Failure("owned-root", new IOException("Release failed"));
        using var stderr = new TeardownWriter(() => Attempt("teardown-telemetry"));
        var fixture = new AssemblyTempRootCleanupFixture(
            () =>
            {
                attempted.Add("temp-root-release");
                return outcome;
            },
            stderr,
            flushCpuSampler: () => Attempt("cpu-sampler-flush"),
            findOpenConnections: _ =>
            {
                Attempt("open-connection-report");
                return [];
            },
            describeHolders: _ =>
            {
                Attempt("holder-report");
                return new(holderMessage, [], [], 0);
            });
        Assert.False(fixture.IsConnectionTrackerDisposed);

        await fixture.DisposeAsync();

        Assert.True(fixture.IsConnectionTrackerDisposed);
        Assert.Equal(
            ["cpu-sampler-flush", "teardown-telemetry", "temp-root-release", "open-connection-report", "holder-report"],
            attempted);

        var lines = stderr.ToString().Split(Environment.NewLine)
            .Where(line => line.StartsWith(AssemblyCleanupFailureDiagnostic.Prefix + " ", StringComparison.Ordinal))
            .ToArray();
        var expectedSteps = attempted.Where(step => failures.ContainsKey(step) && ShouldThrow(step)).ToArray();
        Assert.Equal(expectedSteps.Length + 1, lines.Length);
        for (var i = 0; i < expectedSteps.Length; i++)
        {
            var step = expectedSteps[i];
            AssertStepFailure(lines[i], nameof(AssemblyTempRootCleanupFixture), step, failures[step]);
        }

        var releaseLine = lines[^1];
        Assert.DoesNotContain(" step=", releaseLine, StringComparison.Ordinal);
        var releaseMessage = ReadField(releaseLine, "message");
        Assert.Contains("Release failed", releaseMessage, StringComparison.Ordinal);
        if (ShouldThrow("holder-report"))
        {
            Assert.DoesNotContain(holderMessage, releaseMessage, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains(holderMessage, releaseMessage, StringComparison.Ordinal);
        }

        bool ShouldThrow(string step) => throwingStep is null || throwingStep == step;

        void Attempt(string step)
        {
            attempted.Add(step);
            if (ShouldThrow(step))
            {
                ThrowKnown(failures[step]);
            }
        }
    }

    [Fact]
    public async Task DisposeAsyncDiagnosesThrowingReleaseAndDisposesTracker()
    {
        var original = new IOException("release callback threw");
        using var stderr = new StringWriter();
        var fixture = new AssemblyTempRootCleanupFixture(() => throw original, stderr);

        await fixture.DisposeAsync();

        Assert.True(fixture.IsConnectionTrackerDisposed);
        var line = Assert.Single(AcceptanceAssemblyCleanupEvidence.SelectStderrLines(stderr.ToString(), null));
        AssertStepFailure(line, nameof(AssemblyTempRootCleanupFixture), "temp-root-release", original);
    }

    [Fact]
    public void RunBestEffortStepWritesOneSelectableLineWithMessageAndStack()
    {
        var original = new InvalidOperationException("known \"quoted\" C:\\path\r\nsecond line");
        using var stderr = new StringWriter();

        AssemblyCleanupFailureDiagnostic.RunBestEffortStep("ProbeFixture", "probe", () => ThrowKnown(original), stderr);

        using var reader = new StringReader(stderr.ToString());
        var line = reader.ReadLine();
        Assert.NotNull(line);
        Assert.Null(reader.ReadLine());
        AssertStepFailure(line, "ProbeFixture", "probe", original);
        Assert.Contains(nameof(ThrowKnown), ReadField(line, "stackTrace"), StringComparison.Ordinal);
        Assert.Equal(new[] { line }, AcceptanceAssemblyCleanupEvidence.SelectStderrLines(stderr.ToString(), null));
    }

    [Fact]
    public void RunBestEffortStepSuppressesWriterFailure()
    {
        using var stderr = new FailingWriter();

        AssemblyCleanupFailureDiagnostic.RunBestEffortStep(
            "ProbeFixture", "probe", () => throw new IOException("step failed"), stderr);

        Assert.True(stderr.WriteAttempted);
    }

    [Fact]
    public async Task LeakGuardDisposalRethrowsLeakMessageAndWrapperLineCarriesIt()
    {
        var repository = Path.Combine(Path.GetTempPath(), $"mcg-cleanup-leak-guard-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(repository, ".git"));
        try
        {
            var state = Directory.CreateDirectory(Path.Combine(repository, ".orchestrator"));
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(state.FullName, "state.db"),
                Pooling = false
            }.ToString();
            using (var connection = new SqliteConnection(connectionString))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE goals (id TEXT PRIMARY KEY)";
                command.ExecuteNonQuery();
            }

            var fixture = new OrchestratorAttemptRootLeakGuardFixture();
            var fixtureType = typeof(OrchestratorAttemptRootLeakGuardFixture);
            const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
            var rootField = fixtureType.GetField("repositoryRoot", privateInstance);
            var baselineField = fixtureType.GetField("baseline", privateInstance);
            var disposeCore = fixtureType.GetMethod("DisposeCore", privateInstance);
            Assert.NotNull(rootField);
            Assert.NotNull(baselineField);
            Assert.NotNull(disposeCore);
            rootField.SetValue(fixture, repository);
            var baseline = Assert.IsType<Dictionary<string, HashSet<string>>>(baselineField.GetValue(fixture));
            foreach (var rootName in OrchestratorAttemptRootLeakGuardFixture.AttemptRootNames)
            {
                var snapshot = OrchestratorAttemptRootLeakGuardFixture.Snapshot(Path.Combine(state.FullName, rootName));
                Assert.Empty(snapshot);
                baseline[rootName] = snapshot;
            }

            const string leak = "feedfacefeedfacefeedfacefeedface";
            GoalAcceptanceVerifier.ResolveOwnerResultsPrefix(repository, new GoalId(leak), "gate");
            var leakRoot = Path.Combine(state.FullName, "acceptance-gate-attempts", leak);
            Assert.True(AcceptanceOwnerResultsRoot.WasOwnerResultsDirectoryCreatedByCurrentProcess(leakRoot));
            using var stderr = new StringWriter();

            var thrown = await Assert.ThrowsAsync<InvalidOperationException>(
                () => AssemblyCleanupFailureDiagnostic.RunAsync(
                    fixtureType.Name, disposeCore.CreateDelegate<Func<ValueTask>>(fixture), stderr).AsTask());

            Assert.StartsWith("Test assembly created non-goal entries in live attempt roots: " +
                $"acceptance-gate-attempts/{leak} created=", thrown.Message, StringComparison.Ordinal);
            Assert.EndsWith($" children={AcceptanceOwnerResultsRoot.OwnerResultsCreatorFileName}",
                thrown.Message, StringComparison.Ordinal);
            var line = Assert.Single(AcceptanceAssemblyCleanupEvidence.SelectStderrLines(stderr.ToString(), null));
            Assert.Equal(fixtureType.Name, ReadField(line, "fixture"));
            Assert.Equal(thrown.Message, ReadField(line, "message"));
        }
        finally
        {
            Directory.Delete(repository, recursive: true);
        }
    }

    private static void AssertStepFailure(string line, string fixture, string step, Exception exception)
    {
        Assert.StartsWith(AssemblyCleanupFailureDiagnostic.Prefix + " ", line, StringComparison.Ordinal);
        Assert.Equal(fixture, ReadField(line, "fixture"));
        Assert.Equal(step, ReadField(line, "step"));
        Assert.Equal(exception.GetType().FullName, ReadField(line, "exceptionType"));
        Assert.Equal(exception.Message, ReadField(line, "message"));
        Assert.NotNull(exception.StackTrace);
        Assert.Equal(exception.StackTrace, ReadField(line, "stackTrace"));
    }

    internal static string ReadField(string line, string key)
    {
        var match = Regex.Match(line, $""" {Regex.Escape(key)}=("(?:[^"\\]|\\.)*")""");
        Assert.True(match.Success, $"Missing '{key}' field in cleanup diagnostic.");
        return JsonSerializer.Deserialize<string>(match.Groups[1].Value)!;
    }

    private static async ValueTask ThrowKnownAsync(Exception exception)
    {
        await Task.Yield();
        ThrowKnown(exception);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowKnown(Exception exception) => throw exception;

    private sealed class TeardownWriter(Action onTeardown) : StringWriter
    {
        public override void WriteLine(string? value)
        {
            if (value?.StartsWith("LAUNCH_LOCK_SUMMARY ", StringComparison.Ordinal) == true)
            {
                onTeardown();
            }

            base.WriteLine(value);
        }
    }

    private sealed class FailingWriter : StringWriter
    {
        public bool WriteAttempted { get; private set; }

        public override void WriteLine(string? value)
        {
            WriteAttempted = true;
            throw new IOException("stderr unavailable");
        }
    }
}
