using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.Core;

public sealed class CurrentSpecificationProjectionTests
{
    [Xunit.Fact]
    public void RepeatedBodiesRoundTripEveryRecordAndKeepDistinctRulings()
    {
        var body = string.Concat(Enumerable.Repeat("Preserve exact owner ruling ✓ and unique requirement. ", 150));
        var spec = new RefinedSpec("Contract", ["Exact criterion\nwith another line"], VerificationClass.TestVerifiable,
            [new("same topic", body, "decision provenance"), new("same topic", body + " DIFFERENT", "distinct ruling")],
            [new("q1", "same topic", "contract", "Answered", body, "scope", "normalized", "criterion", "blast"),
             new("q2", "still unresolved", "contract", "Open")])
        {
            ClarificationAnswerHistory = [new("answer-1", body, DateTimeOffset.UnixEpoch, BriefVersion: 2)]
        };
        var source = CurrentSpecificationProjection.SourceBytes(spec);
        var projected = CurrentSpecificationProjection.Project(spec);
        Assert.True(projected.Length < source.Length);
        var view = JsonNode.Parse(projected)!.AsObject();
        Assert.Single(view["SharedBodies"]!.AsObject());
        var bodies = view["SharedBodies"]!.DeepClone().AsObject();
        foreach (var (collection, property) in new[] { ("Decisions", "Choice"), ("OpenQuestions", "Answer"), ("ClarificationAnswerHistory", "Text") })
            foreach (var record in view[collection]!.AsArray().OfType<JsonObject>())
                if (record[property] is JsonObject reference)
                    record[property] = bodies[reference["$body"]!.GetValue<string>()]!.DeepClone();
        view.Remove("SharedBodies");
        view.Remove("BodyReferenceContract");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(source), view), "Every source field must survive expansion, including differing same-topic answers.");
        Assert.Equal(projected, CurrentSpecificationProjection.Project(spec));
    }

    [Xunit.Fact]
    public void OnlyExactCriteriaUnderRecognizedHeadingAreReplaced()
    {
        var criterion = new string('x', 240);
        var spec = new RefinedSpec("contract", [criterion], VerificationClass.TestVerifiable, [], []);
        var objective = $"Unique brief addition\r\n1. {criterion}\r\n## Acceptance criteria\r\n1. {criterion}\r\n2. unique addition\r\n## Operations\r\n1. {criterion}\r\n";
        var expected = $"Unique brief addition\r\n1. {criterion}\r\n## Acceptance criteria\r\n- See current specification, acceptance criterion 1.\r\n2. unique addition\r\n## Operations\r\n1. {criterion}\r\n";
        Assert.Equal(expected, CurrentSpecificationProjection.ProjectObjective(objective, spec));
        Assert.Equal(objective, CurrentSpecificationProjection.ProjectObjective(objective, null));
        Assert.Equal(objective, CurrentSpecificationProjection.ProjectObjective(objective, spec with { AcceptanceCriteria = [criterion + " revised"] }));
    }

    [Xunit.Fact]
    public void CompactUniqueContentIsByteIdentical()
    {
        var spec = new RefinedSpec("compact ✓", ["criterion"], VerificationClass.TestVerifiable,
            [new("question", "unique answer", "reason")], []);
        Assert.Equal(CurrentSpecificationProjection.SourceBytes(spec), CurrentSpecificationProjection.Project(spec));
        Assert.Equal("compact brief", CurrentSpecificationProjection.ProjectObjective("compact brief", spec));
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public void WaiverMakesDeliveryProjectionAvailableWithIndexedProvenance(bool hasSupersededAnswer)
    {
        var clock = new FakeClock();
        var kernel = new AgentOrchestratorKernel(clock);
        var goal = kernel.CreateGoal("Implement the current specification",
            [new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer)]);
        kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec(
            "Contract", ["Keep this criterion", "Waive this criterion"], VerificationClass.TestVerifiable, [], [])
        {
            ClarificationAnswerHistory = hasSupersededAnswer
                ? [new("old", "Earlier answer", clock.UtcNow, SupersededByAnswerId: "current", BriefVersion: 1),
                   new("current", "Current answer", clock.UtcNow, BriefVersion: 1)]
                : [new("current", "Current answer", clock.UtcNow, BriefVersion: 1)]
        });
        kernel.ActivateGoal(goal.Id, DefaultAgents());

        Assert.Null(CriterionWaiverProjection.ProjectForDelivery(goal));

        kernel.WaiveAcceptanceCriterion(goal.Id, "2", "Requirement moved.", actor: "maintainer");

        Assert.Equal("goal/criterion-waivers.json", CriterionWaiverProjection.ArtifactIdentity);
        var delivery = CriterionWaiverProjection.ProjectForDelivery(goal);
        Assert.NotNull(delivery);
        Assert.NotNull(delivery.Value.RequiredHistory);
        using var projection = JsonDocument.Parse(delivery.Value.Projection);
        var waiver = Assert.Single(projection.RootElement.GetProperty("waivers").EnumerateArray());
        Assert.Equal(1, waiver.GetProperty("criterionIndex").GetInt32());
        Assert.Equal("Requirement moved.", waiver.GetProperty("reason").GetString());
        Assert.Equal("maintainer", waiver.GetProperty("actor").GetString());
        Assert.Equal(clock.UtcNow, waiver.GetProperty("recordedAt").GetDateTimeOffset());
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public void OlderBriefAnswerIsStaleAndResolvesInDeliveredHistory(bool superseded)
    {
        var clock = new FakeClock();
        var kernel = new AgentOrchestratorKernel(clock);
        var goal = kernel.CreateGoal("Original brief",
            [new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer)]);
        var earlier = clock.UtcNow;
        kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec(
            "Original contract", ["Criterion"], VerificationClass.TestVerifiable, [], []));
        clock.Advance();
        goal.ReviseBrief("Revised brief", "Clarified scope", clock.UtcNow);
        kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(
            "Contract", ["Criterion"], VerificationClass.TestVerifiable, [], [])
        {
            ClarificationAnswerHistory =
            [
                new("old", "Earlier answer", earlier, SupersededByAnswerId: superseded ? "current" : null, BriefVersion: 1),
                new("current", "Current answer", clock.UtcNow, BriefVersion: 2),
                new("unversioned", "Legacy answer", earlier)
            ]
        });

        var delivery = CriterionWaiverProjection.ProjectForDelivery(goal);
        Assert.NotNull(delivery);
        Assert.Equal(delivery.Value.Projection, CriterionWaiverProjection.ProjectForDelivery(goal)?.Projection);
        using var projection = JsonDocument.Parse(delivery.Value.Projection);
        Assert.Empty(projection.RootElement.GetProperty("waivers").EnumerateArray());

        var answerHistory = projection.RootElement.GetProperty("answerHistory").GetString();
        Assert.Equal("goal/specification-history.json#/RefinedSpecVersions/1/Spec/ClarificationAnswerHistory", answerHistory);
        var refinedSpecBytes = CurrentSpecificationProjection.SourceBytes(goal.RefinedSpec!);
        using var source = JsonDocument.Parse(refinedSpecBytes);
        var sourceAnswers = source.RootElement.GetProperty("ClarificationAnswerHistory");
        if (superseded)
            Assert.Equal("current", sourceAnswers[0].GetProperty("Id").GetString());

        var targetBytes = Assert.IsType<byte[]>(delivery.Value.RequiredHistory);
        using var target = JsonDocument.Parse(targetBytes);
        var deliveredAnswers = answerHistory!.Split('#')[1].Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Aggregate(target.RootElement, (element, segment) => element.ValueKind == JsonValueKind.Array
                ? element[int.Parse(segment, System.Globalization.CultureInfo.InvariantCulture)]
                : element.GetProperty(segment));

        Assert.Collection(projection.RootElement.GetProperty("clarificationAnswers").EnumerateArray(),
            older =>
            {
                var answer = deliveredAnswers[older.GetProperty("answerIndex").GetInt32()];
                Assert.Equal("old", answer.GetProperty("Id").GetString());
                Assert.Equal("Earlier answer", answer.GetProperty("Text").GetString());
                Assert.Equal(1, answer.GetProperty("BriefVersion").GetInt32());
                Assert.Equal(1, older.GetProperty("answeredBriefVersion").GetInt32());
                Assert.Equal(2, older.GetProperty("currentBriefVersion").GetInt32());
                Assert.True(older.GetProperty("stale").GetBoolean());
            },
            current =>
            {
                Assert.Equal("current", deliveredAnswers[current.GetProperty("answerIndex").GetInt32()].GetProperty("Id").GetString());
                Assert.Equal(2, current.GetProperty("answeredBriefVersion").GetInt32());
                Assert.Equal(2, current.GetProperty("currentBriefVersion").GetInt32());
                Assert.False(current.GetProperty("stale").GetBoolean());
            },
            unversioned =>
            {
                Assert.Equal("unversioned", deliveredAnswers[unversioned.GetProperty("answerIndex").GetInt32()].GetProperty("Id").GetString());
                Assert.Equal(JsonValueKind.Null, unversioned.GetProperty("answeredBriefVersion").ValueKind);
                Assert.False(unversioned.GetProperty("stale").GetBoolean());
            });
    }

    [Xunit.Fact]
    public void LatestWaiverWinsAndRefinedSpecBytesStayIdentical()
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Preserve the refined specification",
            [new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer)]);
        kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec(
            "Contract", ["  Waive this criterion  "], VerificationClass.TestVerifiable, [], []));
        var sourceBytes = CurrentSpecificationProjection.SourceBytes(goal.RefinedSpec!);
        var earlier = DateTimeOffset.UnixEpoch;
        var latest = earlier.AddSeconds(1);

        Assert.True(goal.AddEffectiveAcceptanceCriteriaCorrection(
            EffectiveAcceptanceCriteriaCorrection.Waiver("waive this criterion", "Latest reason", "maintainer", latest)));
        Assert.True(goal.AddEffectiveAcceptanceCriteriaCorrection(
            EffectiveAcceptanceCriteriaCorrection.Waiver("Waive this criterion", "Earlier reason", "operator", earlier)));

        Assert.Equal(sourceBytes, CurrentSpecificationProjection.SourceBytes(goal.RefinedSpec!));
        var delivery = CriterionWaiverProjection.ProjectForDelivery(goal);
        Assert.NotNull(delivery);
        Assert.Null(delivery.Value.RequiredHistory);
        using var projection = JsonDocument.Parse(delivery.Value.Projection);
        Assert.False(projection.RootElement.TryGetProperty("answerHistory", out _));
        var waiver = Assert.Single(projection.RootElement.GetProperty("waivers").EnumerateArray());
        Assert.Equal(0, waiver.GetProperty("criterionIndex").GetInt32());
        Assert.Equal("Latest reason", waiver.GetProperty("reason").GetString());
        Assert.Equal("maintainer", waiver.GetProperty("actor").GetString());
        Assert.Equal(latest, waiver.GetProperty("recordedAt").GetDateTimeOffset());
    }

    [Xunit.Fact]
    public void InlineOnlyKernelKeepsLargeUniqueBriefAndCompleteQuestionMetadata()
    {
        var addition = "unique-middle-" + new string('z', 5000) + "-unique-tail";
        var answer = "answer-middle-" + new string('a', 6000) + "-answer-tail";
        var kernel = new AgentOrchestratorKernel();
        var task = new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer);
        var goal = kernel.CreateGoal(addition, [task]);
        kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec("contract", ["exact revised criterion"], VerificationClass.TestVerifiable,
            [new("question", answer, "reason")], [new("q1", "question", "contract", "Answered", answer, "unique-scope")])
        {
            ClarificationAnswerHistory = [new("owner-answer", answer, DateTimeOffset.UnixEpoch, BriefVersion: 1)]
        });
        var brief = kernel.BuildTaskBrief(goal.Id, task.Id).Content;
        Assert.Contains(addition, brief, StringComparison.Ordinal);
        Assert.Contains(answer, brief, StringComparison.Ordinal);
        Assert.Contains("unique-scope", brief, StringComparison.Ordinal);
        Assert.Contains("owner-answer", brief, StringComparison.Ordinal);
        Assert.Contains("exact revised criterion", brief, StringComparison.Ordinal);
        Assert.Equal(1, brief.Split(answer, StringSplitOptions.None).Length - 1);
    }

    [Xunit.Theory]
    [Xunit.InlineData(true)]
    [Xunit.InlineData(false)]
    public void InlineOnlyPlannerEvidenceIsCompleteOrFailsExplicitly(bool available)
    {
        var plan = "Complete durable Planner plan\n" + new string('p', 6000) + "\nunique-plan-tail";
        var planner = new TaskSpec(TaskId.New(), "Plan", AgentRole.Planner);
        planner.RecordVerification(new TaskVerificationRecord("planner", "unused", 0, "preview", "", DateTimeOffset.UnixEpoch,
            FullStandardOutput: available ? plan : null, FullStandardOutputUnavailableReason: available ? null : "capture-lost",
            StandardOutputIsAuthoritative: false));
        planner.SetStatus(WorkTaskStatus.Completed);
        var intervening = Enumerable.Range(0, 3).Select(index =>
        {
            var completed = new TaskSpec(TaskId.New(), $"Intermediate {index}", AgentRole.Developer);
            completed.RecordVerification(new TaskVerificationRecord("worker", "unused", 0, "completed intermediate", "", DateTimeOffset.UnixEpoch));
            completed.SetStatus(WorkTaskStatus.Completed);
            return completed;
        }).ToArray();
        var developer = new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Preserve complete Planner evidence", [planner, .. intervening, developer]);
        if (available)
            Assert.Contains(plan, kernel.BuildTaskBrief(goal.Id, developer.Id).Content, StringComparison.Ordinal);
        else
            Assert.Contains("Complete inline Planner evidence unavailable", Assert.Throws<InvalidOperationException>(() =>
                kernel.BuildTaskBrief(goal.Id, developer.Id)).Message, StringComparison.Ordinal);
    }
}
