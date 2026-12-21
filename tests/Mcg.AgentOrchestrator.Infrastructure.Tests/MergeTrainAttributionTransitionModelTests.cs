using System.Text.Json;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Mcg.AgentOrchestrator.App.Orchestration.MergeTrainAttributionTransitions;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

[LiveTreeStructural]
public sealed class MergeTrainAttributionTransitionModelTests
{
    private const string Test = "Ns.AttributionTests.Fails";
    private static readonly Binding PrefixBinding = new("receipt", "train", MergeTrainMemberRecheckFixture.Main, Source.Bisection);
    private static readonly Input SingleRunInput = new([Test], [], 1);

    [Fact]
    public void DocumentedStates_ReachNamedExitsWithinTheirBounds()
    {
        var doc = File.ReadAllText(Path.Combine(VerifiedRepositoryRoot.Find(), "docs", "gate-admission-state-machines.md"));
        var section = doc[doc.IndexOf("## M8.", StringComparison.Ordinal)..doc.IndexOf("### M8 inventory", StringComparison.Ordinal)];
        var states = Regex.Match(section, @"\*\*States\.\*\* ([^.]+)\.");
        Assert.Equal(Enum.GetNames<Stage>(), Regex.Split(states.Groups[1].Value, ", and |, "));
        var rows = section.Split('\n').Where(line => line.StartsWith("| ", StringComparison.Ordinal)).Skip(2).ToArray();
        Assert.NotEmpty(rows);
        Assert.All(rows, row => Assert.Contains("`MergeTrainAttributionTransitions.Apply`", row));

        var requested = new State(PrefixBinding, MergeTrainPrefixBisectionTests.Members(4));
        var input = Apply(requested, new InputRead(PrefixBinding, SingleRunInput)).RequireAccepted();
        Assert.Equal(Stage.InputSelected, input.Stage);
        var noInput = Apply(requested, new InputRead(PrefixBinding, new([], [], 1,
            new("no-final-run-failures", new Dictionary<string, string> { ["trx"] = "empty" })))).RequireAccepted();
        Assert.Equal(Stage.Unavailable, noInput.Stage);
        Assert.Equal(Stage.Unavailable, Apply(input, new StartPrefixes(PrefixBinding, false)).RequireAccepted().Stage);
        var running = Apply(input, new StartPrefixes(PrefixBinding, true)).RequireAccepted();
        Assert.Equal(Stage.PrefixRunning, running.Stage);
        Assert.Equal(3, running.Budget);
        Assert.Equal(Stage.MainBaselineRed, Apply(running, Evaluation(running, "failing", [Test])).RequireAccepted().Stage);

        var baseline = Apply(running, Evaluation(running, "passing", [])).RequireAccepted();
        var red = Apply(baseline, Evaluation(baseline, "failing", [Test])).RequireAccepted();
        var culprit = Apply(red, Evaluation(red, "passing", [])).RequireAccepted();
        Assert.Equal(Stage.Culprit, culprit.Stage);
        Assert.Equal(3, culprit.Evaluations.Count);
        Assert.Equal(requested.Members[1], culprit.Verdict!.Member);
        var shortened = running with { Budget = 1 };
        var exhausted = Apply(shortened, Evaluation(shortened, "passing", [])).RequireAccepted();
        Assert.Equal(Stage.Unavailable, exhausted.Stage);
        Assert.Equal("prefix-budget-exhausted", exhausted.Verdict!.Reason);
        Assert.Single(exhausted.Evaluations);

        var repeated = Apply(requested, new InputRead(PrefixBinding, SingleRunInput with { Repetitions = 2 })).RequireAccepted();
        repeated = Apply(repeated, new StartPrefixes(PrefixBinding, true)).RequireAccepted();
        Assert.Equal(6, repeated.Budget);
        var first = Apply(repeated, Evaluation(repeated, "passing", [])).RequireAccepted();
        var flake = Apply(first, Evaluation(first, "failing", [Test])).RequireAccepted();
        Assert.Equal(Stage.Inconclusive, flake.Stage);
        Assert.Equal("inconclusive-flake", flake.Verdict!.Outcome);

        using var fixture = new MergeTrainMemberRecheckFixture();
        var receipt = fixture.Receipt;
        var binding = Bind(receipt, Source.MemberRecheck);
        var escalated = Apply(new(binding, fixture.Members), new RecheckAdmitted(binding)).RequireAccepted();
        Assert.Equal(Stage.Escalated, escalated.Stage);
        Assert.Equal(fixture.Members.Length, escalated.Budget);
        foreach (var (result, reason, expected) in new[]
        {
            ("fail", (string?)null, Stage.Culprit), ("pass", "interaction", Stage.Inconclusive),
            ("unavailable", "execution-failure", Stage.Culprit), ("unrun", "focused-bounds", Stage.Unavailable)
        })
        {
            var entries = fixture.Members.Select((member, index) => new MergeTrainMemberRecheck.MemberResult(
                member.GoalId.Value, member.CandidateRevision, member.BranchRevision, member.BriefVersion,
                result == "unrun" ? "unrun" : index == 0 && result == "unavailable" ? "unavailable" :
                index == 1 && result is "fail" or "unavailable" ? "fail" : "pass", null)).ToArray();
            var rechecked = Apply(escalated, new RecheckCompleted(binding, new(entries, reason)), receipt: receipt).RequireAccepted();
            Assert.Equal(Stage.MemberRechecked, rechecked.Stage);
            Assert.Equal(expected, Apply(rechecked, new ResolveRecheck(binding), receipt: receipt).RequireAccepted().Stage);
        }
    }

    [Fact]
    public void HungLaneArtifacts_EnrichInconclusiveAndUnavailableWithoutImplicating()
    {
        MergeTrainPrefixBisectionTests.WithStore((_, fixture, store) =>
        {
            var payload = MergeTrainHungLaneEvidence.Serialize(new(1, TestIdentity: new([Test], null)));
            var receipt = store.SaveGateReceipt(fixture.Receipt with { HungLaneEvidencePayloads = [payload] });
            var artifact = Assert.Single(receipt.GateEvidenceArtifacts, item => item.Kind == "hung-lane");
            var binding = Bind(receipt, Source.Bisection);
            var persistence = new Persistence(store, binding);
            var requested = new State(binding, fixture.Members);
            var input = Apply(requested, new InputRead(binding, SingleRunInput with { Repetitions = 2 })).RequireAccepted();
            var running = Apply(input, new StartPrefixes(binding, true)).RequireAccepted();
            var first = Apply(running, Evaluation(running, "passing", [])).RequireAccepted();
            var final = Evaluation(first, "failing", [Test]);

            var inconclusive = Apply(first, final, persistence).RequireAccepted();
            Assert.Equal(Stage.Inconclusive, inconclusive.Stage);
            Assert.Equal("inconclusive-flake", inconclusive.Verdict!.Outcome);
            Assert.Null(inconclusive.Verdict.Member);
            AssertEvidence(inconclusive.Verdict.Evidence!, artifact.Path);

            var noRunner = new StartPrefixes(binding, false);
            var unavailable = Apply(input, noRunner, receipt: receipt).RequireAccepted();
            Assert.Equal(Stage.Unavailable, unavailable.Stage);
            Assert.Equal("runner-absent", unavailable.Verdict!.Reason);
            Assert.Null(unavailable.Verdict.Member);
            AssertEvidence(unavailable.Verdict.Evidence!, artifact.Path);

            var recheckBinding = Bind(receipt, Source.MemberRecheck);
            var admitted = Apply(new(recheckBinding, fixture.Members), new RecheckAdmitted(recheckBinding)).RequireAccepted();
            var members = fixture.Members.Select(member => new MergeTrainMemberRecheck.MemberResult(member.GoalId.Value,
                member.CandidateRevision, member.BranchRevision, member.BriefVersion, "pass", null)).ToArray();
            var completed = Apply(admitted, new RecheckCompleted(recheckBinding, new(members, "interaction")),
                receipt: receipt).RequireAccepted();
            var recheck = Apply(completed, new ResolveRecheck(recheckBinding), receipt: receipt).RequireAccepted();
            Assert.Equal(Stage.Inconclusive, recheck.Stage);
            Assert.Empty(recheck.RecheckOutcome!.Implicated(receipt));
            AssertEvidence(recheck.Evidence!, artifact.Path);

            var original = store.ReadBisectionOutcome(receipt.ReceiptId, receipt.Identity.Value);
            Assert.Equal(JsonSerializer.Serialize(inconclusive.Verdict), original);
            File.Delete(artifact.Path);
            var unreadable = Apply(input, noRunner, receipt: receipt).RequireAccepted();
            Assert.Equal(Stage.Unavailable, unreadable.Stage);
            Assert.Null(unreadable.Verdict!.Member);
            Assert.Equal(artifact.Path, unreadable.Verdict.Evidence!["hung-lane.0.path"]);
            Assert.Equal("artifact-unavailable", unreadable.Verdict.Evidence["hung-lane.0.unavailable"]);
            Assert.DoesNotContain("hung-lane.0.tests", unreadable.Verdict.Evidence.Keys);

            var replay = Apply(first, final, persistence).RequireAccepted();
            Assert.Equal(original, JsonSerializer.Serialize(replay.Verdict));
            Assert.Equal(original, store.ReadBisectionOutcome(receipt.ReceiptId, receipt.Identity.Value));
        });

        static void AssertEvidence(IReadOnlyDictionary<string, string> evidence, string path)
        {
            Assert.Equal("1", evidence["hung-lane.count"]);
            Assert.Equal(path, evidence["hung-lane.0.path"]);
            Assert.Equal(Test, Assert.Single(JsonSerializer.Deserialize<string[]>(evidence["hung-lane.0.tests"])!));
        }
    }

    [Fact]
    public void RestartAndReplay_ResumeRecordedBudgetWithoutRerunningPrefixes()
    {
        MergeTrainPrefixBisectionTests.WithStore((workspace, fixture, store) =>
        {
            var receipt = fixture.Receipt;
            var binding = Bind(receipt, Source.Bisection);
            var persistence = new Persistence(store, binding);
            var calls = new List<int>();
            MergeTrainPrefixBisection.Result Run(MergeTrainPrefixBisection.Runner runner) =>
                MergeTrainBisectionAttempts.Run(receipt, fixture.Members, workspace, [], runner,
                    receipt.CompletedAt, CancellationToken.None);
            Assert.Throws<OperationCanceledException>(() => Run((prefix, _, tests, _) =>
                prefix.Count == 0 ? MergeTrainPrefixBisectionTests.Execution(tests, false, 0) :
                    throw new OperationCanceledException("interrupted at first candidate prefix")));
            var checkpoint = Assert.IsType<PrefixCheckpoint>(persistence.ReadPrefix(0, 1));
            Assert.Null(store.ReadBisectionOutcome(receipt.ReceiptId, receipt.Identity.Value));
            var result = Run((prefix, _, tests, _) =>
            {
                calls.Add(prefix.Count);
                return MergeTrainPrefixBisectionTests.Execution(tests, false, prefix.Count);
            });
            Assert.Equal(new[] { 1, 2 }, calls);
            Assert.Equal(new[] { 0, 1, 2 }, result.Runs.Select(run => run.PrefixLength));
            Assert.Equal(JsonSerializer.Serialize(checkpoint), JsonSerializer.Serialize(persistence.ReadPrefix(0, 1)));
            Assert.Equal("culprit", result.Outcome);
            var replay = Run((_, _, _, _) => throw new Xunit.Sdk.XunitException("terminal replay invoked runner"));
            Assert.Equal(JsonSerializer.Serialize(result), JsonSerializer.Serialize(replay));
        });
    }

    [Fact]
    public void RejectedTransitions_UnavailableNeverImplicatesAMember()
    {
        var state = Started();
        var evaluation = Evaluation(state, "unavailable", []) with
        {
            Unavailable = new("unreadable-execution", new Dictionary<string, string> { ["trx"] = "unreadable" })
        };
        var stale = Apply(state, evaluation with { Binding = PrefixBinding with { ReceiptId = "old-receipt" } });
        Assert.Equal(Status.Rejected, stale.Status);
        Assert.Same(state, stale.State);
        var terminal = Apply(state, evaluation).RequireAccepted();
        Assert.Equal(Stage.Unavailable, terminal.Stage);
        Assert.Null(terminal.Verdict!.Member);
        Assert.Equal(Status.Replay, Apply(terminal, evaluation).Status);
        var rejected = Apply(terminal, Evaluation(terminal, "passing", []));
        Assert.Equal(Status.Rejected, rejected.Status);
        Assert.Same(terminal, rejected.State);
        Assert.Null(rejected.State.Verdict!.Member);
    }

    [Fact]
    public void ProducerWrites_PassThroughApply()
    {
        var directory = Path.Combine(VerifiedRepositoryRoot.Find(), "src", "Mcg.AgentOrchestrator.App", "Orchestration");
        foreach (var (producer, transitionCall) in new[]
        {
            ("MergeTrainBisectionAttempts", "MergeTrainPrefixBisection.Search"),
            ("MergeTrainPrefixBisection", "M8.Apply"),
            ("MergeTrainMemberRecheck", "M8.Apply")
        })
        {
            var calls = Invocations(producer);
            Assert.Contains(transitionCall, calls);
            Assert.DoesNotContain(calls, name => name.EndsWith(".SaveBisectionOutcome", StringComparison.Ordinal) ||
                name.EndsWith(".TrySave", StringComparison.Ordinal));
        }
        var owner = Invocations("MergeTrainAttributionTransitions");
        Assert.Contains(owner, name => name.EndsWith(".SaveBisectionOutcome", StringComparison.Ordinal));
        Assert.Contains("recheckCache.TrySave", owner);

        MergeTrainPrefixBisectionTests.WithStore((workspace, fixture, store) =>
        {
            var receipt = fixture.Receipt;
            var result = MergeTrainBisectionAttempts.Run(receipt, fixture.Members, workspace, [], (prefix, _, tests, _) =>
                MergeTrainPrefixBisectionTests.Execution(tests, true, prefix.Count),
                receipt.CompletedAt, CancellationToken.None);
            var persistence = new Persistence(store, Bind(receipt, Source.Bisection));
            Assert.Equal("main-baseline-red", result.Outcome);
            var checkpoint = Assert.IsType<PrefixCheckpoint>(persistence.ReadPrefix(0, 1));
            Assert.Equal(JsonSerializer.Serialize(Assert.Single(result.Runs)), JsonSerializer.Serialize(checkpoint.Event.Run));
            Assert.Equal(JsonSerializer.Serialize(result), store.ReadBisectionOutcome(receipt.ReceiptId, receipt.Identity.Value));
            fixture.Cache.BeforeSave = () => Assert.Empty(fixture.Implicated);
            var recheck = fixture.Run((member, _, selection, _) => fixture.Execution(selection, member == fixture.Members[1]));
            Assert.Equal(JsonSerializer.Serialize(recheck), JsonSerializer.Serialize(fixture.Cache.Read(receipt)));
            Assert.Equal(fixture.Members[1].GoalId, Assert.Single(fixture.Implicated).Key);
            Assert.Equal(1, fixture.Cache.Count);
        });

        string[] Invocations(string name) => CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(directory, name + ".cs")))
            .GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>().Select(call => call.Expression.ToString()).ToArray();
    }

    private static State Started()
    {
        var state = new State(PrefixBinding, MergeTrainPrefixBisectionTests.Members(4));
        state = Apply(state, new InputRead(PrefixBinding, SingleRunInput)).RequireAccepted();
        return Apply(state, new StartPrefixes(PrefixBinding, true)).RequireAccepted();
    }

    private static PrefixEvaluated Evaluation(State state, string verdict, IReadOnlyList<string> failed) =>
        new(state.Binding, new(state.Prefix, state.Repetition,
            state.Members.Take(state.Prefix).Select(member => member.GoalId.Value).ToArray(),
            state.Input!.Tests, verdict, ["prefix.trx"], $"prefix-{state.Prefix}-{state.Repetition}"), failed);
}
