using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Private roots, injected clocks and AsyncLocal console capture isolate each case.
[Collection(CliTestCollections.ConsoleSerialized)]
public sealed class CliAttentionShowAgentReadEnvelopeContractTests : CliTaskQueryTestSupport
{
    [Fact]
    public async Task SeededForms_PinOrderedContractAndFullValues()
    {
        var root = CreateTempDirectory();
        try
        {
            var seed = await SeedAsync(root);
            foreach (var args in Forms())
            {
                using var json = JsonDocument.Parse(Run(args, seed.Workspace, seed.Kernel));
                var payload = AssertEnvelope(json.RootElement, includeDecisions: args.Length == 3, includeGoalCards: args.Length != 3);
                Assert.Equal(args.Length == 3 ? null : seed.First.Id.Value,
                    payload.GetProperty("goalId").GetString());
                var wait = Assert.Single(payload.GetProperty("waits").EnumerateArray());
                Assert.Equal(new[] { "id", "goalId", "taskId", "kind", "question", "plannerIdentity", "plannerEvidence", "owner", "availability", "nextAction", "requestedAt",
                    "isAutoDefaultable", "isDismissible", "isAnswerRequired", "isGateOwned", "isExternallyBlocked", "resumeCommand" },
                    wait.EnumerateObject().Select(property => property.Name));
                Assert.Equal(seed.Wait.Id.Value, wait.GetProperty("id").GetString());
                Assert.Equal(seed.First.Id.Value, wait.GetProperty("goalId").GetString());
                Assert.Equal(JsonValueKind.Null, wait.GetProperty("taskId").ValueKind);
                Assert.Equal("SpecClarification", wait.GetProperty("kind").GetString());
                Assert.Equal("Literal question", wait.GetProperty("question").GetString());
                Assert.Equal("2100-01-01T00:00:00.0000000Z", wait.GetProperty("requestedAt").GetString());
                Assert.True(wait.GetProperty("isAutoDefaultable").GetBoolean());
                Assert.False(wait.GetProperty("isDismissible").GetBoolean());
                Assert.True(wait.GetProperty("isAnswerRequired").GetBoolean());
                Assert.False(wait.GetProperty("isGateOwned").GetBoolean());
                Assert.False(wait.GetProperty("isExternallyBlocked").GetBoolean());
                Assert.Equal(seed.Wait.ResumeCommand, wait.GetProperty("resumeCommand").GetString());
                var rows = payload.GetProperty("items").EnumerateArray().ToArray();
                var expectedItems = (await seed.Store.GetAttentionQueueAsync())
                    .Where(item => args.Length == 3 || item.GoalId == seed.First.Id.Value).ToArray();
                Assert.Equal(expectedItems.Select(item => item.Id), rows.Select(item => item.GetProperty("id").GetString()));
                Assert.Equal(args.Length == 3 ? 4 : 2, rows.Length);
                foreach (var item in expectedItems)
                {
                    var row = Assert.Single(rows, candidate => candidate.GetProperty("id").GetString() == item.Id);
                    Assert.Equal(new[] { "id", "clarificationId", "type", "goalId", "status", "subject", "body",
                        "correlationKey", "raisedAt" }, row.EnumerateObject().Select(property => property.Name));
                    Assert.Equal(item.Type.ToString(), row.GetProperty("type").GetString());
                    Assert.Equal(item.GoalId, row.GetProperty("goalId").GetString());
                    Assert.Equal("Raised", row.GetProperty("status").GetString());
                    Assert.Equal(item.Subject, row.GetProperty("subject").GetString());
                    Assert.Equal(item.Body, row.GetProperty("body").GetString());
                    Assert.Equal(item.CorrelationKey, row.GetProperty("correlationKey").GetString());
                    Assert.Equal(item.RaisedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                        row.GetProperty("raisedAt").GetString());
                    if (item.Id == seed.Clarification.Id)
                        Assert.Equal("choose-path", row.GetProperty("clarificationId").GetString());
                    else
                        Assert.Equal(JsonValueKind.Null, row.GetProperty("clarificationId").ValueKind);
                }
                if (args.Length == 3)
                    Assert.Equal(JsonValueKind.Null, payload.GetProperty("goalId").ValueKind);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ScopedForms_SelectOnlyTheirGoalAndHaveIdenticalPayloads()
    {
        var root = CreateTempDirectory();
        try
        {
            var seed = await SeedAsync(root);
            var secondWait = seed.Kernel.RequestHumanInput(seed.Second.Id, null, "Other goal question");
            using var global = JsonDocument.Parse(Run(Forms()[0], seed.Workspace, seed.Kernel));
            using var scoped = JsonDocument.Parse(Run(Forms()[1], seed.Workspace, seed.Kernel));
            using var flagged = JsonDocument.Parse(Run(Forms()[2], seed.Workspace, seed.Kernel));
            var all = AssertEnvelope(global.RootElement, includeDecisions: true);
            var first = AssertEnvelope(scoped.RootElement, includeGoalCards: true);
            Assert.Equal(first.GetRawText(), AssertEnvelope(flagged.RootElement, includeGoalCards: true).GetRawText());
            Assert.Equal(seed.First.Id.Value, first.GetProperty("goalId").GetString());
            Assert.Equal(seed.Wait.Id.Value, Assert.Single(first.GetProperty("waits").EnumerateArray())
                .GetProperty("id").GetString());
            Assert.Equal(2, first.GetProperty("items").GetArrayLength());
            Assert.All(first.GetProperty("items").EnumerateArray(), item =>
                Assert.Equal(seed.First.Id.Value, item.GetProperty("goalId").GetString()));
            Assert.Equal(JsonValueKind.Null, all.GetProperty("goalId").ValueKind);
            Assert.Equal(new[] { seed.Wait.Id.Value, secondWait.Id.Value },
                all.GetProperty("waits").EnumerateArray().Select(wait => wait.GetProperty("id").GetString()));
            Assert.Equal(4, all.GetProperty("items").GetArrayLength());
            Assert.Contains(all.GetProperty("items").EnumerateArray(), item =>
                item.GetProperty("goalId").GetString() == seed.Second.Id.Value);
            Assert.Contains(all.GetProperty("items").EnumerateArray(), item =>
                item.GetProperty("goalId").ValueKind == JsonValueKind.Null);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClarificationId_UsesHumanIdentityIncludingResolvedPeers(bool collision)
    {
        var root = CreateTempDirectory();
        try
        {
            var seed = await SeedAsync(root, collision);
            var expectedId = collision ? seed.Clarification.CorrelationKey! : "choose-path";
            var human = Run(["attention", "show", "abc10000"], seed.Workspace, seed.Kernel);
            var humanLine = Assert.Single(human.Split("\r\n"), line => line.EndsWith("] Choose path", StringComparison.Ordinal));
            Assert.Equal(expectedId, humanLine[1..humanLine.IndexOf(']')]);
            foreach (var args in Forms())
            {
                using var json = JsonDocument.Parse(Run(args, seed.Workspace, seed.Kernel));
                var items = AssertEnvelope(json.RootElement, includeDecisions: args.Length == 3, includeGoalCards: args.Length != 3)
                    .GetProperty("items").EnumerateArray();
                var clarification = Assert.Single(items, item => item.GetProperty("id").GetString() == seed.Clarification.Id);
                Assert.Equal(expectedId, clarification.GetProperty("clarificationId").GetString());
                Assert.Equal(JsonValueKind.Null, Assert.Single(items, item => item.GetProperty("id").GetString() == seed.Decision.Id)
                    .GetProperty("clarificationId").ValueKind);
                if (collision)
                {
                    Assert.Contains(await seed.Store.ListAsync(), item => item.Status == CollaborationItemStatus.Resolved);
                    Assert.DoesNotContain(items, item => item.GetProperty("status").GetString() == "Resolved");
                }
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("attention", "show", "--json")]
    [InlineData("attention", "show", "abc10000", "--json")]
    [InlineData("attention", "show", "--goal", "abc10000", "--json")]
    public void EmptyGoal_KeepsBothArrays(params string[] args)
    {
        var root = CreateTempDirectory();
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            var kernel = new AgentOrchestratorKernel();
            var goal = kernel.CreateGoal(new GoalId("abc10000aaaaaaaaaaaaaaaaaaaaaaaa"), "Empty goal");
            using var json = JsonDocument.Parse(Run(args, workspace, kernel));
            var payload = AssertEnvelope(json.RootElement, includeDecisions: args.Length == 3, includeGoalCards: args.Length != 3);
            Assert.Equal(args.Length == 3 ? null : goal.Id.Value, payload.GetProperty("goalId").GetString());
            Assert.Equal(JsonValueKind.Array, payload.GetProperty("waits").ValueKind);
            Assert.Equal(JsonValueKind.Array, payload.GetProperty("items").ValueKind);
            Assert.Empty(payload.GetProperty("waits").EnumerateArray());
            Assert.Empty(payload.GetProperty("items").EnumerateArray());
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void View_UsesEnvelopeClockAndFullTaskId()
    {
        var wait = new HumanInputRequest(new HumanInputRequestId("wait1000aaaaaaaaaaaaaaaaaaaaaaaa"),
            new GoalId("goal1000aaaaaaaaaaaaaaaaaaaaaaaa"), new TaskId("task1000aaaaaaaaaaaaaaaaaaaaaaaa"),
            "Task question", new DateTimeOffset(2026, 10, 6, 2, 0, 0, TimeSpan.FromHours(2)));
        using var json = JsonDocument.Parse(AttentionShowAgentReadView.Render(wait.GoalId.Value, [wait], [],
            _ => null, new FixedTimeProvider()));
        var payload = AssertEnvelope(json.RootElement);
        Assert.Equal("2026-10-06T00:00:00.0000000Z", json.RootElement.GetProperty("generatedAt").GetString());
        var row = Assert.Single(payload.GetProperty("waits").EnumerateArray());
        Assert.Equal(wait.TaskId!.Value, row.GetProperty("taskId").GetString());
        Assert.Equal("2026-10-06T00:00:00.0000000Z", row.GetProperty("requestedAt").GetString());
    }

    [Fact]
    public void UnscopedShow_KeepsGateEvidenceOnlyForGoalsNamedByWaitOrItem()
    {
        var time = new FixedTimeProvider();
        var (goals, wait, item) = GateEvidenceFixture(time);
        using var json = JsonDocument.Parse(AttentionShowAgentReadView.Render(null, [wait], [item],
            _ => null, time, goals));
        var payload = json.RootElement.GetProperty("payload");
        Assert.Equal(new[] { (item.GoalId!, "ItemGate"), (wait.GoalId.Value, "WaitGateB"),
            (wait.GoalId.Value, "WaitGateA") }, GateEvidenceRows(payload));
        var omitted = payload.GetProperty("omitted");
        Assert.Equal(new[] { "gateEvidence", "postLandingFollowUps" },
            omitted.EnumerateObject().Select(property => property.Name));
        Assert.Equal(4, omitted.GetProperty("gateEvidence").GetInt32());
        Assert.Equal(0, omitted.GetProperty("postLandingFollowUps").GetInt32());
    }

    [Fact]
    public void GoalScopedShow_KeepsAllGateEvidenceForUnnamedGoal()
    {
        var time = new FixedTimeProvider();
        var (goals, wait, item) = GateEvidenceFixture(time);
        var unnamedGoal = goals[0].Id.Value;
        using var scoped = JsonDocument.Parse(AttentionShowAgentReadView.Render(unnamedGoal, [], [],
            _ => null, time, goals));
        var payload = AssertEnvelope(scoped.RootElement, includeGoalCards: true);
        Assert.Equal(new[] { (unnamedGoal, "UnnamedGateB"), (unnamedGoal, "UnnamedGateA") },
            GateEvidenceRows(payload));

        using var unscoped = JsonDocument.Parse(AttentionShowAgentReadView.Render(null, [wait], [item],
            _ => null, time, goals));
        Assert.DoesNotContain(GateEvidenceRows(unscoped.RootElement.GetProperty("payload")),
            row => row.GoalId == unnamedGoal);
    }

    [Fact]
    public void UnscopedShow_AllGateGoalsNamed_KeepsFieldSetWithoutOmitted()
    {
        var time = new FixedTimeProvider();
        var (goals, wait, item) = GateEvidenceFixture(time, allNamed: true);
        var holdGoal = goals[0].Id.Value;
        using var json = JsonDocument.Parse(AttentionShowAgentReadView.Render(null, [wait], [item],
            _ => null, time, goals));
        var payload = AssertEnvelope(json.RootElement);
        var hold = Assert.Single(payload.GetProperty("ownerQuestionHolds").EnumerateArray());
        Assert.Equal(holdGoal, hold.GetProperty("goalId").GetString());
        Assert.Equal(new[] { (holdGoal, "HoldGate"), (item.GoalId!, "ItemGate"),
            (wait.GoalId.Value, "WaitGateB"), (wait.GoalId.Value, "WaitGateA") }, GateEvidenceRows(payload));

        using var withoutWait = JsonDocument.Parse(AttentionShowAgentReadView.Render(null, [], [item],
            _ => null, time, goals));
        Assert.Equal(2, withoutWait.RootElement.GetProperty("payload").GetProperty("omitted")
            .GetProperty("gateEvidence").GetInt32());
    }

    [Fact]
    public void GateOwnedProspectiveWaits_RenderGateOwnedNotAnswerRequired()
    {
        var goalId = new GoalId("d240dc0faaaaaaaaaaaaaaaaaaaaaaaa");
        var time = new FixedTimeProvider();
        const string gateOwner = "acceptance-gate";
        string[] selectors = [nameof(CliAttentionShowAgentReadEnvelopeContractTests)];
        var gateWaits = Enumerable.Range(1, 4).Select(index =>
        {
            var question = $"Verify acceptance criterion {index}.";
            return new HumanInputRequest(new HumanInputRequestId($"gate-wait-{index}"),
                goalId, null, question, time.GetUtcNow(),
                kind: HumanWaitKind.ProspectiveAcceptanceEvidence, isAnswerRequired: true,
                evidenceOwner: gateOwner, testNames: selectors,
                plannerEvidence: new PlannerEvidencePayload(index, $"criterion-{index}", "post-implementation",
                    gateOwner, question, "Candidate needs acceptance evidence.", null, null, selectors));
        }).ToArray();
        var operatorWait = new HumanInputRequest(new HumanInputRequestId("operator-wait"),
            goalId, null, "Confirm the operator observation.", time.GetUtcNow(),
            kind: HumanWaitKind.ProspectiveAcceptanceEvidence, isAnswerRequired: true, evidenceOwner: "operator");

        using var json = JsonDocument.Parse(AttentionShowAgentReadView.Render(goalId.Value,
            [.. gateWaits, operatorWait], [], _ => null, time));
        var rows = AssertEnvelope(json.RootElement).GetProperty("waits").EnumerateArray().ToArray();
        Assert.Equal(5, rows.Length);
        foreach (var wait in gateWaits)
        {
            var row = Assert.Single(rows, candidate => candidate.GetProperty("id").GetString() == wait.Id.Value);
            Assert.Equal(gateOwner, row.GetProperty("owner").GetString());
            Assert.False(row.GetProperty("isAnswerRequired").GetBoolean());
            Assert.True(row.GetProperty("isGateOwned").GetBoolean());
        }

        var operatorRow = Assert.Single(rows,
            candidate => candidate.GetProperty("id").GetString() == operatorWait.Id.Value);
        Assert.Equal("operator", operatorRow.GetProperty("owner").GetString());
        Assert.True(operatorRow.GetProperty("isAnswerRequired").GetBoolean());
        Assert.False(operatorRow.GetProperty("isGateOwned").GetBoolean());
    }

    [Fact]
    public void GateOwnedWaitOfOtherKind_KeepsAnswerRequired()
    {
        var time = new FixedTimeProvider();
        var wait = new HumanInputRequest(new HumanInputRequestId("planner-wait"),
            new GoalId("d240dc0faaaaaaaaaaaaaaaaaaaaaaaa"), null, "Confirm the planner prerequisite.", time.GetUtcNow(),
            kind: HumanWaitKind.PlannerPrerequisiteEvidence, isAnswerRequired: true, evidenceOwner: "acceptance-gate");

        using var json = JsonDocument.Parse(AttentionShowAgentReadView.Render(wait.GoalId.Value,
            [wait], [], _ => null, time));
        var row = Assert.Single(AssertEnvelope(json.RootElement).GetProperty("waits").EnumerateArray());
        Assert.Equal(wait.Id.Value, row.GetProperty("id").GetString());
        Assert.Equal("acceptance-gate", row.GetProperty("owner").GetString());
        Assert.True(row.GetProperty("isAnswerRequired").GetBoolean());
        Assert.False(row.GetProperty("isGateOwned").GetBoolean());
    }

    [Fact]
    public async Task HumanShowAndBareJson_KeepLiteralBytes()
    {
        var root = CreateTempDirectory();
        try
        {
            var seed = await SeedAsync(root);
            var waits = "\r\nHuman waits: 1 active wait(s)\r\n" +
                $"  [SpecClarification] {seed.Wait.Id.Value[..8]} goal=abc10000 task=goal age=0s\r\n" +
                "    flags: auto-defaultable=True; dismissible=False; answer-required=True; externally-blocked=False\r\n" +
                "    question: Literal question\r\n" +
                $"    resume: attention answer abc10000 {seed.Wait.Id.Value[..8]} <answer>\r\n\r\n";
            var scoped = waits;
            foreach (var item in (await seed.Store.GetAttentionQueueAsync()).Where(item => item.GoalId == seed.First.Id.Value))
                scoped += item.Id == seed.Clarification.Id
                    ? "[choose-path] Choose path\r\n    Clarification body\r\n"
                    : $"[{seed.Decision.Id[..8]}] (Decision) Goal decision\r\n";
            scoped += "Answer with: attention answer abc10000 <id> <answer> or --text-file <path> (ids are stable; answering one does not renumber the rest); for a ruling that needs a code change add --route developer [--cause <cause>] --evidence <ref>\r\n";
            // Decisions reads persisted state; this fixture has only in-memory goals.
            Assert.False(File.Exists(seed.Workspace.SqliteStatePath));
            var decisions = "Decisions (0):\r\n  none\r\nHidden decisions: 1 (goal-missing=1)\r\n\r\n";
            var crossGoal = Assert.Single(await seed.Store.GetAttentionQueueAsync(), item => item.GoalId is null);
            var crossGoalQueue = "\r\nAttention queue: 1 open reach-up item(s)\r\n" +
                $"  [Decision] {crossGoal.Id[..8]} status=Raised goal=cross-goal\r\n" +
                $"    dismiss: attention dismiss --item {crossGoal.Id}\r\n" +
                "    subject: Cross-goal decision\r\n" +
                "    body: Cross-goal body\r\n" +
                $"    raised: {crossGoal.RaisedAt:u}\r\n\r\n";
            foreach (var (args, expected) in new[]
            {
                (new[] { "attention", "show" }, crossGoalQueue + decisions + waits),
                (new[] { "attention", "show", "abc10000" }, scoped)
            })
            {
                Assert.Equal(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(Run(args, seed.Workspace, seed.Kernel)));
                IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
                var profiles = WorkerProfileCatalog.Default();
                Goal? goal = null;
                var writer = CaptureConsole(() => Assert.False(CliCommandDispatcher.ExecuteCommand(args, seed.Kernel,
                    seed.Workspace, ref agents, new InMemoryModelProviderRegistry([]), ref profiles, ref goal)));
                Assert.Equal(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(writer));
            }
            // Pin the landed payload's literal field names and values, without using either view projection.
            var expectedBarePayload = JsonSerializer.Serialize(new
            {
                waits = new[] { new
                {
                    id = seed.Wait.Id.Value, goalId = seed.First.Id.Value, taskId = (string?)null,
                    kind = "SpecClarification", question = "Literal question",
                    plannerIdentity = (object?)null, plannerEvidence = (object?)null,
                    owner = "operator", availability = (string?)null, nextAction = seed.Wait.ResumeCommand,
                    requestedAt = "2100-01-01T00:00:00.0000000Z",
                    isAutoDefaultable = true, isDismissible = false, isAnswerRequired = true, isGateOwned = false,
                    isExternallyBlocked = false,
                    resumeCommand = seed.Wait.ResumeCommand
                } },
                gateEvidence = Array.Empty<object>(),
                items = (await seed.Store.GetAttentionQueueAsync()).Select(item => new
                {
                    id = item.Id, type = item.Type.ToString(), goalId = item.GoalId, status = "Raised",
                    subject = item.Subject, body = item.Body, correlationKey = item.CorrelationKey,
                    raisedAt = item.RaisedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)
                }).ToArray(),
                providerHolds = Array.Empty<object>(), ownerQuestionHolds = Array.Empty<object>()
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            using var bare = JsonDocument.Parse(Run(["attention", "--json"], seed.Workspace, seed.Kernel));
            Assert.Equal("mcg.attention", bare.RootElement.GetProperty("schema").GetString());
            Assert.Equal(1, bare.RootElement.GetProperty("schemaVersion").GetInt32());
            var expectedListPayload = JsonNode.Parse(expectedBarePayload)!.AsObject();
            expectedListPayload.Add("unlinkedGoals", JsonSerializer.SerializeToNode(new[]
            {
                new { goalId = seed.First.Id.Value, title = "First goal", reason = "no-epic-no-backlog-link" },
                new { goalId = seed.Second.Id.Value, title = "Second goal", reason = "no-epic-no-backlog-link" }
            }));
            Assert.Equal(expectedListPayload.ToJsonString(), bare.RootElement.GetProperty("payload").GetRawText());
            var expectedEnvelope = "{\"schema\":\"mcg.attention\",\"schemaVersion\":1,\"generatedAt\":\"2026-10-06T00:00:00.0000000Z\",\"payload\":" + expectedBarePayload + "}";
            Assert.Equal(expectedEnvelope, AttentionAgentReadView.Render([seed.Wait],
                await seed.Store.GetAttentionQueueAsync(), new FixedTimeProvider()));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false, GoalStatus.Active, 0)]
    [InlineData(true, GoalStatus.Active, 0)]
    [InlineData(false, GoalStatus.Completed, 0)]
    [InlineData(true, GoalStatus.Completed, 0)]
    [InlineData(false, GoalStatus.Failed, 0)]
    [InlineData(true, GoalStatus.Failed, 0)]
    [InlineData(false, GoalStatus.Parked, 0)]
    [InlineData(true, GoalStatus.Parked, 0)]
    [InlineData(true, GoalStatus.Active, -1)]
    public async Task GateOnlyGoal_TextFormsKeepGlobalQueue(
        bool show, GoalStatus status, int briefOffset)
    {
        var root = CreateTempDirectory();
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            var original = new AgentOrchestratorKernel();
            var goal = original.CreateGoal("Gate evidence without an operator wait");
            var snapshot = original.ExportSnapshot();
            var kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
            {
                Goals = [snapshot.Goals.Single() with
                {
                    Status = status,
                    GateTestObligations = [new("gate-only", goal.AuthoritativeBrief.Version + briefOffset,
                        ["RequiredTests"], null, "Acceptance evidence", DateTimeOffset.UnixEpoch)]
                }]
            });
            Assert.Single(kernel.GetGoal(goal.Id).GateTestObligations);
            Assert.Empty(kernel.ExportSnapshot().HumanInputRequests);
            var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
            foreach (var type in new[] { CollaborationItemType.Decision,
                         CollaborationItemType.Clarification, CollaborationItemType.Verify })
                await store.RaiseAsync(type, null, $"Visible {type}", "Required operator action");
            Assert.Equal(3, (await store.GetAttentionQueueAsync()).Count);
            var args = show ? new[] { "attention", "show" } : ["attention"];
            IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
            var profiles = WorkerProfileCatalog.Default();
            Goal? selected = null;
            // Text show deliberately falls back to the writer for any parked goal so it can sweep
            // stale waits. Gate obligations must not change that routing contract.
            var expectsReadOnly = !show || status != GoalStatus.Parked;
            var output = CaptureConsole(() =>
            {
                CliCommandHelp.ThrowIfInvalidFlags(args);
                Assert.Equal(expectsReadOnly, CliReadOnlyCommandRunner.TryExecute(args,
                    new ProbeStateRepository(kernel) { ThrowOnOutbox = true }, workspace,
                    new InMemoryModelProviderRegistry([]), ref agents, ref profiles, ref selected,
                    out var changed));
                Assert.False(changed);
                Assert.Null(selected);
            });
            if (!expectsReadOnly)
                Assert.Empty(output);
            var direct = CaptureConsole(() => Assert.False(CliCommandDispatcher.ExecuteCommand(args, kernel,
                workspace, ref agents, new InMemoryModelProviderRegistry([]), ref profiles, ref selected)));
            foreach (var rendered in expectsReadOnly ? new[] { output, direct } : [direct])
                foreach (var type in new[] { "Decision", "Clarification", "Verify" })
                    Assert.Contains($"Visible {type}", rendered);
        }
        finally { Directory.Delete(root, true); }
    }

    private static (string GoalId, string Selector)[] GateEvidenceRows(JsonElement payload) =>
        payload.GetProperty("gateEvidence").EnumerateArray()
            .Select(row => (row.GetProperty("goalId").GetString()!,
                Assert.Single(row.GetProperty("selectors").EnumerateArray()).GetString()!))
            .ToArray();

    private static (Goal[] Goals, HumanInputRequest Wait, CollaborationItem Item) GateEvidenceFixture(
        TimeProvider time, bool allNamed = false)
    {
        var kernel = new AgentOrchestratorKernel();
        var now = time.GetUtcNow();
        var waitGoal = AddGoal(1, ["WaitGateB", "WaitGateA"]);
        var itemGoal = AddGoal(2, ["ItemGate"]);
        var wait = new HumanInputRequest(new HumanInputRequestId("gate-wait"), waitGoal.Id, null,
            "Review the goal", now);
        var item = new CollaborationItem("gate-item", CollaborationItemType.Decision, itemGoal.Id.Value,
            CollaborationItemStatus.Raised, "Review the goal", "Confirm the result", null, now, null, null);
        if (allNamed)
        {
            var holdGoal = AddGoal(3, ["HoldGate"]);
            kernel.ActivateGoal(holdGoal.Id, AgentCatalog.Default().Agents);
            kernel.ReplaceGoalWithSnapshot(kernel.ExportGoalSnapshot(holdGoal.Id) with
            {
                CurrentHold = new("fixture-hold", "author-owner-question",
                    "author-owner-question item=HumanInput:fixture-wait reason=owner question=Choose? recommendation=Yes", now)
            });
            return ([kernel.GetGoal(holdGoal.Id), itemGoal, waitGoal], wait, item);
        }

        var unnamedGoal = AddGoal(3, ["UnnamedGateB", "UnnamedGateA"], supersededSelector: "OldGate");
        return ([unnamedGoal, itemGoal, AddGoal(4, ["FourthGate"]), waitGoal, AddGoal(5, ["FifthGate"])], wait, item);

        Goal AddGoal(int index, string[] selectors, string? supersededSelector = null)
        {
            var goal = kernel.CreateGoal(new GoalId($"abcdef00{index:x8}aaaaaaaaaaaaaaaa"), $"Gate goal {index}");
            var snapshot = kernel.ExportGoalSnapshot(goal.Id);
            var version = goal.AuthoritativeBrief.Version;
            GateTestObligation? superseded = null;
            if (supersededSelector is not null)
            {
                superseded = Obligation(supersededSelector, version);
                var revisedBrief = new GoalBriefVersion(version + 1, "Revised brief", now);
                snapshot = snapshot with
                {
                    Objective = revisedBrief.Text,
                    BriefVersions = [goal.AuthoritativeBrief with { SupersededByVersion = revisedBrief.Version }, revisedBrief]
                };
                version = revisedBrief.Version;
            }

            var obligations = selectors.Select(selector => Obligation(selector, version)).ToArray();
            kernel.ReplaceGoalWithSnapshot(snapshot with
            {
                GateTestObligations = superseded is null ? obligations : [superseded, .. obligations]
            });
            return kernel.GetGoal(goal.Id);
        }

        GateTestObligation Obligation(string selector, int version) =>
            new(selector, version, [selector], null, "Verify the goal result", now);
    }

    private static JsonElement AssertEnvelope(JsonElement envelope, bool includeDecisions = false, bool includeGoalCards = false)
    {
        Assert.Equal(new[] { "schema", "schemaVersion", "generatedAt", "payload" },
            envelope.EnumerateObject().Select(property => property.Name));
        Assert.Equal("mcg.attention-show", AgentReadEnvelope.AttentionShowSchema);
        Assert.Equal(1, AgentReadEnvelope.AttentionShowSchemaVersion);
        Assert.Equal("mcg.attention-show", envelope.GetProperty("schema").GetString());
        Assert.Equal(JsonValueKind.Number, envelope.GetProperty("schemaVersion").ValueKind);
        Assert.Equal(1, envelope.GetProperty("schemaVersion").GetInt32());
        var timestamp = envelope.GetProperty("generatedAt").GetString()!;
        Assert.Equal(TimeSpan.Zero, DateTimeOffset.ParseExact(timestamp, "O", CultureInfo.InvariantCulture).Offset);
        Assert.EndsWith("Z", timestamp);
        var payload = envelope.GetProperty("payload");
        string[] fields = ["goalId", "waits", "gateEvidence", "items", "ownerQuestionHolds"];
        if (includeDecisions) fields = [.. fields, "decisions", "hiddenByReason"];
        if (includeGoalCards) fields = [.. fields, "goalCards"];
        Assert.Equal(fields, payload.EnumerateObject().Select(property => property.Name));
        return payload;
    }

    private static string[][] Forms() =>
    [
        ["attention", "show", "--json"],
        ["attention", "show", "abc10000", "--json"],
        ["attention", "show", "--goal", "abc10000", "--json"]
    ];

    private static string Run(string[] args, OrchestratorWorkspace workspace, AgentOrchestratorKernel kernel)
    {
        IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
        var profiles = WorkerProfileCatalog.Default();
        Goal? goal = null;
        return CaptureConsole(() =>
        {
            CliCommandHelp.ThrowIfInvalidFlags(args);
            Assert.True(CliReadOnlyCommandRunner.TryExecute(args, new ProbeStateRepository(kernel) { ThrowOnOutbox = true },
                workspace, new InMemoryModelProviderRegistry([]), ref agents, ref profiles, ref goal, out var changed));
            Assert.False(changed);
            Assert.Null(goal);
        });
    }

    private static async Task<Seed> SeedAsync(string root, bool collision = false)
    {
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var kernel = new AgentOrchestratorKernel(new FutureClock());
        var first = kernel.CreateGoal(new GoalId("abc10000aaaaaaaaaaaaaaaaaaaaaaaa"), "First goal");
        var second = kernel.CreateGoal(new GoalId("abc20000bbbbbbbbbbbbbbbbbbbbbbbb"), "Second goal");
        var wait = kernel.RequestHumanInput(first.Id, null, "Literal question", isAutoDefaultable: true,
            isDismissible: false, isAnswerRequired: true, isExternallyBlocked: false);
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var key = $"spec-clarification:{first.Id.Value}:scope-a:" + (collision ? "duplicate-topic" : "choose-path");
        var clarification = await store.RaiseAsync(CollaborationItemType.Clarification, first.Id.Value,
            "Choose path", "Clarification body", key);
        var decision = await store.RaiseAsync(CollaborationItemType.Decision, first.Id.Value, "Goal decision", "Decision body");
        await store.RaiseAsync(CollaborationItemType.Decision, second.Id.Value, "Other decision", "Other body");
        await store.RaiseAsync(CollaborationItemType.Decision, null, "Cross-goal decision", "Cross-goal body");
        if (collision)
        {
            var peer = await store.RaiseAsync(CollaborationItemType.Clarification, first.Id.Value,
                "Resolved peer", "Peer body", $"spec-clarification:{first.Id.Value}:scope-b:duplicate-topic");
            Assert.True(await store.TryResolveByIdAsync(peer.Id, "Already answered"));
        }
        return new Seed(workspace, kernel, store, first, second, wait, clarification, decision);
    }

    private sealed record Seed(OrchestratorWorkspace Workspace, AgentOrchestratorKernel Kernel,
        CollaborationItemStore Store, Goal First, Goal Second, HumanInputRequest Wait,
        CollaborationItem Clarification, CollaborationItem Decision);

    private sealed class FutureClock : IClock
    {
        public DateTimeOffset UtcNow => new(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 10, 6, 2, 0, 0, TimeSpan.FromHours(2));
    }
}
