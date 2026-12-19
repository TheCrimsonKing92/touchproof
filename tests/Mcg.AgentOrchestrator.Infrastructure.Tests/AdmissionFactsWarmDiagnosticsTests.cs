using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Xunit.Sdk;

// Parallel-safe: isolated repositories, injected clocks, and worker completion or entry signals.
public sealed class AdmissionFactsWarmDiagnosticsTests(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    private static readonly DateTimeOffset InitialTime = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan ReadinessDeadline = TimeSpan.FromSeconds(60);

    [Fact]
    public void Warm_SucceedsWhenFirstWorkerCompletesBeforeGoalInputIsDerived()
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = CreateVerifiedSimpleGoal(kernel, "Retry admission facts");
        using var fixture = new AdditiveConflictGitFixture(goalId: goal.Id);
        var now = InitialTime;
        var batches = 0;
        var reader = new AdmissionFactsTickReader(fixture.Repository, "main",
            (inputs, _) => Interlocked.Increment(ref batches) == 1 ? [] : inputs.Select(AdmissionFactsTestData.Fact).ToArray(),
            () => now);
        var driver = MakeDriver();
        driver.AdmissionFacts.Reader = reader;
        driver.BeginAdmissionFacts([goal], kernel);

        var derivation = reader.Derivation;
        var firstWorker = derivation.Completion;
        AdmissionFactsTestData.Wait(firstWorker, "The first derivation did not finish without facts.");
        var input = Assert.IsType<AdmissionFactsInputs>(reader.Inputs(goal.Id));
        var retryAt = InitialTime.AddSeconds(30);
        Assert.True(firstWorker.IsCompletedSuccessfully);
        Assert.Null(derivation.Read(input));
        Assert.Equal(retryAt, derivation.ReadDiagnosticSnapshot(input).RetryAt);

        var polls = 0;
        AdmissionFactsTestData.Warm(driver, kernel, elapsed: () =>
        {
            polls++;
            if (polls == 2) now = retryAt;
            if (polls == 3) AdmissionFactsTestData.Wait(derivation.Completion, "The retry worker did not finish.");
            return polls <= 3 ? TimeSpan.Zero : ReadinessDeadline;
        });

        Assert.NotSame(firstWorker, derivation.Completion);
        Assert.Equal(input, Assert.IsType<AdmissionFacts>(derivation.Read(input)).Inputs);
        Assert.Equal(2, batches);
    }

    [Fact]
    public void Warm_TimeoutNamesStoredFactsUnderDifferentInputs()
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = CreateVerifiedSimpleGoal(kernel, "Report stale admission facts");
        using var fixture = new AdditiveConflictGitFixture(goalId: goal.Id);
        var reader = new AdmissionFactsTickReader(fixture.Repository, "main",
            (inputs, _) => inputs.Where(input => input.Main == fixture.MainHead).Select(AdmissionFactsTestData.Fact).ToArray(),
            () => InitialTime);
        var driver = MakeDriver();
        driver.AdmissionFacts.Reader = reader;
        driver.BeginAdmissionFacts([goal], kernel);

        var derivation = reader.Derivation;
        AdmissionFactsTestData.Wait(derivation.Completion, "The original facts did not finish.");
        var stored = Assert.IsType<AdmissionFactsInputs>(reader.Inputs(goal.Id));
        Assert.Equal(stored, Assert.IsType<AdmissionFacts>(derivation.Read(stored)).Inputs);
        Assert.Single(reader.DrainReports());
        AdditiveConflictGitFixture.Git(fixture.Repository, "commit", "--allow-empty", "-m", "Advance main");
        var newMain = AdditiveConflictGitFixture.Git(fixture.Repository, "rev-parse", "main").Trim();
        Assert.NotEqual(stored.Main, newMain);

        var polls = 0;
        var failure = Assert.Throws<FailException>(() => AdmissionFactsTestData.Warm(driver, kernel, elapsed: () =>
        {
            AdmissionFactsTestData.Wait(derivation.Completion, "The new-main batch did not finish.");
            return ++polls == 1 ? TimeSpan.Zero : ReadinessDeadline;
        }));

        var requested = Assert.IsType<AdmissionFactsInputs>(reader.Inputs(goal.Id));
        Assert.Equal(newMain, requested.Main);
        Assert.Null(derivation.Read(requested));
        Assert.Equal(stored, Assert.IsType<AdmissionFacts>(derivation.Read(stored)).Inputs);
        Assert.Contains($"goal={goal.Id}", failure.Message);
        Assert.Contains($"requested={requested.Identity}", failure.Message);
        Assert.Contains($"stored={stored.Identity}", failure.Message);
        Assert.Contains("stored_inputs_differ=True", failure.Message);
        Assert.Contains($"retry_at={InitialTime.AddSeconds(30):O}", failure.Message);
        Assert.Contains("batch_reports=1 (observed)", failure.Message);
        Assert.Contains("reports=ADMISSION_FACTS_BATCH candidates=1", failure.Message);
    }

    [Fact]
    public void Warm_TimeoutNamesInputThatNoBatchEverCovered()
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = CreateVerifiedSimpleGoal(kernel, "Report queued admission facts");
        using var fixture = new AdditiveConflictGitFixture(goalId: goal.Id);
        var blocker = AdmissionFactsTestData.Input(GoalId.New());
        var entered = new TaskCompletionSource<IReadOnlyList<AdmissionFactsInputs>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new AdmissionFactsTickReader(fixture.Repository, "main", (inputs, token) =>
        {
            entered.TrySetResult(inputs);
            token.WaitHandle.WaitOne();
            return [];
        }, () => InitialTime);
        var driver = MakeDriver();
        driver.AdmissionFacts.Reader = reader;
        var derivation = reader.Derivation;
        derivation.Request(blocker);
        derivation.Start();
        try
        {
            AdmissionFactsTestData.Wait(entered.Task, "The unrelated batch did not enter derivation.");
            Assert.Equal(blocker, Assert.Single(entered.Task.GetAwaiter().GetResult()));
            var polls = 0;
            var failure = Assert.Throws<FailException>(() => AdmissionFactsTestData.Warm(driver, kernel,
                elapsed: () => ++polls == 1 ? TimeSpan.Zero : ReadinessDeadline));

            var requested = Assert.IsType<AdmissionFactsInputs>(reader.Inputs(goal.Id));
            Assert.Null(derivation.Read(requested));
            Assert.Contains($"goal={goal.Id}", failure.Message);
            Assert.Contains($"requested={requested.Identity}", failure.Message);
            Assert.Contains("ever_pending=True; pending_now=True; retry_at=due", failure.Message);
            Assert.Contains("stored=none", failure.Message);
            Assert.Contains("batch_reports=0 (observed); reports=none", failure.Message);
        }
        finally
        {
            driver.AdmissionFacts.Stop();
            AdmissionFactsTestData.Wait(derivation.Completion, "The unrelated batch did not stop.");
        }
    }
}
