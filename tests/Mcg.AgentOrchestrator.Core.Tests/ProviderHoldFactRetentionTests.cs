using System.Reflection;
using Mcg.AgentOrchestrator.Core;

// Parallel-safe: each case owns its history, snapshots and fixed clock.
public sealed class ProviderHoldFactRetentionTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch.AddDays(1);
    private static readonly ProviderHoldBinding Binding = new("xAI", null, null);

    [Fact]
    public void RetentionTypes_StoreNoGoalOrHistoryArrays()
    {
        const BindingFlags members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var seen = new HashSet<Type>();
        InspectRetentionType(typeof(ProviderHoldRetentionEvidence));
        InspectRetentionType(typeof(ProviderHoldRetentionIndex));

        var history = new ProviderHoldHistory();
        history.Retain(Observed("source", 0), []);
        var index = Assert.IsType<ProviderHoldRetentionIndex>(
            typeof(ProviderHoldHistory).GetField("_retentionIndex", members)!.GetValue(history));
        var evaluator = Assert.Single(typeof(ProviderHoldRetentionIndex).GetFields(members),
            field => typeof(Delegate).IsAssignableFrom(field.FieldType));
        Assert.IsNotType<ProviderHoldHistory>(((Delegate)evaluator.GetValue(index)!).Target);

        // Nested helpers on referenced types need not be part of the stored graph.
        void InspectRetentionType(Type type)
        {
            Inspect(type);
            foreach (var nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                InspectRetentionType(nested);
        }

        void Inspect(Type type)
        {
            if (!seen.Add(type)) return;
            Assert.DoesNotContain(type, new[] { typeof(Goal), typeof(TaskSpec), typeof(TaskDispatchRecord),
                typeof(TaskVerificationRecord), typeof(ProgressEvent) });
            if (type.HasElementType) Inspect(type.GetElementType()!);
            foreach (var argument in type.GetGenericArguments()) Inspect(argument);
            if (type.IsSubclassOf(typeof(MulticastDelegate)))
            {
                var invoke = Assert.Single(type.GetMethods(members | BindingFlags.DeclaredOnly),
                    method => method.Name == nameof(Action.Invoke));
                Inspect(invoke.ReturnType);
                foreach (var parameter in invoke.GetParameters()) Inspect(parameter.ParameterType);
            }
            if (type.Assembly != typeof(Goal).Assembly) return;
            foreach (var field in type.GetFields(members)) Inspect(field.FieldType);
            foreach (var property in type.GetProperties(members)) Inspect(property.PropertyType);
        }
    }

    [Theory]
    [InlineData("attempts")]
    [InlineData("intervening")]
    [InlineData("later")]
    [InlineData("probe")]
    [InlineData("reset")]
    [InlineData("collision")]
    [InlineData("available")]
    public void Retain_MatchesLegacyFixedPointAndSchedules(string scenario)
    {
        var goals = Fixture(scenario);
        var legacy = new ProviderHoldHistoryLegacyRetain();
        var actual = new ProviderHoldHistory();
        legacy.Retain(goals, []);
        actual.Retain(goals, []);
        Assert.Equal(legacy.Retained.Select(goal => goal.Id), actual.Retained.Select(goal => goal.Id));
        var bindings = ProviderHoldHistory.ExhaustedBindings(goals);
        Assert.NotEmpty(bindings);
        Compare(goals, goals);
        Compare(legacy.Scope([]), actual.Scope([]));

        if (scenario == "attempts")
        {
            Assert.Equal(new[] { "b", "c" }, actual.Retained.Select(goal => goal.Id.Value));
            Assert.Equal(2, ProviderHoldHistoryLegacyRetain.Answer(goals, "xAI", null)!.Attempt);
            Assert.Equal(1, ProviderHoldHistoryLegacyRetain.Answer([goals[2]], "xAI", null)!.Attempt);
        }

        void Compare(IReadOnlyCollection<Goal> expected, IReadOnlyCollection<Goal> retained)
        {
            var rows = retained.Select(ProviderHoldFactHoldLookup.Read).ToArray();
            foreach (var binding in bindings)
            {
                var found = ProviderLimitSignals.TryGetExactHold(expected, binding, out var hold);
                Assert.Equal(found, ProviderHoldFactHoldLookup.TryGetExactHold(rows, binding, out var fromFacts));
                Assert.Equal(hold, fromFacts);
                Assert.Equal(found ? ProviderBudgetHoldSchedules.Evaluate(expected, hold, hold.PlacedAt) : null,
                    ProviderHoldFactHoldLookup.Answer(rows, binding));
            }
        }
    }

    [Fact]
    public void Retain_ClearingOutputAfterExtraction_PreservesDecision()
    {
        var goal = Observed("b", 0);
        var retained = new SortedDictionary<string, Goal>(StringComparer.Ordinal);
        var index = new ProviderHoldRetentionIndex(ProviderHoldHistory.Answer);
        index.Retain(retained, [goal], []);
        Assert.Same(goal, Assert.Single(retained.Values));
        var snapshot = goal.ToSnapshot();
        var task = Assert.Single(snapshot.Tasks);
        var verification = Assert.Single(task.VerificationHistory!);
        Assert.NotEmpty(verification.StandardError);
        var cleared = verification with
        {
            StandardError = "", StandardOutput = "", AuthoritativeStandardError = null, AuthoritativeStandardOutput = null,
            ProviderFailureKind = verification.ProviderFailureKind
        };
        var clone = snapshot with { Tasks = [task with { LastVerification = cleared, VerificationHistory = [cleared] }] };
        var stripped = Assert.Single(AgentOrchestratorKernel.FromSnapshot(new([clone], [])).Goals);
        Assert.Empty(ProviderHoldFactExtractor.Extract(stripped).Exhaustions);
        retained[goal.Id.Value] = stripped;
        var earlier = Observed("a", -10, success: true);
        var legacy = new ProviderHoldHistoryLegacyRetain();
        legacy.Retain([goal, earlier], []);
        index.Retain(retained, [earlier], []);
        Assert.Equal(legacy.Retained.Select(item => item.Id.Value), retained.Keys);
        Assert.Same(stripped, Assert.Single(retained.Values));
    }

    [Fact]
    public void Retain_DroppingHoldRow_ChangesRetainedIds()
    {
        var goals = Fixture("attempts");
        var legacy = new ProviderHoldHistoryLegacyRetain();
        legacy.Retain(goals, []);
        var filtered = new ProviderHoldHistory((rows, provider, credential) =>
            ProviderHoldHistory.Answer(rows.Where(row => row.Facts.GoalId != "b").ToArray(), provider, credential));
        filtered.Retain(goals, []);
        Assert.Equal(new[] { "b", "c" }, legacy.Retained.Select(goal => goal.Id.Value));
        Assert.Same(goals[2], Assert.Single(filtered.Retained));
        Assert.Single(ProviderHoldFactExtractor.Extract(goals[1]).Exhaustions);
    }

    private static Goal[] Fixture(string scenario)
    {
        var first = Observed("b", 10);
        var second = Observed("c", 20);
        var placed = Start.AddMinutes(11);
        var due = placed.AddMinutes(30);
        switch (scenario)
        {
            case "attempts": return [Observed("a", 0, success: true), first, second];
            case "intervening": return [first, Observed("middle", 15, success: true), second];
            case "later": return [first, Observed("later", 30, success: true)];
            case "probe":
                var probe = Observed("probe", 42, success: true);
                probe.Append(new(probe.Id, probe.Tasks.Single().Id, ProgressKind.TaskNote,
                    ProviderBudgetHoldSchedules.FormatProbe(new(Binding.Key, due, 1, "backoff")
                        { BindingIdentity = Binding.ScopedKey, HoldPlacedAt = placed }), due));
                return [first, probe];
            case "reset":
                second.Append(new(second.Id, null, ProgressKind.TaskNote,
                    ProviderBudgetHoldSchedules.FormatReset(new(Binding.Key, due, "refill")
                        { BindingIdentity = Binding.ScopedKey }), Start.AddMinutes(22)));
                return [first, second];
            case "collision":
                var model = new ProviderHoldBinding("Anthropic", "/profiles/example", "claude-sonnet-4-6");
                var scoped = Observed("scoped", 10, binding: model);
                var other = Observed("unscoped", 20, binding: new("Anthropic", "/profiles/example|model=claude-sonnet-4-6", null));
                scoped.Append(new(scoped.Id, null, ProgressKind.TaskNote,
                    ProviderBudgetHoldSchedules.FormatReset(new(model.Key, due, "legacy")), Start.AddMinutes(22)));
                return [scoped, other];
            case "available":
                first.Append(new(first.Id, first.Tasks.Single().Id, ProgressKind.TaskNote,
                    ProviderBudgetHoldSchedules.FormatStandaloneResult(new(Binding.Key, placed, due, 1, due,
                        "available", "verified")), due.AddMinutes(1)));
                return [first, second];
            default: throw new ArgumentOutOfRangeException(nameof(scenario));
        }
    }

    private static Goal Observed(string id, int minute, bool success = false, ProviderHoldBinding? binding = null)
    {
        binding ??= Binding;
        var at = Start.AddMinutes(minute);
        var task = new TaskSpec(new($"{id}-task"), "Provider observation", AgentRole.Tester);
        task.RecordDispatch(new("fixture", "fixture", @"C:\fixture", at, ProviderName: binding.Provider,
            ClaudeCredentialSourceDirectory: binding.Credential, ModelName: binding.Model));
        task.RecordVerification(new("fixture", @"C:\fixture", success ? 0 : 1,
            !success && binding.Model is not null ? "You've hit your sonnet limit" : "",
            !success && binding.Model is null ? "ERROR: weekly usage limit reached" : "", at.AddMinutes(1),
            StandardErrorPath: $"{id}.err", DispatchStartedAt: at, CompletionVerdictVerifiedSuccess: success));
        return new(new(id), "Provider evidence", [task], at);
    }
}
