using Mcg.AgentOrchestrator.Core;
using FocusedEvidenceFilter = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.FocusedEvidenceFilter;
using FocusedEvidencePlannedCheck = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.FocusedEvidencePlannedCheck;
using AcceptanceManifestCheck = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;
using CheckBatchResult = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.CheckBatchResult;
using TokenKind = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.FocusedEvidenceTokenKind;
using static Mcg.AgentOrchestrator.Infrastructure.AcceptancePolicyShardPlanner;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class FocusedEvidenceOverflowPacker
{
    private const string HostIntegrationExclusion = "Category!=HostIntegration";

    internal sealed record ParallelPlan(string Request, int LaneCount, double SlowestSeconds);

    internal static ParallelPlan? PackParallel(
        string request, AcceptanceGateEngineSettings settings, string worktreePath,
        IClassDurationHistory history, out string reason, Func<string, FocusedEvidenceSourceIndex>? createIndex = null)
    {
        reason = "max-shards-1";
        if (settings.MaxConcurrentShards <= 1)
            return null;

        var sourceIndex = createIndex?.Invoke(worktreePath) ?? new FocusedEvidenceSourceIndex(worktreePath);
        reason = "unresolvable-selection";
        if (!FocusedEvidenceRequestResolver.TryBuildFocusedEvidenceChecks(request, settings, worktreePath,
                out var checks, out var coverage, out _, history, sourceIndex: sourceIndex) ||
            coverage.DroppedSelections is { Count: > 0 } || checks.Count == 0)
            return null;

        reason = "incompatible-checks";
        var project = checks[0].Project;
        if (project is null || checks.Any(check => check.Project != project ||
                !FocusedEvidenceLaneExecution.IsParallelFocusedEvidenceCheck(check) ||
                !AcceptanceCheckCommandBuilder.NeedsUnattendedHostIntegrationExclusion(check) ||
                check.FocusedEvidenceTokens.Count == 0 ||
                check.FocusedEvidenceTokens.Any(token => token.Kind != TokenKind.Class)))
            return null;

        var selectors = checks.SelectMany(check => check.FocusedEvidenceTokens)
            .DistinctBy(token => token.CanonicalToken, StringComparer.Ordinal).ToArray();
        var matches = checks.SelectMany(check => check.FocusedEvidenceMatchedClasses)
            .ToLookup(match => match.CanonicalToken, StringComparer.Ordinal);
        var observedClasses = new HashSet<string>(StringComparer.Ordinal);
        var weighted = new List<(string Filter, double Seconds)>(selectors.Length);
        var projectLabel = GoalAcceptanceVerifier.ProjectLabel(project);
        foreach (var token in selectors)
        {
            reason = "unmapped-or-overlapping-class";
            var names = matches[token.CanonicalToken].SelectMany(match => match.ClassNames)
                .Distinct(StringComparer.Ordinal).ToArray();
            if (names.Length == 0 || names.Any(name => !observedClasses.Add(name)))
                return null;

            reason = "history-incomplete";
            var seconds = FocusedEvidenceGroupCostModel.Sum(names.Select(name =>
                history.PredictSeconds(projectLabel + ":" + name)));
            if (seconds is not { } cost)
                return null;
            weighted.Add((token.CanonicalToken, cost));
        }

        reason = "single-check";
        if (weighted.Count < 2)
            return null;

        reason = "bounded-filter-overflow";
        var lanes = Enumerable.Range(0, Math.Min(settings.MaxConcurrentShards, weighted.Count))
            .Select(_ => new ParallelLane()).ToArray();
        foreach (var item in weighted.OrderByDescending(item => item.Seconds).ThenBy(item => item.Filter, StringComparer.Ordinal))
        {
            var lane = lanes.Where(lane => lane.Fits(item.Filter))
                .OrderBy(lane => lane.Seconds).ThenBy(lane => lane.Filters.Count).FirstOrDefault();
            if (lane is null)
                return null;
            lane.Add(item.Filter, item.Seconds);
        }

        // Make the runner's existing exclusion explicit in each request item. Compatible
        // positive-only items can merge, whereas these already executable filters stay separate.
        var populated = lanes.Where(lane => lane.Filters.Count > 0).ToArray();
        var packedRequest = string.Join("; ", populated.Select(lane => $"{project}:{lane.Filter}"));
        reason = "packed-selection-changed";
        if (!FocusedEvidenceRequestResolver.TryBuildFocusedEvidenceChecks(packedRequest, settings, worktreePath,
                out var packed, out var packedCoverage, out _, history, sourceIndex: sourceIndex) ||
            packedCoverage.DroppedSelections is { Count: > 0 } || packed.Count != populated.Length ||
            packed.Where((check, index) => check.Project != project ||
                !IsExplicitParallelLane(check) ||
                !populated[index].Filters.ToHashSet(StringComparer.Ordinal).SetEquals(
                    check.FocusedEvidenceTokens.Where(token => token.Kind == TokenKind.Class).Select(token => token.CanonicalToken)))
                .Any())
            return null;

        return new ParallelPlan(packedRequest, populated.Length, populated.Max(lane => lane.Seconds));
    }

    internal static bool IsExplicitParallelLane(GoalAcceptanceVerifier.AcceptanceManifestCheck check) =>
        FocusedEvidenceLaneExecution.IsParallelFocusedEvidenceCheck(check) &&
        check.FocusedEvidenceTokens.Any(token => token.CanonicalToken.Equals(HostIntegrationExclusion, StringComparison.Ordinal)) &&
        check.FocusedEvidenceTokens.All(token => token.Kind == TokenKind.Class ||
            token.CanonicalToken.Equals(HostIntegrationExclusion, StringComparison.Ordinal));

    private sealed class ParallelLane
    {
        private int _selectorLength;
        internal List<string> Filters { get; } = [];
        internal double Seconds { get; private set; }
        internal string Filter => $"({string.Join('|', Filters)})&{HostIntegrationExclusion}";

        internal bool Fits(string filter) => _selectorLength + filter.Length + (Filters.Count == 0 ? 0 : 1) +
            HostIntegrationExclusion.Length + 3 <= GoalAcceptanceVerifier.MaxFocusedEvidenceFilterLength;

        internal void Add(string filter, double seconds)
        {
            _selectorLength += filter.Length + (Filters.Count == 0 ? 0 : 1);
            Filters.Add(filter);
            Seconds += seconds;
        }
    }

    internal static IReadOnlyList<FocusedEvidencePlannedCheck> Pack(
        IReadOnlyList<(string Target, string Project, FocusedEvidenceFilter? Filter)> compatible,
        string project)
        => Pack(compatible, project, NoClassDurationHistory.Instance);

    internal static IReadOnlyList<FocusedEvidencePlannedCheck> Pack(
        IReadOnlyList<(string Target, string Project, FocusedEvidenceFilter? Filter)> compatible,
        string project, IClassDurationHistory history)
    {
        var legacy = PackLegacy(compatible, project);
        var model = new FocusedEvidenceGroupCostModel(project, compatible.SelectMany(item => item.Filter!.Tokens), history);
        var costs = compatible.Select(item => model.PredictSeconds(item.Filter!.Tokens)).ToArray();
        if (costs.Length == 0 || costs.Any(cost => cost is null)) return legacy;

        var boundary = Enumerable.Range(0, compatible.Count).Where(index =>
            compatible[index].Filter!.CanonicalText.Length >= GoalAcceptanceVerifier.MaxFocusedEvidenceFilterLength).ToArray();
        var groups = Enumerable.Range(0, legacy.Count - boundary.Length).Select(_ => new List<int>()).ToList();
        foreach (var index in Enumerable.Range(0, compatible.Count).Except(boundary)
                     .OrderByDescending(index => costs[index])
                     .ThenBy(index => compatible[index].Filter!.CanonicalText, StringComparer.Ordinal)
                     .ThenBy(index => compatible[index].Target, StringComparer.Ordinal))
        {
            var best = groups.Select((members, position) => new { Members = members, Position = position })
                .Where(group => CanonicalLength(group.Members.Append(index)) <= GoalAcceptanceVerifier.MaxFocusedEvidenceFilterLength)
                .OrderBy(group => group.Members.Sum(member => costs[member]!.Value))
                .ThenBy(group => group.Position).FirstOrDefault();
            if (best is null) groups.Add([index]);
            else best.Members.Add(index);
        }
        groups.AddRange(boundary.Select(index => new List<int> { index }));
        var balanced = groups.Where(group => group.Count > 0)
            // Reuse legacy construction, including member order and selection-filter identity.
            .Select(group => PackLegacy(group.Select(index => compatible[index]).ToArray(), project).Single())
            .OrderByDescending(Cost).ThenBy(check => check.Filter!.CanonicalText, StringComparer.Ordinal).ToArray();
        // Filter constraints can make LPT worse; preserve the legacy upper bound in that case.
        return balanced.Max(Cost) > legacy.Max(Cost) ? legacy : balanced;

        double Cost(FocusedEvidencePlannedCheck check) =>
            FocusedEvidenceGroupCostModel.Sum(check.SelectionFilters.Select(filter => model.PredictSeconds(filter.Tokens))) ?? double.MaxValue;

        int CanonicalLength(IEnumerable<int> members) => FocusedEvidenceRequestResolver.CanonicalLaunchFilter(members
            .SelectMany(index => compatible[index].Filter!.Tokens)
            .DistinctBy(token => token.CanonicalToken, StringComparer.Ordinal).ToArray()).Length;
    }

    private static IReadOnlyList<FocusedEvidencePlannedCheck> PackLegacy(
        IReadOnlyList<(string Target, string Project, FocusedEvidenceFilter? Filter)> compatible,
        string project)
    {
        var checks = new List<FocusedEvidencePlannedCheck>();
        var group = new List<(string Target, string Project, FocusedEvidenceFilter? Filter)>();
        foreach (var item in compatible
            .OrderBy(item => item.Filter!.CanonicalText, StringComparer.Ordinal)
            .ThenBy(item => item.Target, StringComparer.Ordinal))
        {
            var candidateTokens = group.Append(item)
                .SelectMany(member => member.Filter!.Tokens)
                .DistinctBy(token => token.CanonicalToken, StringComparer.Ordinal)
                .OrderBy(token => token.CanonicalToken, StringComparer.Ordinal)
                .ToArray();
            var candidateCanonical = FocusedEvidenceRequestResolver.CanonicalLaunchFilter(candidateTokens);
            if (group.Count > 0 &&
                (candidateCanonical.Length > GoalAcceptanceVerifier.MaxFocusedEvidenceFilterLength ||
                 item.Filter!.CanonicalText.Length >= GoalAcceptanceVerifier.MaxFocusedEvidenceFilterLength))
            {
                AddGroup();
            }

            group.Add(item);
            // Boundary-sized items stay whole and occupy their own check.
            if (item.Filter!.CanonicalText.Length >= GoalAcceptanceVerifier.MaxFocusedEvidenceFilterLength)
            {
                AddGroup();
            }
        }

        if (group.Count > 0)
        {
            AddGroup();
        }

        return checks;

        void AddGroup()
        {
            if (group.Count == 1)
            {
                var item = group[0];
                checks.Add(new FocusedEvidencePlannedCheck(
                    [item.Target], item.Project, item.Filter, [item.Filter!]));
            }
            else
            {
                var groupTokens = group
                    .SelectMany(item => item.Filter!.Tokens)
                    .DistinctBy(token => token.CanonicalToken, StringComparer.Ordinal)
                    .OrderBy(token => token.CanonicalToken, StringComparer.Ordinal)
                    .ToArray();
                checks.Add(new FocusedEvidencePlannedCheck(
                    group.Select(item => item.Target).Distinct(StringComparer.Ordinal).ToArray(),
                    project,
                    new FocusedEvidenceFilter(
                        string.Join("; ", group.Select(item => item.Target)),
                        FocusedEvidenceRequestResolver.CanonicalLaunchFilter(groupTokens),
                        groupTokens),
                    group.Select(item => item.Filter!).ToArray()));
            }

            group.Clear();
        }
    }
}

internal static class FocusedEvidenceLaneExecution
{
    internal static async Task<RemoteFirstFocusedEvidence.Outcome> RunFocusedEvidenceChecksAsync(
        GoalAcceptanceVerifier verifier,
        AcceptanceFocusedRunBinding? binding,
        string worktreePath,
        IReadOnlyList<AcceptanceManifestCheck> focusedChecks,
        GoalId? goalId,
        int? stableSlotIndex,
        DotnetBuildEnvironmentLease? stableSlotLease,
        DotnetBuildEnvironment? executionEnvironment,
        CancellationToken cancellationToken,
        bool continueAfterFailure,
        IAcceptanceRunExecutionContext? executionOwner,
        GoalId? remoteRoutingGoalId,
        Action releaseExecutionLock)
    {
        var explicitLanes = focusedChecks.Count > 1 && focusedChecks.All(FocusedEvidenceOverflowPacker.IsExplicitParallelLane);
        var sharedProject = explicitLanes && focusedChecks.All(check => check.Project == focusedChecks[0].Project);
        var dotnetTestBuildPhase = sharedProject
            ? new DotnetTestBuildPhase(AcceptanceCheckCommandBuilder.BuildDotnetTestBuildArguments(focusedChecks[0]), cachePlan: null)
            : AcceptanceDotnetBuildPhase.WithoutAnalyzers(verifier.CreateDotnetTestBuildPhase(
                worktreePath, focusedChecks, changedFiles: null, PolicyShardPlan.NotApplicable("focused evidence")));
        dotnetTestBuildPhase.BuildEnvironment = executionEnvironment ?? binding?.Environment;
        var overrides = verifier.TestOverrides;
        var shardCoreBudget =
            overrides.ResolveShardCoreBudgetForTests?.Invoke() ?? Math.Max(1, Environment.ProcessorCount / 2);
        // Explicit lanes already have their own width and bypass the machine cap.
        var shardConcurrencyBudget = AcceptanceShardConcurrencyBudget.Resolve(
            verifier.EngineSettings.MaxConcurrentShards,
            explicitLanes ? int.MaxValue : shardCoreBudget,
            AcceptanceShardConcurrencyBudget.HalfHostFromEnvironment());

        async Task<IReadOnlyList<AcceptanceCheckResult>> RunLocal(IReadOnlyList<AcceptanceManifestCheck> checks) =>
            (await verifier.RunCheckBatchAsync(checks, cacheContext: null, worktreePath, goalId, stableSlotIndex, stableSlotLease,
                dotnetTestBuildPhase, shardConcurrencyBudget, cancellationToken, continueAfterFailure || explicitLanes,
                executionOwner).ConfigureAwait(false)).Results;

        if (explicitLanes)
            return new(await RunLocal(focusedChecks).ConfigureAwait(false));

        return await FocusedEvidenceExecution.RunRoutedChecksAsync(
            binding, focusedChecks, goalId, remoteRoutingGoalId, executionOwner,
            RunLocal,
            (routingGoalId, owner) => RemoteFocusedEvidenceShadow.Start(
                overrides, verifier.WaitTimeProvider, worktreePath, focusedChecks, routingGoalId, owner, cancellationToken),
            (routingGoalId, owner, runLocal) => RemoteFirstFocusedEvidence.RunAsync(
                overrides, verifier.WaitTimeProvider, worktreePath, focusedChecks, routingGoalId, owner, continueAfterFailure, runLocal,
                cancellationToken, releaseExecutionLock,
                runTakeoverLocal: async (check, token, claim, superseded) => (await verifier.RunCheckWithPartitionVerdictCacheAsync(
                    check, null, worktreePath, goalId, stableSlotIndex, stableSlotLease, dotnetTestBuildPhase, token,
                    claimExecution: claim, executionSuperseded: superseded).ConfigureAwait(false)).Result)).ConfigureAwait(false);
    }

    internal static bool IsParallelFocusedEvidenceCheck(AcceptanceManifestCheck check) =>
        check.Type.Equals("dotnet-test", StringComparison.OrdinalIgnoreCase) &&
        AcceptanceCheckCommandBuilder.UsesMicrosoftTestingPlatform(check) &&
        !GoalAcceptanceVerifier.TryGetInfrastructurePartitionId(check, out _, out _);

    internal static async Task<CheckBatchResult> RunParallelFocusedEvidenceBatchAsync(
        GoalAcceptanceVerifier verifier,
        string resultsPrefix,
        IReadOnlyList<AcceptanceManifestCheck> checks,
        string worktreePath,
        GoalId? goalId,
        int? stableSlotIndex,
        DotnetBuildEnvironmentLease? stableSlotLease,
        DotnetTestBuildPhase? buildPhase,
        int budget,
        CancellationToken cancellationToken)
    {
        buildPhase ??= AcceptanceDotnetBuildPhase.WithoutAnalyzers(verifier.CreateDotnetTestBuildPhase(
            worktreePath, checks, changedFiles: null, PolicyShardPlan.NotApplicable("focused evidence")));
        var batchDirectory = Path.Combine(Path.GetDirectoryName(resultsPrefix)!, $"lanes-{Guid.NewGuid():N}");
        var groups = AcceptanceDotnetTestBatchScheduler.Group(checks, _ => false);
        var parts = await AcceptanceDotnetTestBatchScheduler.RunAsync(groups, budget, buildPhase.BuildCompleted.Task,
            () => buildPhase.Run?.Result.Passed == true,
            static () => false,
            static (_, _, _) => throw new InvalidOperationException("A focused evidence batch cannot contain acceptance partitions."),
            async (check, token) =>
            {
                var laneDirectory = Path.Combine(batchDirectory, Guid.NewGuid().ToString("N")[..12]);
                var result = await verifier.RunCheckWithPartitionVerdictCacheAsync(check, null, worktreePath, goalId,
                    stableSlotIndex, stableSlotLease, buildPhase, token, focusedLaneDirectory: laneDirectory).ConfigureAwait(false);
                return (new CheckBatchResult([result.Result], result.Retried), false);
            }, cancellationToken, exclusiveResourceKeys: check => check.ExclusiveResourceKeys).ConfigureAwait(false);
        return new CheckBatchResult(parts.SelectMany(part => part.Results).ToArray(), parts.Any(part => part.Retried));
    }

    internal static IReadOnlyDictionary<string, string?> CreateLaneTempEnvironment(string laneDirectory)
    {
        var temp = Directory.CreateDirectory(Path.Combine(laneDirectory, "tmp")).FullName;
        return new Dictionary<string, string?> { ["TEMP"] = temp, ["TMP"] = temp, ["TMPDIR"] = temp };
    }
}
