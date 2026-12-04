using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Each case owns its database and clock. Console capture uses the CLI test collection.
[Collection(CliTestCollections.ConsoleSerialized)]
public sealed class CliAttentionJsonCompactListingTests : CliTaskQueryTestSupport
{
    private static readonly DateTimeOffset Now = new(2026, 10, 6, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    public async Task BareAndList_CountOmittedRowsAndPreserveActionableOutput(
        bool sqlite, bool withCompletedGateEvidence, bool withFollowUps)
    {
        using var fixture = new Fixture();
        var active = fixture.AddGoal(1, GoalStatus.Active, gateCount: 1);
        var activeWait = fixture.Kernel.RequestHumanInputDeduplicated(active, null, "Choose a result").Request;
        for (var index = 2; index <= 5; index++)
        {
            // The final goal can contribute gate evidence without being selected by a wait.
            fixture.AddGoal(index, GoalStatus.Completed, gateCount: withCompletedGateEvidence ? 2 : 0,
                withFollowUp: withFollowUps && index < 5);
        }

        var queries = await fixture.OpenQueriesAsync(sqlite);
        Assert.Equal(sqlite, await queries.ReadAttentionProjectionAsync() is not null);
        var clock = new FixedClock();
        var context = await AttentionJsonReadContext.ReadAsync(queries, fixture.Workspace, Now);
        var bypass = CliAttentionJsonQueryCommand.RenderList(context, clock,
            UnlinkedGoalAttentionView.Rows(context.GoalFacts, fixture.Workspace.PortfolioStorePath), [], compact: false);
        using var bypassDocument = JsonDocument.Parse(bypass);
        var bypassPayload = bypassDocument.RootElement.GetProperty("payload");
        var expectedGateCount = withCompletedGateEvidence ? 8 : 0;
        var expectedFollowUpCount = withFollowUps ? 3 : 0;
        Assert.Equal(1 + expectedGateCount, bypassPayload.GetProperty("gateEvidence").GetArrayLength());
        Assert.Equal(1 + expectedFollowUpCount, bypassPayload.GetProperty("waits").GetArrayLength());
        Assert.Equal(expectedFollowUpCount, FollowUpCount(bypassPayload));
        Assert.False(bypassPayload.TryGetProperty("omitted", out _));

        foreach (var args in new[] { new[] { "attention", "--json" }, new[] { "attention", "list", "--json" } })
        {
            Assert.True(CliAttentionJsonQueryCommand.IsAttentionJsonCommand(args));
            var output = CaptureConsole(() => CliAttentionJsonQueryCommand.Execute(args, queries, fixture.Workspace, clock));
            using var document = JsonDocument.Parse(output);
            var payload = document.RootElement.GetProperty("payload");
            Assert.Equal(active.Value, Assert.Single(payload.GetProperty("gateEvidence").EnumerateArray())
                .GetProperty("goalId").GetString());
            Assert.Equal(activeWait.Id.Value, Assert.Single(payload.GetProperty("waits").EnumerateArray())
                .GetProperty("id").GetString());
            Assert.False(payload.TryGetProperty("postLandingFollowUps", out _));

            if (expectedGateCount == 0 && expectedFollowUpCount == 0)
            {
                Assert.False(payload.TryGetProperty("omitted", out _));
                Assert.Equal(Encoding.UTF8.GetBytes(bypass + Environment.NewLine), Encoding.UTF8.GetBytes(output));
                continue;
            }

            var omitted = payload.GetProperty("omitted");
            var omittedGateCount = omitted.GetProperty("gateEvidence").GetInt32();
            var omittedFollowUpCount = omitted.GetProperty("postLandingFollowUps").GetInt32();
            Assert.Equal(expectedGateCount, omittedGateCount);
            Assert.Equal(expectedFollowUpCount, omittedFollowUpCount);
            Assert.Equal(bypassPayload.GetProperty("gateEvidence").GetArrayLength(),
                payload.GetProperty("gateEvidence").GetArrayLength() + omittedGateCount);
            Assert.Equal(FollowUpCount(bypassPayload), FollowUpCount(payload) + omittedFollowUpCount);
            Assert.True(Encoding.UTF8.GetByteCount(output) < Encoding.UTF8.GetByteCount(bypass + Environment.NewLine));
        }
    }

    private static int FollowUpCount(JsonElement payload) =>
        payload.TryGetProperty("postLandingFollowUps", out var followUps) ? followUps.GetArrayLength() : 0;

    private sealed class FixedClock : TimeProvider, IClock
    {
        public DateTimeOffset UtcNow => Now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = CreateTempDirectory();
        public AgentOrchestratorKernel Kernel { get; } = new(new FixedClock());
        public OrchestratorWorkspace Workspace { get; }

        public Fixture() => Workspace = OrchestratorWorkspace.ForDirectory(_root);

        public GoalId AddGoal(int index, GoalStatus status, int gateCount, bool withFollowUp = false)
        {
            var goal = Kernel.CreateGoal(new GoalId($"{index:x8}aaaaaaaaaaaaaaaaaaaaaaaa"), $"Goal {index}");
            Kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
            if (withFollowUp)
            {
                const string question = "Confirm the landed result";
                var evidence = new PlannerEvidencePayload(0, "follow-up", PostLandingOperatorCheck.Availability,
                    "operator", question, "The result is visible after landing", null, null, null);
                Kernel.RequestHumanInputDeduplicated(goal.Id, null, question,
                    kind: HumanWaitKind.ProspectiveAcceptanceEvidence, evidenceOwner: "operator", plannerEvidence: evidence);
            }

            Kernel.ReplaceGoalWithSnapshot(Kernel.ExportGoalSnapshot(goal.Id) with
            {
                Status = status,
                GateTestObligations = Enumerable.Range(0, gateCount).Select(number =>
                    new GateTestObligation($"gate-{number}", goal.AuthoritativeBrief.Version, ["RequiredTests"], null,
                        "Acceptance evidence", Now)).ToArray()
            });
            return goal.Id;
        }

        public async Task<IOrchestratorStateQueries> OpenQueriesAsync(bool sqlite)
        {
            if (!sqlite)
                return new ProbeStateRepository(Kernel);

            StateDbMigrations.EnsureUpToDate(Workspace.SqliteStatePath);
            await new SqliteOrchestratorStateRepository(Workspace.SqliteStatePath).SaveAsync(Kernel);
            return SqliteOrchestratorStateRepository.OpenReadOnly(Workspace.SqliteStatePath);
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
