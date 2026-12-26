using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.Core;
using Xunit;

public sealed class GoalCardAttentionViewTests
{
    [Fact]
    public void ScopedRender_CarriesOneCardWithStatusHoldAndTaskCounts()
    {
        var kernel = new AgentOrchestratorKernel();
        var other = kernel.CreateGoal("No hold");
        kernel.ReplaceGoalWithSnapshot(kernel.ExportGoalSnapshot(other.Id) with
        {
            Status = GoalStatus.Completed,
            IsMetadataOnly = true,
            Tasks = []
        });
        other = kernel.GetGoal(other.Id);
        Assert.Empty(other.Tasks);

        var goal = kernel.CreateGoal("Review changes");
        kernel.ReplaceGoalWithSnapshot(kernel.ExportGoalSnapshot(goal.Id) with
        {
            Status = GoalStatus.Active,
            CurrentHold = new("review", "awaiting-review", "Review changes", DateTimeOffset.UnixEpoch),
            Tasks = [CreateTask("first", WorkTaskStatus.Completed), CreateTask("second", WorkTaskStatus.Pending),
                CreateTask("third", WorkTaskStatus.Pending)]
        });
        goal = kernel.GetGoal(goal.Id);
        Assert.Equal(new[] { WorkTaskStatus.Completed, WorkTaskStatus.Pending, WorkTaskStatus.Pending },
            goal.Tasks.Select(task => task.Status));

        using var json = JsonDocument.Parse(AttentionShowAgentReadView.Render(goal.Id.Value, [], [], _ => null,
            goals: [other, goal]));
        var card = Assert.Single(json.RootElement.GetProperty("payload").GetProperty("goalCards").EnumerateArray());
        Assert.Equal(goal.Id.Value, card.GetProperty("goalId").GetString());
        Assert.Equal("Active", card.GetProperty("status").GetString());
        Assert.Equal("awaiting-review", card.GetProperty("hold").GetString());
        Assert.Equal("""{"Pending":2,"Assigned":0,"Running":0,"WaitingForHuman":0,"Completed":1,"Failed":0,"Cancelled":0}""",
            card.GetProperty("taskCounts").GetRawText());

        using var empty = JsonDocument.Parse(AttentionShowAgentReadView.Render(other.Id.Value, [], [], _ => null,
            goals: [other, goal]));
        var otherCard = Assert.Single(empty.RootElement.GetProperty("payload").GetProperty("goalCards").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, otherCard.GetProperty("hold").ValueKind);
        Assert.All(otherCard.GetProperty("taskCounts").EnumerateObject(), count => Assert.Equal(0, count.Value.GetInt32()));

        static TaskSnapshot CreateTask(string id, WorkTaskStatus status) =>
            new(id, id, AgentRole.Developer, status, null, null, null, null, null, null);
    }

    [Fact]
    public void UnscopedRender_OmitsGoalCardsAndKeepsPayloadBytes()
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal(new GoalId("abcdef0000000001aaaaaaaaaaaaaaaa"), "Review");
        var wait = new HumanInputRequest(new HumanInputRequestId("wait"), goal.Id, null, "Proceed?",
            DateTimeOffset.UnixEpoch, resumeCommand: "resume");
        var item = new CollaborationItem("item", CollaborationItemType.Decision, goal.Id.Value,
            CollaborationItemStatus.Raised, "Review", "Approve", null, DateTimeOffset.UnixEpoch, null, null);
        using var json = JsonDocument.Parse(AttentionShowAgentReadView.Render(null, [wait], [item], _ => null,
            goals: [goal]));
        var payload = json.RootElement.GetProperty("payload");
        Assert.False(payload.TryGetProperty("goalCards", out _));
        const string expected = """{"goalId":null,"waits":[{"id":"wait","goalId":"abcdef0000000001aaaaaaaaaaaaaaaa","taskId":null,"kind":"SpecClarification","question":"Proceed?","plannerIdentity":null,"plannerEvidence":null,"owner":"operator","availability":null,"nextAction":"resume","requestedAt":"1970-01-01T00:00:00.0000000Z","isAutoDefaultable":false,"isDismissible":true,"isAnswerRequired":true,"isGateOwned":false,"isExternallyBlocked":false,"resumeCommand":"resume"}],"gateEvidence":[],"items":[{"id":"item","clarificationId":null,"type":"Decision","goalId":"abcdef0000000001aaaaaaaaaaaaaaaa","status":"Raised","subject":"Review","body":"Approve","correlationKey":null,"raisedAt":"1970-01-01T00:00:00.0000000Z"}],"ownerQuestionHolds":[]}""";
        Assert.Equal(expected, payload.GetRawText());
    }

    [Fact]
    public void ScopedRender_UnloadedGoal_OmitsGoalCards()
    {
        var goal = new AgentOrchestratorKernel().CreateGoal("Other goal");
        using var json = JsonDocument.Parse(AttentionShowAgentReadView.Render("missing", [], [], _ => null,
            goals: [goal]));
        Assert.False(json.RootElement.GetProperty("payload").TryGetProperty("goalCards", out _));
    }
}
