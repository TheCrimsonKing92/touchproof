using System.Xml;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using M8 = Mcg.AgentOrchestrator.App.Orchestration.MergeTrainAttributionTransitions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Receipt-bound outcomes survive child/parent replay. Logs are observations, never the cache.
internal static class MergeTrainBisectionAttempts
{
    internal static MergeTrainPrefixBisection.Result Run(MergeTrainReceipt receipt,
        IReadOnlyList<MergeTrainMemberBinding> members, OrchestratorWorkspace workspace,
        IReadOnlyCollection<Goal> goals, MergeTrainPrefixBisection.Runner? runner,
        DateTimeOffset now, CancellationToken token)
    {
        var store = new MergeTrainAcceptanceStore(Path.Combine(workspace.OrchestratorDirectory,
            "merge-train-acceptance.db"));
        var binding = M8.Bind(receipt, M8.Source.Bisection);
        var persistence = new M8.Persistence(store, binding);
        MergeTrainPrefixBisection.Result Decode(string cached)
        {
            var saved = M8.Decode<MergeTrainPrefixBisection.Result>(cached);
            var tests = saved.Input ?? MergeTrainRedAttribution.ReadFatalFailures(receipt.GateTestResultPaths)
                .Select(failure => failure.TestName ?? "").Distinct(StringComparer.Ordinal).ToArray();
            var member = members.SingleOrDefault(member => saved.Member is { } culprit && member.GoalId == culprit.GoalId &&
                member.CandidateRevision == culprit.CandidateRevision && member.BranchRevision == culprit.BranchRevision);
            if (saved.Outcome is not ("culprit" or "inconclusive-flake" or "inconclusive-split" or
                    "main-baseline-red" or "prefix-bisection unavailable") ||
                (saved.Outcome == "culprit" ? member is null : saved.Member is not null) ||
                saved.Runs.Any(run => run.PrefixLength < 0 || run.PrefixLength >= members.Count ||
                    !run.Members.SequenceEqual(members.Take(run.PrefixLength).Select(item => item.GoalId.Value)) ||
                    !run.Tests.ToHashSet(StringComparer.Ordinal).SetEquals(tests)))
                throw new InvalidDataException("Stored bisection outcome does not match its receipt.");
            return saved with { Member = member };
        }
        if (store.ReadBisectionOutcome(receipt.ReceiptId, receipt.Identity.Value) is { } cached)
            return Decode(cached);
        var input = persistence.ReadInput();
        if (input is null)
        {
            var reruns = VerifierAttemptId(receipt) is null ? [] :
                new AcceptanceLaneFlakeLedger(workspace.ExecutionDirectory).Read();
            input = SelectFinalInput(receipt, reruns);
            if (input.Unavailable is null)
            {
                var history = new CrossGoalTestFailureHistory(Path.Combine(workspace.OrchestratorDirectory,
                    "acceptance-gate-attempts", AcceptanceFailingTestIndex.FileName), workspace.ExecutionDirectory, () => goals);
                if (MergeTrainPrefixBisection.HasExternalHistory(history, members, input.Tests, now))
                    input = input with { Repetitions = 2 };
            }
        }
        var writer = new ConductEventLogWriter(workspace.ConductEventsLogPath);
        var result = MergeTrainPrefixBisection.Search(new(binding, members), input,
            runner, run => ConductorGateProgressLog.TryAppend(writer, members[0].GoalId.Value,
                $"receipt={receipt.ReceiptId} prefix={run.PrefixLength} members={string.Join(',', run.Members)} " +
                $"tests={string.Join(',', run.Tests)} run={run.Repetition}/{input.Repetitions} verdict={run.Verdict} " +
                $"run_id={run.RunId} trx={string.Join(',', run.TrxPaths)}", "train-bisection"), token, persistence);
        var unselectable = result.Evidence?.GetValueOrDefault(MergeTrainPrefixBisection.UnselectableEvidence);
        if (unselectable is null && result.Reason == MergeTrainPrefixBisection.UnselectableTests)
            unselectable = MergeTrainPrefixBisection.DescribeUnselectable(
                result.Dropped?.Where(item => item.Reason == "unselectable-identity").Select(item => item.Identity) ?? []);
        var rejectionDetail = unselectable is null ? "" : " unselectable=" + unselectable;
        foreach (var member in members)
            ConductorGateProgressLog.TryAppend(writer, member.GoalId.Value,
                $"receipt={receipt.ReceiptId} {result.Outcome} reason={result.Reason ?? "none"} " +
                $"source=bisection culprit={result.Member?.GoalId.Value ?? "none"}{rejectionDetail}", "train-bisection-outcome");
        return result;
    }

    internal static M8.Input SelectFinalInput(MergeTrainReceipt receipt, IReadOnlyList<AcceptanceLaneFlakeRow> reruns)
    {
        var paths = receipt.GateTestResultPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var firstRuns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var finalRuns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var passedReruns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dropped = new List<M8.DroppedIdentity>();
        var attemptId = VerifierAttemptId(receipt);
        if (paths.Count == 0)
            return Unavailable("final-run-evidence-missing", "receipt-has-no-trx", []);
        var lanes = reruns.Where(row => attemptId is not null && row.AttemptId == attemptId &&
            row.CandidateTreeSha == receipt.Identity.TrainTreeRevision &&
            row.GoalId == receipt.Identity.Members[0].GoalId.Value).ToLookup(row => row.LaneName, StringComparer.Ordinal);

        // The receipt store prefixes the invocation's TRX filename when retaining it.
        // Bind the ledger's invocation paths to those copies before applying run order.
        var retainedByName = receipt.GateEvidenceArtifacts.Where(artifact => artifact.Kind == "trx" && paths.Contains(artifact.Path))
            .ToLookup(artifact => OriginalTrxFileName(artifact.Path), artifact => artifact.Path, StringComparer.OrdinalIgnoreCase);
        var boundPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var ledgerPaths = lanes.SelectMany(lane => lane).SelectMany(run => run.FirstTestResultPaths.Concat(run.RerunTestResultPaths))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var path in ledgerPaths)
        {
            if (paths.Contains(path))
            {
                boundPaths.Add(path, path);
                continue;
            }

            var retained = retainedByName[Path.GetFileName(path)].ToArray();
            if (retained.Length > 1)
                return Unavailable("final-run-evidence-inconsistent", "ambiguous-retained-trx", [path, .. retained]);
            if (retained.Length == 1)
                boundPaths.Add(path, retained[0]);
        }
        if (boundPaths.GroupBy(binding => binding.Value, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(group => group.Count() > 1) is { } sharedArtifact)
            return Unavailable("final-run-evidence-inconsistent", "ambiguous-retained-trx",
                [sharedArtifact.Key, .. sharedArtifact.Select(binding => binding.Key)]);

        foreach (var lane in lanes)
        {
            var observations = lane.ToArray();
            var run = observations[0];
            var first = run.FirstTestResultPaths.Select(path => boundPaths.GetValueOrDefault(path, path)).ToArray();
            var rerun = run.RerunTestResultPaths.Select(path => boundPaths.GetValueOrDefault(path, path)).ToArray();
            if (run.Outcome == AcceptanceLaneRerunEvidence.Flake &&
                !first.Concat(rerun).Any(paths.Contains))
                continue;
            if (observations.Length != 1 || rerun.Length == 0 || !rerun.All(paths.Contains))
                return Unavailable("final-run-evidence-inconsistent", lane.Key, first.Concat(rerun));
            firstRuns.UnionWith(first);
            finalRuns.UnionWith(rerun);
            if (run.Outcome == AcceptanceLaneRerunEvidence.Flake) passedReruns.UnionWith(rerun);
            foreach (var identity in run.FirstFailingTestIdentities.Except(run.RerunFailingTestIdentities, StringComparer.Ordinal))
                dropped.Add(new(identity, run.Outcome == AcceptanceLaneRerunEvidence.Flake
                    ? "superseded-by-passing-rerun" : "superseded-by-final-run", first));
        }
        if (firstRuns.Overlaps(finalRuns))
            return Unavailable("final-run-evidence-inconsistent", "overlapping-run-artifacts", firstRuns.Intersect(finalRuns));

        var fatal = new List<(string Identity, string Path)>();
        var passed = new HashSet<string>(StringComparer.Ordinal);
        var confirmed = MergeTrainRedAttribution.ReadConfirmedIdentities(receipt);
        // A current gate supplies content-bound failed-lane coverage. A multi-artifact
        // legacy receipt can only rule out identities with conflicting observations.
        if (File.Exists(receipt.GateLanePlanPath) && confirmed is null)
            return Unavailable("final-run-evidence-inconsistent", "failed-lane-coverage", paths);
        foreach (var path in paths.Where(path => !firstRuns.Contains(path) && !passedReruns.Contains(path)))
        {
            try
            {
                var document = XDocument.Load(path);
                if (document.Root?.Name.LocalName != "TestRun")
                    return Unavailable("final-run-evidence-unreadable", "invalid-trx-root", [path]);
                fatal.AddRange(AcceptanceTrxFailureReader.Read(document, path).Failures
                    .Where(failure => AcceptanceTrxOutcomeTaxonomy.IsFatal(failure.Outcome) &&
                        ApparatusInfrastructureSignatures.Match(failure.Message, failure.StackTrace) is null)
                    .Select(failure => (failure.TestName ?? "", path)));
                if (!finalRuns.Contains(path))
                    passed.UnionWith(ReadPassingIdentities(document));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or ArgumentException or NotSupportedException)
            {
                return Unavailable("final-run-evidence-unreadable", ex.GetType().Name, [path]);
            }
        }

        var selected = new List<string>();
        var evidence = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var identity in fatal.GroupBy(row => row.Identity.Trim(), StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var trx = identity.Select(row => row.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var normalized = AcceptanceTrxTestIdentityResolver.NormalizeSelector(identity.Key);
            if ((confirmed is null || confirmed.Contains(normalized)) && (trx.Any(finalRuns.Contains) || !passed.Contains(normalized)))
            {
                selected.Add(identity.Key);
                evidence.Add(identity.Key, trx);
            }
            else
                dropped.Add(new(identity.Key, passed.Contains(normalized) ? "final-run-ambiguous" : "outside-failed-lane-coverage", trx));
        }
        var selection = MergeTrainPrefixBisection.SelectInput(selected, dropped, repetitions: 1);
        var pathsBySelector = evidence.ToLookup(pair => MergeTrainPrefixBisection.Selector(pair.Key),
            pair => pair.Value, StringComparer.Ordinal);
        return selection with
        {
            Dropped = selection.Dropped.Select(identity => identity.Reason == "unselectable-identity"
                ? identity with { TrxPaths = evidence[identity.Identity] } : identity).ToArray(),
            TrxPaths = selection.Tests.SelectMany(test => pathsBySelector[test]).SelectMany(trx => trx)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
        };

        M8.Input Unavailable(string reason, string detail, IEnumerable<string> references) =>
            new([], dropped, 1, new(reason, new Dictionary<string, string>
            {
                ["detail"] = detail, ["trx"] = string.Join(",", references), ["attemptId"] = attemptId ?? "",
                ["lanePlan"] = receipt.GateLanePlanPath ?? "", ["tree"] = receipt.Identity.TrainTreeRevision
            }));
    }

    private static string? OriginalTrxFileName(string retainedPath)
    {
        var fileName = Path.GetFileName(retainedPath);
        var separator = fileName.IndexOf('-');
        return separator >= 2 && fileName.AsSpan(0, separator).IndexOfAnyExceptInRange('0', '9') < 0
            ? fileName[(separator + 1)..] : null;
    }

    private static string? VerifierAttemptId(MergeTrainReceipt receipt) =>
        receipt.GateLanePlanPath is { } plan && plan.EndsWith(AcceptanceGateLanePlan.ArtifactSuffix, StringComparison.Ordinal)
            // The execution owner derives its attempt ID from ResultsPrefix. The train pass has a separate ID.
            ? Path.GetFileName(plan[..^AcceptanceGateLanePlan.ArtifactSuffix.Length]) : receipt.GateAttemptId;

    private static IEnumerable<string> ReadPassingIdentities(XDocument document)
    {
        var definitions = document.Descendants().Where(element => element.Name.LocalName == "UnitTest" &&
            element.Attribute("id") is not null).GroupBy(element => element.Attribute("id")!.Value, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var row in document.Descendants().Where(element => element.Name.LocalName == "UnitTestResult" &&
                     string.Equals(element.Attribute("outcome")?.Value?.Trim(), "Passed", StringComparison.OrdinalIgnoreCase)))
        {
            definitions.TryGetValue(row.Attribute("testId")?.Value ?? "", out var definition);
            if (AcceptanceTrxTestIdentityResolver.Resolve(row, definition) is { } identity)
                yield return AcceptanceTrxTestIdentityResolver.NormalizeSelector(identity);
        }
    }
}
