using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

public sealed class CliPlannerEvidenceQueryCommandTests : CliTaskQueryTestSupport, IDisposable
{
    private const string Prefix = "PLANNER_EVIDENCE_REQUEST: ";
    private readonly string _root = CreateTempDirectory();

    [Fact]
    public void EmitsStoredPayloadsInStableOrdinalOrderAndRoundTripsWithoutProvenance()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(_root);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Goal with Planner evidence");
        kernel.ReviseGoalBrief(goal.Id, "Goal with a newer brief");
        var store = Parse($$"""
            {{Prefix}}{"criterion_index":2,"evidence_key":"stored-check","availability":"retrievable","needed":"Stored receipt","reason":"Needed for planning","store_ref":"attention:abc#wait-1"}
            """);
        var historical = Parse($$"""
            {{Prefix}}{"criterion_index":1,"evidence_key":"A-check","availability":"post-implementation","needed":"Historical focused run","reason":"Needs a candidate","tests":["SuiteA","SuiteB"],"repository":"engine","owner":"acceptance-gate"}
            """);
        var current = historical with { Needed = "Current focused run" };
        var laterKey = historical with { EvidenceKey = "a-check", Needed = "Different evidence key" };
        var repository = CreateRepository(kernel,
            Obligation(goal, store, 2),
            Obligation(goal, laterKey, 2),
            Obligation(goal, historical, 1),
            Obligation(goal, current, 2),
            new("untyped", 2, [], null, "Untyped obligation", DateTimeOffset.UnixEpoch));

        var output = ExecuteReadOnly(repository, workspace, "planner-evidence", goal.Id.Value[..8]);
        var lines = output.TrimEnd('\r', '\n').Split(Environment.NewLine);
        PlannerEvidencePayload[] expected = [historical, current, laterKey, store];
        Assert.Equal(expected.Length, lines.Length);
        for (var i = 0; i < lines.Length; i++)
        {
            Assert.StartsWith(Prefix, lines[i]);
            Assert.True(expected[i].SemanticallyEquals(Parse(lines[i])));
            using var json = JsonDocument.Parse(lines[i][Prefix.Length..]);
            foreach (var field in new[] { "goal_id", "task_id", "brief_version", "BriefVersion" })
                Assert.False(json.RootElement.TryGetProperty(field, out _));
        }
    }

    [Fact]
    public async Task ResolvesCompactIdsToStoredObligationsAndRequests()
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Resolve compact Planner evidence references");
        var oldVersion = goal.AuthoritativeBrief.Version;
        var oldPayload = Parse($$"""
            {{Prefix}}{"criterion_index":1,"evidence_key":"old-request","availability":"retrievable","needed":"Previous receipt","reason":"Previous brief","store_ref":"attention:abc#old"}
            """);
        var historical = Request(oldPayload, oldVersion);
        kernel.SubmitHumanInput(historical.Id, "Previous answer");
        kernel.ReviseGoalBrief(goal.Id, "Resolve evidence references for the new candidate");
        var version = goal.AuthoritativeBrief.Version;
        var pending = Request(Parse($$"""
            {{Prefix}}{"criterion_index":1,"evidence_key":"pending-request","availability":"retrievable","needed":"Current receipt","reason":"Current brief","store_ref":"attention:abc#current"}
            """), version);
        var obligation = Obligation(goal, Parse($$"""
            {{Prefix}}{"criterion_index":2,"evidence_key":"candidate-check","availability":"post-implementation","needed":"Current run","reason":"Needs a candidate","tests":["CandidateTests"],"owner":"acceptance-gate"}
            """), version);
        var snapshot = kernel.ExportSnapshot();
        var seeded = AgentOrchestratorKernel.FromSnapshot(snapshot with
        {
            Goals = [snapshot.Goals.Single() with { GateTestObligations = [obligation] }]
        });
        var workspace = OrchestratorWorkspace.ForDirectory(_root);
        StateDbMigrations.EnsureUpToDate(workspace.SqliteStatePath);
        var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
        await repository.SaveAsync(seeded);

        var output = ExecuteReadOnly(repository, workspace, "planner-evidence", goal.Id.Value[..8]);
        var lines = output.TrimEnd('\r', '\n').Split(Environment.NewLine);
        var developer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);
        var compact = seeded.BuildTaskBrief(goal.Id, developer.Id).Content.ReplaceLineEndings("\n").Split('\n');
        var compactIds = compact.Where(line => line.StartsWith("- request criterion=", StringComparison.Ordinal) ||
                line.StartsWith("- obligation criterion=", StringComparison.Ordinal) ||
                line.StartsWith("- historical criterion=", StringComparison.Ordinal))
            .Select(line => Assert.Single(line.Split("; "), field => field.StartsWith("id=", StringComparison.Ordinal))[3..])
            .ToArray();
        var expected = new[]
        {
            (Identity: historical.PlannerIdentity!, Payload: historical.PlannerEvidence!, Kind: "request"),
            (Identity: pending.PlannerIdentity!, Payload: pending.PlannerEvidence!, Kind: "request"),
            (Identity: obligation.PlannerIdentity!, Payload: obligation.PlannerEvidence!, Kind: "obligation")
        };

        Assert.Equal(expected.Length, compactIds.Length);
        Assert.Equal(expected.Length, lines.Length);
        for (var i = 0; i < lines.Length; i++)
        {
            Assert.StartsWith(Prefix, lines[i]);
            using var json = JsonDocument.Parse(lines[i][Prefix.Length..]);
            var stableId = json.RootElement.GetProperty("stable_id").GetString();
            Assert.Equal(expected[i].Identity.StableId, stableId);
            Assert.Single(compactIds, id => id == stableId);
            Assert.Equal(expected[i].Kind, json.RootElement.GetProperty("record").GetString());
            Assert.True(expected[i].Payload.SemanticallyEquals(Parse(lines[i])));
        }

        HumanInputRequest Request(PlannerEvidencePayload payload, int briefVersion)
        {
            var taskId = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Planner).Id;
            var identity = new PlannerEvidenceIdentity(goal.Id.Value, taskId.Value, briefVersion, payload.CriterionIndex, payload.EvidenceKey);
            return kernel.RequestHumanInputDeduplicated(goal.Id, null, payload.Needed, HumanWaitKind.PlannerPrerequisiteEvidence,
                plannerIdentity: identity, plannerEvidence: payload).Request;
        }
    }

    [Fact]
    public void PrintsExactlyOneNoneLineWhenNoPayloadIsStored()
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Goal without Planner evidence");
        var repository = CreateRepository(kernel,
            new GateTestObligation("untyped", 1, [], null, "Untyped obligation", DateTimeOffset.UnixEpoch));
        var output = ExecuteReadOnly(repository, OrchestratorWorkspace.ForDirectory(_root),
            "planner-evidence", goal.Id.Value[..8]);
        Assert.Equal($"Planner evidence: none.{Environment.NewLine}", output);
    }

    private static PlannerEvidencePayload Parse(string line)
    {
        var parsed = AgentOutputDirectives.ParseHumanInputRequest(line, AgentRole.Planner);
        Assert.False(parsed.IsMalformed, parsed.Diagnostic);
        return Assert.IsType<PlannerEvidencePayload>(parsed.Directive?.PlannerEvidence);
    }

    private static GateTestObligation Obligation(Goal goal, PlannerEvidencePayload payload, int briefVersion)
    {
        var taskId = goal.Tasks[0].Id.Value;
        var identity = new PlannerEvidenceIdentity(goal.Id.Value, taskId, briefVersion, payload.CriterionIndex, payload.EvidenceKey);
        return new(identity.StableId, briefVersion, payload.Selectors ?? [], taskId,
            "Stored Planner evidence", DateTimeOffset.UnixEpoch, identity, payload, payload.Repository);
    }

    private static ProbeStateRepository CreateRepository(
        AgentOrchestratorKernel kernel, params GateTestObligation[] obligations)
    {
        var snapshot = kernel.ExportSnapshot();
        var goal = snapshot.Goals.Single() with { GateTestObligations = obligations };
        return new ProbeStateRepository(AgentOrchestratorKernel.FromSnapshot(snapshot with { Goals = [goal] }));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
