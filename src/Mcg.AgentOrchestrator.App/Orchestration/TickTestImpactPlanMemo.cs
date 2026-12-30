using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using PlanningAttempt = Mcg.AgentOrchestrator.App.Orchestration.PreTesterTestImpactPlanAttemptCoordinator;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Stores the planner's inputs and result before any manifest, target-home, or evidence scoping.
internal sealed class TickTestImpactPlanMemo(
    Func<RepositoryChangeSummary, string, RepositoryTestImpactPlan>? planner = null,
    Func<string, IReadOnlyList<string>, RepositoryRecheckTestSelection>? selector = null)
{
    internal sealed record Candidate(string WorktreePath, string Head, string MainRevision, string MergeBase)
    {
        internal static Candidate? Read(string worktreePath, string integrationBranch, string? mergeBase = null)
        {
            var head = ConductorDriver.TryResolveGitHead(worktreePath);
            if (head is null ||
                !GitRevisionReader.Shared.TryResolve(worktreePath, $"refs/heads/{integrationBranch}", out var mainRevision))
                return null;
            if (mergeBase is null &&
                !CandidateMergeBaseResolver.TryResolve(worktreePath, integrationBranch, out mergeBase))
                return null;
            return new(worktreePath, head, mainRevision, mergeBase);
        }
    }

    private readonly record struct Key(Candidate Candidate, string Inputs);
    // Match the directory exclusions in FileSystemTestClassDeclarationReader.
    private static readonly HashSet<string> GeneratedSourceDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "artifacts", ".scratch"
    };
    private readonly Dictionary<Key, RepositoryTestImpactPlan> _plans = new();
    private readonly Dictionary<Key, RepositoryRecheckTestSelection> _reverseSelections = new();
    private Action<PlanRequest>? _captureUnchangedCandidateRequest;

    internal sealed record PlanRequest(PlanningAttempt.AttemptKey AttemptKey, string IntegrationBranch,
        RepositoryChangeSummary Summary)
    {
        internal bool MatchesCurrentCandidate() =>
            Candidate.Read(AttemptKey.Candidate.WorktreePath, IntegrationBranch) == AttemptKey.Candidate &&
            CanReuse(AttemptKey.Candidate, Summary.Files.Select(file => file.Path));
    }

    internal static IDisposable ActivateForTick(TickTestImpactPlanMemo memo, Action<TickTestImpactPlanMemo?> setCurrent)
    {
        setCurrent(memo);
        return new Lifetime(setCurrent);
    }

    private sealed class Lifetime(Action<TickTestImpactPlanMemo?> setCurrent) : IDisposable
    {
        private Action<TickTestImpactPlanMemo?>? _setCurrent = setCurrent;

        public void Dispose()
        {
            var clear = _setCurrent;
            _setCurrent = null;
            clear?.Invoke(null);
        }
    }

    internal T ResolveCandidateIdentity<T>(Func<T> resolve) =>
        GoalWorktrees.WithCandidateImpactPlanner(ReadCandidatePlan, resolve);

    private RepositoryTestImpactPlan? ReadCandidatePlan(
        string path, string integrationBranch, string mergeBase, RepositoryChangeSummary summary)
    {
        var candidate = Candidate.Read(path, integrationBranch, mergeBase);
        if (_captureUnchangedCandidateRequest is not { } capture)
            return candidate is null ? null : Plan(candidate, summary);
        if (candidate is not null && CanReuse(candidate, summary.Files.Select(file => file.Path)))
        {
            var inputs = JsonSerializer.Serialize(summary);
            if (ReadMemo(_plans, new(candidate, inputs)) is { } cached)
                return cached;
            capture(new(new(candidate, inputs, null), integrationBranch, summary));
        }
        throw new UnchangedCandidatePlanProbeStopped();
    }

    // The identity path catches the probe exception before it can publish a manifest identity.
    internal PlanRequest? CaptureUnchangedCandidatePlan(Action probe)
    {
        PlanRequest? request = null;
        _captureUnchangedCandidateRequest = captured => request = captured;
        try { probe(); }
        catch (UnchangedCandidatePlanProbeStopped) { }
        finally { _captureUnchangedCandidateRequest = null; }
        return request;
    }

    internal PlanRequest? GetUnchangedCandidatePlanRequest(Candidate candidate, string integrationBranch,
        RepositoryChangeSummary summary)
    {
        var inputs = JsonSerializer.Serialize(summary);
        return ReadMemo(_plans, new(candidate, inputs)) is null && CanReuse(candidate, summary.Files.Select(file => file.Path))
            ? new(new(candidate, inputs, null), integrationBranch, summary) : null;
    }

    internal void SeedUnchangedCandidatePlan(PlanningAttempt.AttemptKey key, RepositoryTestImpactPlan plan) =>
        GetOrCompute(_plans, new(key.Candidate, key.SummaryJson!), () => Freeze(plan));

    private sealed class UnchangedCandidatePlanProbeStopped : Exception { }

    internal static (string? TreeSha, string? ManifestIdentity) ResolvePreReviewRecordedCandidateIdentity(
        TickTestImpactPlanMemo? memo, string? executionDirectory, GoalId goalId, string candidateSha,
        string integrationBranch, string? projectHomeDirectory, string? executedManifestIdentity)
    {
        (string? TreeSha, string? ManifestIdentity) Resolve() => PreReviewEvidenceReceipts.ResolveRecordedCandidateIdentity(
            executionDirectory, goalId, candidateSha, integrationBranch, projectHomeDirectory, executedManifestIdentity);

        return memo is null ? Resolve() : ManifestScopedImpactPlan.WithRawPlanner(
            (summary, root) => Candidate.Read(root, integrationBranch) is { } candidate &&
                string.Equals(candidate.Head, candidateSha, StringComparison.OrdinalIgnoreCase)
                ? memo.Plan(candidate, summary) : null, Resolve);
    }

    internal static (PreTesterGuardSelections Guards, DeveloperDeferredTestSelection Selection, bool Abandoned) CreateGuardRequest(
        TickTestImpactPlanMemo? memo, string? integrationBranch, PreTesterChangedFileGuardClasses cache,
        string worktreePath, IReadOnlyList<string> changedPaths, string mainRevision,
        DeveloperDeferredTestSelection declaration, AcceptanceGateEngineSettings settings, PreTesterEvidenceEntry? prior,
        Func<FindingEvidenceSelection, string> format, Action<PreTesterEvidenceEntry, string> record,
        PreTesterReverseDependencyObservation.Tick? resolverTick, PreTesterReverseDependencyObservation.Boundary? resolverBoundary)
    {
        if (memo is null || integrationBranch is null || Candidate.Read(worktreePath, integrationBranch, mainRevision) is not { } candidate)
            return PreTesterGuardSelections.CreateForRequest(cache, worktreePath, changedPaths, mainRevision, declaration,
                settings, prior, format, record, resolverTick, resolverBoundary);

        return CreateGuardRequestWithPlanning(cache, worktreePath, changedPaths, mainRevision, declaration, settings, prior,
            format, record, resolverTick, resolverBoundary,
            (summary, root) => string.Equals(root, worktreePath, StringComparison.Ordinal) ? memo.Plan(candidate, summary) : null,
            (_, paths) => memo.SelectReverseDependents(candidate, paths));
    }

    internal static (PreTesterGuardSelections Guards, DeveloperDeferredTestSelection Selection, bool Abandoned)?
        CreateGuardRequestOrPending(PlanningAttempt? attempts, TickTestImpactPlanMemo? memo, string? integrationBranch,
        PreTesterChangedFileGuardClasses cache, string worktreePath, IReadOnlyList<string> changedPaths, string mainRevision,
        string candidateSha, DeveloperDeferredTestSelection declaration, AcceptanceGateEngineSettings settings,
        PreTesterEvidenceEntry? prior, Func<FindingEvidenceSelection, string> format, Action<PreTesterEvidenceEntry, string> record,
        PreTesterReverseDependencyObservation.Tick? resolverTick, PreTesterReverseDependencyObservation.Boundary? resolverBoundary,
        out string? holdReason) =>
        CreateGuardRequestOrPending(attempts, memo, integrationBranch, cache, worktreePath, changedPaths, mainRevision,
            candidateSha, declaration, settings, prior, format, record, resolverTick, resolverBoundary, out holdReason, out _);

    internal sealed record PlanningHoldContext(PlanningAttempt.AttemptKey Key, PlanningAttempt.Observation Observation,
        string[] Inputs);

    internal static (PreTesterGuardSelections Guards, DeveloperDeferredTestSelection Selection, bool Abandoned)?
        CreateGuardRequestOrPending(PlanningAttempt? attempts, TickTestImpactPlanMemo? memo, string? integrationBranch,
        PreTesterChangedFileGuardClasses cache, string worktreePath, IReadOnlyList<string> changedPaths, string mainRevision,
        string candidateSha, DeveloperDeferredTestSelection declaration, AcceptanceGateEngineSettings settings,
        PreTesterEvidenceEntry? prior, Func<FindingEvidenceSelection, string> format, Action<PreTesterEvidenceEntry, string> record,
        PreTesterReverseDependencyObservation.Tick? resolverTick, PreTesterReverseDependencyObservation.Boundary? resolverBoundary,
        out string? holdReason, out PlanningHoldContext? planningContext)
    {
        planningContext = null;
        holdReason = null;
        if (attempts is null || integrationBranch is null)
            return Inline();
        var candidate = Candidate.Read(worktreePath, integrationBranch, mainRevision);
        if (candidate is null || !string.Equals(candidate.Head, candidateSha, StringComparison.OrdinalIgnoreCase))
        {
            holdReason = $"PRE_TESTER_PLANNING_FAILED: candidate_sha={candidateSha}; could not verify the candidate revisions";
            return null;
        }

        // These are the inputs passed to the raw callbacks by the coupled-class and reverse-dependency guards.
        var summary = settings.DeclaredDotnetTestChecks.Count != 0 && changedPaths.Count != 0
            ? RepositoryChangeClassifier.Classify(changedPaths.Select(PreTesterChangedFileGuardClasses.Normalize)
                .Distinct(StringComparer.OrdinalIgnoreCase)) : null;
        var paths = PreTesterReverseDependencySelections.ShippingSourcePaths(changedPaths);
        var summaryJson = summary is null ? null : JsonSerializer.Serialize(summary);
        var pathsJson = paths.Length != 0 && paths.All(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(Path.Combine(worktreePath, path))) ? JsonSerializer.Serialize(paths) : null;
        if (summaryJson is null && pathsJson is null)
            return Inline();
        var inputs = (summary?.Files.Select(file => file.Path) ?? []).Concat(paths).ToArray();
        if (!CanReuse(candidate, inputs))
            return Inline();

        memo ??= new();
        var planKey = new Key(candidate, summaryJson ?? string.Empty);
        var reverseKey = new Key(candidate, pathsJson ?? string.Empty);
        var plan = summaryJson is null ? null : ReadMemo(memo._plans, planKey);
        var selection = pathsJson is null ? null : ReadMemo(memo._reverseSelections, reverseKey);
        PlanningAttempt.StoredResult? stored = null;
        if ((summaryJson is not null && plan is null) || (pathsJson is not null && selection is null))
        {
            var key = new PlanningAttempt.AttemptKey(candidate, summaryJson, pathsJson);
            var observation = attempts.Observe(key);
            planningContext = new(key, observation, inputs);
            if (observation.Status != PlanningAttempt.State.Completed)
            {
                var marker = observation.Status == PlanningAttempt.State.Pending
                    ? "PRE_TESTER_PLANNING_PENDING" : "PRE_TESTER_PLANNING_FAILED";
                holdReason = $"{marker}: candidate_sha={candidateSha}; attempt={key.Hash}; {observation.Detail}";
                return null;
            }
            if (!CanReuse(candidate, inputs))
            {
                holdReason = $"PRE_TESTER_PLANNING_FAILED: candidate_sha={candidateSha}; planning inputs changed before use";
                return null;
            }
            stored = observation.Result!;
            if (plan is null && stored.Plan?.Value is { } storedPlan)
                plan = GetOrCompute(memo._plans, planKey, () => Freeze(storedPlan.Restore()));
            if (selection is null && stored.ReverseSelection?.Value is { } storedSelection)
                selection = GetOrCompute(memo._reverseSelections, reverseKey, () => Freeze(storedSelection));
        }

        try
        {
            return CreateGuardRequestWithPlanning(cache, worktreePath, changedPaths, mainRevision, declaration, settings, prior,
                format, record, resolverTick, resolverBoundary,
                (request, root) => root == worktreePath && JsonSerializer.Serialize(request) == summaryJson
                    ? plan ?? stored!.Plan!.Read().Restore() : throw new PlanningInputMismatchException(),
                (root, request) => root == worktreePath && JsonSerializer.Serialize(request) == pathsJson
                    ? selection ?? stored!.ReverseSelection!.Read() : throw new PlanningInputMismatchException());
        }
        catch (PlanningInputMismatchException)
        {
            holdReason = $"PRE_TESTER_PLANNING_FAILED: candidate_sha={candidateSha}; guard planning inputs no longer match";
            return null;
        }

        (PreTesterGuardSelections, DeveloperDeferredTestSelection, bool) Inline() =>
            CreateGuardRequest(memo, integrationBranch, cache, worktreePath, changedPaths, mainRevision, declaration,
                settings, prior, format, record, resolverTick, resolverBoundary);
    }

    private sealed class PlanningInputMismatchException : Exception { }

    private static (PreTesterGuardSelections Guards, DeveloperDeferredTestSelection Selection, bool Abandoned)
        CreateGuardRequestWithPlanning(PreTesterChangedFileGuardClasses cache,
        string worktreePath, IReadOnlyList<string> changedPaths, string mainRevision,
        DeveloperDeferredTestSelection declaration, AcceptanceGateEngineSettings settings, PreTesterEvidenceEntry? prior,
        Func<FindingEvidenceSelection, string> format, Action<PreTesterEvidenceEntry, string> record,
        PreTesterReverseDependencyObservation.Tick? resolverTick, PreTesterReverseDependencyObservation.Boundary? resolverBoundary,
        Func<RepositoryChangeSummary, string, RepositoryTestImpactPlan?> readPlan,
        Func<string, IReadOnlyList<string>, RepositoryRecheckTestSelection> selectReverseDependents)
    {
        PreTesterGuardSelections CreateForPrior(PreTesterEvidenceEntry? entry) => ManifestScopedImpactPlan.WithRawPlanner(
            readPlan,
            () => PreTesterGuardSelections.Create(cache, worktreePath, changedPaths, mainRevision, settings: settings,
                priorSelections: entry?.Outcome == "started" ? entry.Selections : null,
                reverseDependencySelector: selectReverseDependents,
                resolverTick: resolverTick, resolverBoundary: resolverBoundary));

        var guards = CreateForPrior(prior);
        var augmented = guards.Augment(declaration, settings, prior, format);
        var abandoned = false;
        if (prior?.Outcome == "started")
            augmented = PreTesterGuardSelections.ReconcileStarted(prior, augmented.Selections, augmented.NotRun,
                format, PreTesterStartedEvidence.DriftProgress(prior.ReceiptId), record,
                () =>
                {
                    guards = CreateForPrior(null);
                    return guards.Augment(declaration, settings, null, format);
                }, out abandoned);
        return (guards, augmented, abandoned);
    }

    internal RepositoryTestImpactPlan Plan(Candidate candidate, RepositoryChangeSummary summary)
    {
        RepositoryTestImpactPlan Compute() => (planner ?? RepositoryTestImpactPlanner.Plan)(summary, candidate.WorktreePath);
        if (!CanReuse(candidate, summary.Files.Select(file => file.Path)))
            return Compute();

        return GetOrCompute(_plans, new(candidate, JsonSerializer.Serialize(summary)), () => Freeze(Compute()));
    }

    internal RepositoryRecheckTestSelection SelectReverseDependents(Candidate candidate, IReadOnlyList<string> paths)
    {
        RepositoryRecheckTestSelection Compute() => (selector ?? RepositoryRecheckTestSelection.Read)(candidate.WorktreePath, paths);
        if (!CanReuse(candidate, paths))
            return Compute();

        return GetOrCompute(_reverseSelections, new(candidate, JsonSerializer.Serialize(paths)), () => Freeze(Compute()));
    }

    private static RepositoryTestImpactPlan Freeze(RepositoryTestImpactPlan plan) => plan with
    {
        Checks = Array.AsReadOnly(plan.Checks.Select(check => check with
        {
            Command = Array.AsReadOnly(check.Command.ToArray()),
            TestClassSelections = check.TestClassSelections is { } classes
                ? Array.AsReadOnly(classes.ToArray()) : null,
            ChangedTestClasses = Array.AsReadOnly(check.ChangedTestClasses.ToArray())
        }).ToArray())
    };

    private static RepositoryRecheckTestSelection Freeze(RepositoryRecheckTestSelection selection) =>
        selection with { TestClasses = Array.AsReadOnly(selection.TestClasses.ToArray()) };

    internal static bool CanReuse(Candidate candidate, IEnumerable<string> paths) =>
        CanReuse(candidate, paths, Environment.GetEnvironmentVariable);

    internal static bool CanReuse(Candidate candidate, IEnumerable<string> paths, Func<string, string?> environment)
    {
        var changedPaths = paths.Select(path => path.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (PlanMemoDeclineReporter.TryInspect(candidate.WorktreePath, changedPaths, environment, out var inspection, out var deadline))
        {
            return !inspection.IsDirty &&
                !HasIgnoredPlanningInputs(candidate.WorktreePath, string.Join('\0', inspection.IgnoredFiles), changedPaths) &&
                string.Equals(inspection.Head, candidate.Head, StringComparison.Ordinal);
        }

        return deadline is null && CanReuseWithGit(candidate, changedPaths);
    }

    private static bool CanReuseWithGit(Candidate candidate, HashSet<string> changedPaths)
    {
        // Git's clean status omits ignored files. The planners also inspect project/source
        // files and the presence of changed paths on disk.
        if (GitCli.IsWorktreeDirty(candidate.WorktreePath))
            return false;
        var ignored = GitCli.RunWithRawUtf8Output(candidate.WorktreePath,
            ["--icase-pathspecs", "ls-files", "--others", "--ignored", "--exclude-standard", "-z", "--",
                "*.cs", "*.csproj", .. changedPaths.Select(path => $":(literal){path}")]);
        return ignored.ProcessStarted && !ignored.DrainTimedOut && ignored.ExitCode == 0 &&
            !HasIgnoredPlanningInputs(candidate.WorktreePath, ignored.Output, changedPaths) &&
            string.Equals(ConductorDriver.TryResolveGitHead(candidate.WorktreePath), candidate.Head, StringComparison.Ordinal);
    }

    private static T? ReadMemo<T>(Dictionary<Key, T> values, Key key) where T : class
    {
        lock (values)
            return values.GetValueOrDefault(key);
    }

    internal static bool HasIgnoredPlanningInputs(string worktreePath, string ignoredPaths, HashSet<string> changedPaths)
    {
        if (ignoredPaths.Length == 0)
            return false;

        var inspectedDirectories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in ignoredPaths.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (changedPaths.Contains(path) || !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                return true;

            var segments = path.Split('/');
            var generated = Array.FindIndex(segments, 0, segments.Length - 1, GeneratedSourceDirectories.Contains);
            if (generated < 0)
                return true;

            // Source exclusions are relative to each project. A project rooted inside an
            // excluded directory can still read these files, so retain the reuse guard.
            for (var depth = segments.Length - 1; depth > generated; depth--)
            {
                var directory = Path.Combine(worktreePath, string.Join("/", segments, 0, depth));
                try
                {
                    if (inspectedDirectories.Add(directory) && Directory.EnumerateFiles(directory, "*.csproj").Any())
                        return true;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static T GetOrCompute<T>(Dictionary<Key, T> values, Key key, Func<T> compute)
    {
        lock (values)
        {
            if (!values.TryGetValue(key, out var value))
            {
                value = compute();
                values.Add(key, value);
            }
            return value;
        }
    }
}
