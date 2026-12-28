using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using AcceptanceManifestCheck = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;
using static Mcg.AgentOrchestrator.App.Orchestration.GateTestObligationEvaluator;
using static Mcg.AgentOrchestrator.App.Orchestration.ProspectiveEvidenceGateResolver;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class GateTestObligationTraitExclusionFollow
{
    internal sealed record TraitExclusion(string Selector, IReadOnlyList<string> Reasons);

    private static readonly JsonSerializerOptions CheckJsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly (string Key, string Value)[] KnownExclusions =
        [("Category", "HostIntegration"), ("Category", "AcceptanceOptIn"), ("Category", "FullVerificationOnly")];

    internal static Result Follow(Result result, IReadOnlyList<Source> sources,
        string orchestratorDirectory, string candidateSha, GoalId goalId, string? repositoryDirectory)
    {
        if (result.Outcome != Outcome.SelectorNotFound) return result;
        var source = sources.FirstOrDefault(item => item.Id == result.SourceId);
        if (source is null) return result;
        // A carried grouped receipt cannot establish declarations for a different candidate.
        var revision = source.CandidateRevision ?? candidateSha;
        if (revision.Length is not (40 or 64) || !revision.All(Uri.IsHexDigit) ||
            !string.Equals(revision, candidateSha, StringComparison.OrdinalIgnoreCase)) return result;

        var (evidence, pending, _) = ReadSelectorEvidence(result.Obligation.Selectors, source, orchestratorDirectory);
        var candidates = evidence.Where(item => result.Selectors.Contains(item.Selector, StringComparer.Ordinal) &&
            item.Passed + item.Failed + item.Superseded + item.Skipped == 0 && item.AmbiguousClassNames is null)
            .Select(item => item.Selector).ToArray();
        if (candidates.Length == 0) return result;

        var projectDirectory = Path.GetDirectoryName(orchestratorDirectory);
        string?[] repositories = [source.WorktreeRoot, repositoryDirectory,
            DeclaredTestIdentityPaths.CandidateRoot(projectDirectory, goalId), projectDirectory];
        var proven = ReadCandidateExclusions(revision, repositories, source.Checks, candidates);
        if (proven.Count == 0) return result;

        var excluded = proven.Select(item => item.Selector).ToHashSet(StringComparer.Ordinal);
        var graded = Grade(result.Obligation, source.Id, evidence.Where(item =>
            !excluded.Contains(item.Selector) && !pending.Contains(item.Selector)).ToArray());
        if (graded.Outcome == Outcome.Satisfied)
            return pending.Count == 0
                ? result with { Outcome = Outcome.TraitExcluded, TraitExclusions = proven }
                : result with { Outcome = Outcome.Pending,
                    Selectors = result.Obligation.Selectors.Where(pending.Contains).ToArray(), TraitExclusions = proven };

        return result with { Outcome = graded.Outcome, Selectors = graded.Selectors, TraitExclusions = proven };
    }

    private static IReadOnlyList<TraitExclusion> ReadCandidateExclusions(string revision,
        IReadOnlyList<string?> repositories, GateCheckOutcomes? sourceChecks, string[] candidates)
    {
        foreach (var repository in repositories.Where(Directory.Exists).Distinct(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
        {
            try
            {
                using var objects = new GitObjectBatchSession(repository!);
                var (commitId, treeId) = objects.ReadCommit(revision);
                if (!string.Equals(commitId, revision, StringComparison.OrdinalIgnoreCase)) continue;
                var checks = sourceChecks ?? ReadCandidateChecks(objects, treeId);
                if (checks?.EngineSettings is not { } settings) return [];
                var selectors = candidates.Where(selector => GateCheckSelectorMatcher.Grade(selector, checks) ==
                    GateCheckSelectorMatcher.Outcome.NotApplicable).ToArray();
                if (selectors.Length == 0) return [];
                var projects = ReadProjectExclusions(checks, settings);
                return projects is null ? [] : ProveCandidateExclusions(objects, treeId, projects, selectors);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                InvalidOperationException or ArgumentException or NotSupportedException or JsonException)
            {
                // An unavailable snapshot cannot establish exclusion. Another repository may hold its objects.
            }
        }
        return [];
    }

    private static GateCheckOutcomes? ReadCandidateChecks(GitObjectBatchSession objects, string treeId)
    {
        var config = FindTree(objects, treeId, ["config"]);
        if (config is null || !objects.ReadTree(config).TryGetValue("acceptance-manifest.json", out var manifest) ||
            manifest.IsTree) return null;
        using var document = JsonDocument.Parse(objects.DecodeBlob(objects.ReadBlob(manifest.Id)));
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("checks", out var checks)) return null;
        var declared = checks.Deserialize<GoalAcceptanceVerifier.AcceptanceManifestCheck[]>(CheckJsonOptions);
        if (declared is null || declared.Any(check => check is null || check.Arguments is null ||
            check.Arguments.Any(argument => argument is null))) return null;
        return new(declared, new Dictionary<string, bool>(StringComparer.Ordinal), false,
            ReadManifestEngineSettings(document.RootElement));
    }

    private static Dictionary<string, (string Key, string Value)[]>? ReadProjectExclusions(GateCheckOutcomes checks,
        AcceptanceGateEngineSettings settings)
    {
        var projects = new Dictionary<string, (string Key, string Value)[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var check in checks.Declared.Where(check =>
            string.Equals(check.Type, "dotnet-test", StringComparison.OrdinalIgnoreCase)))
        {
            // A solution or implicit project does not identify a bounded source scope.
            if (string.IsNullOrWhiteSpace(check.Project) ||
                !check.Project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) return null;
            var exclusions = ReadCheckExclusions(check, settings);
            if (exclusions is null) return null;
            var project = check.Project.Replace('\\', '/');
            // A second invocation of the same project can run anything it did not exclude.
            projects[project] = projects.TryGetValue(project, out var previous)
                ? previous.Intersect(exclusions).ToArray() : exclusions;
        }
        return projects.Values.Any(exclusions => exclusions.Length > 0) ? projects : null;
    }

    internal static (string Key, string Value)[]? ReadCheckExclusions(AcceptanceManifestCheck check,
        AcceptanceGateEngineSettings settings)
    {
        if (AcceptanceCheckCommandBuilder.UsesMicrosoftTestingPlatform(check))
        {
            var arguments = new List<string>();
            if (settings.HasMtpInvocation(check.Project!))
                arguments.AddRange(settings.ResolveMtpInvocation(check.Project!).Arguments.Skip(1));
            var filter = AcceptanceCheckCommandBuilder.ExtractMtpCompatibleArguments(check.Arguments, arguments);
            if (check.FocusedEvidenceTokens.Count > 0 ||
                arguments.Any(argument => argument.StartsWith("--filter-query", StringComparison.OrdinalIgnoreCase))) return null;
            if (!string.IsNullOrWhiteSpace(filter))
                arguments.AddRange(AcceptanceCheckCommandBuilder.TranslateMtpFilter(filter));

            // Mirror the exclusions used by unattended structural discovery.
            var unattendedDiscovery = settings.EnforceStructuralCoverage && string.IsNullOrWhiteSpace(filter) &&
                !arguments.Any(argument => argument.StartsWith("--filter-", StringComparison.OrdinalIgnoreCase));
            if (unattendedDiscovery && settings.BalancedLanePool is { } pool &&
                AcceptancePolicyShardPlanner.IsBroadInfrastructureTestCheck(check))
                arguments.AddRange(pool.TraitExclusions.SelectMany(AcceptanceCheckCommandBuilder.TranslateResolvedLaneFilter));
            return KnownExclusions.Where(exclusion =>
                AcceptanceCheckCommandBuilder.HasMtpTraitExclusion(arguments, $"{exclusion.Key}={exclusion.Value}") ||
                (exclusion.Value == "HostIntegration" &&
                    AcceptanceCheckCommandBuilder.NeedsUnattendedHostIntegrationExclusion(check)) ||
                (exclusion.Value == "AcceptanceOptIn" && unattendedDiscovery)).ToArray();
        }

        if (!AcceptanceCheckCommandBuilder.UsesVstestRunner(check) ||
            check.Arguments.Any(argument => argument.StartsWith("--filter=", StringComparison.OrdinalIgnoreCase))) return null;
        var vstestArguments = AcceptanceCheckCommandBuilder.BuildDotnetTestArguments(check);
        var vstestFilter = AcceptanceCheckCommandBuilder.ExtractFilterArguments(vstestArguments, []);
        if (string.IsNullOrWhiteSpace(vstestFilter)) return [];
        // An exclusion in one arm of a disjunction does not establish exclusion by the check.
        if (vstestFilter.Contains('|')) return null;
        var clauses = vstestFilter.Split('&', StringSplitOptions.TrimEntries);
        var exclusions = KnownExclusions.Where(exclusion =>
            clauses.Contains($"{exclusion.Key}!={exclusion.Value}", StringComparer.OrdinalIgnoreCase)).ToArray();
        return exclusions.Length > 0 ? exclusions : null;
    }

    private static IReadOnlyList<TraitExclusion> ProveCandidateExclusions(GitObjectBatchSession objects, string treeId,
        Dictionary<string, (string Key, string Value)[]> projects, string[] selectors)
    {
        var snapshot = Directory.CreateDirectory(Path.Combine(
            OrchestratorTempRoot.GetPurposeDirectory("gate-traits"), Guid.NewGuid().ToString("N")));
        try
        {
            var discoveries = new List<((string Key, string Value)[] Exclusions, FocusedEvidenceTraitExclusionDiscovery Discovery)>();
            foreach (var (project, exclusions) in projects)
            {
                var projectSnapshot = snapshot.CreateSubdirectory(FormattableString.Invariant($"{discoveries.Count}"));
                var discovery = ReadProjectSnapshot(objects, treeId, project, projectSnapshot.FullName);
                if (discovery is null) return [];
                discoveries.Add((exclusions, discovery));
            }
            return ProveSelectors(discoveries, selectors);
        }
        finally
        {
            snapshot.Delete(recursive: true);
        }
    }

    private static IReadOnlyList<TraitExclusion> ProveSelectors(
        List<((string Key, string Value)[] Exclusions, FocusedEvidenceTraitExclusionDiscovery Discovery)> discoveries,
        string[] selectors)
    {
        var proven = new List<TraitExclusion>();
        foreach (var selector in selectors)
        {
            var reasons = new SortedSet<string>(StringComparer.Ordinal);
            var covered = true;
            foreach (var (exclusions, discovery) in discoveries)
            {
                // Absence is distinct from a matching declaration whose exclusion cannot be proved.
                // Use discovery's own matching rule; every matching project must supply a proof.
                if (!discovery.HasMatchingDeclaration(selector)) continue;
                var proof = discovery.ProveExcluded(selector, [], exclusions);
                if (proof is not { Count: > 0 })
                {
                    covered = false;
                    break;
                }
                reasons.UnionWith(proof);
            }
            if (covered && reasons.Count > 0) proven.Add(new(selector, reasons.ToArray()));
        }
        return proven;
    }

    private static FocusedEvidenceTraitExclusionDiscovery? ReadProjectSnapshot(GitObjectBatchSession objects,
        string rootTree, string project, string snapshot)
    {
        if (Path.IsPathRooted(project)) return null;
        var parts = project.Split('/').Where(part => part != ".").ToArray();
        var projectTree = FindTree(objects, rootTree, parts[..^1]);
        if (projectTree is null || !objects.ReadTree(projectTree).TryGetValue(TreeEntryName(parts[^1]), out var entry) ||
            entry.IsTree) return null;

        // Discovery reads declarations only. Local filenames keep the snapshot independent of Git path spellings.
        const string snapshotProject = "snapshot.csproj";
        File.WriteAllBytes(Path.Combine(snapshot, snapshotProject), objects.ReadBlob(entry.Id));
        var trees = new Stack<string>();
        trees.Push(projectTree);
        var index = 0;
        while (trees.TryPop(out var tree))
        {
            foreach (var (name, child) in objects.ReadTree(tree))
            {
                if (child.IsTree && !IsBuildOutput(name)) trees.Push(child.Id);
                if (!child.IsTree && name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                    File.WriteAllBytes(Path.Combine(snapshot, FormattableString.Invariant($"{index++}.cs")),
                        objects.ReadBlob(child.Id));
            }
        }
        return FocusedEvidenceTraitExclusionDiscovery.Read(snapshot, snapshotProject);
    }

    private static string? FindTree(GitObjectBatchSession objects, string treeId, IEnumerable<string> directories)
    {
        foreach (var directory in directories)
        {
            if (IsBuildOutput(directory) || !objects.ReadTree(treeId).TryGetValue(TreeEntryName(directory), out var entry) ||
                !entry.IsTree) return null;
            treeId = entry.Id;
        }
        return treeId;
    }

    // GitObjectBatchSession exposes raw tree names as reversible Latin-1 keys.
    private static string TreeEntryName(string name) => Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(name));

    private static bool IsBuildOutput(string name) => name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("obj", StringComparison.OrdinalIgnoreCase);
}
