using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using TestResult = Mcg.AgentOrchestrator.App.Orchestration.ProspectiveEvidenceTrxRows.Row;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ProspectiveEvidenceGateResolver
{
    private static readonly JsonSerializerOptions CheckJsonOptions = new(JsonSerializerDefaults.Web);

    internal static ProspectiveEvidenceGateResolution Resolve(
        AgentOrchestratorKernel kernel,
        Goal goal,
        string orchestratorDirectory,
        string? candidateBranchHeadSha,
        GateTestObligationEvaluator.RenameScope? repositoryScope = null)
    {
        var pendingWaits = kernel.GetPendingHumanInput(goal.Id);
        var waits = pendingWaits
            .Where(GroupedAdmissionLandingHold.IsGateSatisfiable)
            .ToArray();
        var selectorlessWaits = pendingWaits
            .Where(GroupedAdmissionLandingHold.IsSelectorlessGateWait)
            .ToArray();
        if (waits.Length == 0 && selectorlessWaits.Length == 0) return new([], []);

        var attempts = ReadAttempts(orchestratorDirectory, goal.Id, candidateBranchHeadSha);
        TestClassExtractionEvidence? lineage = null;
        IReadOnlyList<TestClassRenameEvidence.ClassRename>? renames = null;
        (string Selector, string OldClass, string NewClass, string Kind)? Rewrite(string selector)
        {
            if (repositoryScope is null || string.IsNullOrWhiteSpace(candidateBranchHeadSha))
                return null;
            try
            {
                lineage ??= new(repositoryScope.RepositoryDirectory, repositoryScope.IntegrationBranch, candidateBranchHeadSha);
                renames ??= TestClassRenameEvidence.Read(repositoryScope.RepositoryDirectory,
                    lineage.MergeBase, lineage.CandidateSha);
                return lineage.Rewrite(selector, renames);
            }
            catch (Exception exception)
            {
                // Missing history, unresolved declarations or incomplete process output are not proof.
                // A selector-specific failure must not disable evidence for other waits.
                Console.Error.WriteLine($"PROSPECTIVE_EVIDENCE_CLASS_LINEAGE_UNAVAILABLE selector={selector} " +
                    $"candidate={candidateBranchHeadSha} {exception.GetType().Name}: {exception.Message}");
                return null;
            }
        }
        try
        {
            var resolved = new List<HumanInputRequestId>();
            var unresolved = new List<ProspectiveEvidenceGateUnresolvedWait>();
            foreach (var wait in waits)
            {
                var names = wait.TestNames!.Distinct(StringComparer.Ordinal).ToArray();
                if (names.Any(string.IsNullOrWhiteSpace))
                {
                    unresolved.Add(new(wait.Id, names));
                    continue;
                }
                IReadOnlyList<string> missing = names;
                string? submissionFailure = null;
                foreach (var attempt in attempts)
                {
                    var followed = new HashSet<string>(StringComparer.Ordinal);
                    var superseded = 0;
                    var unsatisfied = names.Select(name =>
                    {
                        var matches = ProspectiveEvidenceTrxRows.Match(name, attempt.Results);
                        if (matches.Length == 0 && Rewrite(name) is { } rewrite)
                        {
                            matches = ProspectiveEvidenceTrxRows.Match(rewrite.Selector, attempt.Results);
                            followed.Add($"PROSPECTIVE_EVIDENCE_CLASS_LINEAGE_FOLLOWED old={rewrite.OldClass} " +
                                $"new={rewrite.NewClass} kind={rewrite.Kind} candidate={candidateBranchHeadSha}");
                        }
                        var ambiguous = ProspectiveEvidenceTrxRows.AmbiguousClassNames(matches);
                        var passed = matches.Count(result => result.Passed);
                        var rerun = TrxRowRerunSupersession.Count(matches, attempt.Results);
                        superseded += rerun;
                        return passed == 0 || matches.Length - passed - rerun > 0 || ambiguous is not null
                            ? ProspectiveEvidenceTrxRows.FormatEntry(name, ambiguous) : null;
                    }).OfType<string>().ToArray();
                    if (attempt == attempts[0]) missing = unsatisfied;
                    if (unsatisfied.Length != 0) continue;

                    try
                    {
                        kernel.SubmitHumanInput(wait.Id,
                            $"Satisfied by gate attempt {attempt.Id}; TRX {string.Join(", ", attempt.Paths)}; {wait.TestNames.Count} named tests passed" +
                            (superseded == 0 ? "." : $"; {superseded} superseded by rerun.") +
                            (followed.Count == 0 ? "" : " " + string.Join("; ", followed.Order(StringComparer.Ordinal))),
                            origin: HumanInputAnswerOrigin.Worker, supersedeSiblings: false);
                        resolved.Add(wait.Id);
                    }
                    catch (Exception exception)
                    {
                        // Passing tests do not authorize landing when their answer was not recorded.
                        missing = [];
                        submissionFailure = $"{exception.GetType().Name}: {exception.Message}";
                    }
                    break;
                }
                if (!resolved.Contains(wait.Id)) unresolved.Add(new(wait.Id, missing, submissionFailure));
            }

            IReadOnlyList<GroupedGateReceiptTrxEvidence.Receipt>? grouped = null;
            for (var index = 0; index < unresolved.Count; index++)
            {
                var pending = unresolved[index];
                if (pending.SubmissionFailure is not null) continue;
                var wait = waits.Single(wait => wait.Id == pending.RequestId);
                var names = wait.TestNames!.Distinct(StringComparer.Ordinal).ToArray();
                if (names.Any(string.IsNullOrWhiteSpace)) continue;
                grouped ??= GroupedGateReceiptTrxEvidence.ReadPassedReceipts(
                    orchestratorDirectory, goal.Id, candidateBranchHeadSha);
                foreach (var receipt in grouped)
                {
                    var evidence = GroupedGateReceiptTrxEvidence.Evaluate(names, receipt.TrxPaths, orchestratorDirectory);
                    if (receipt == grouped[0] && attempts.Count == 0)
                        unresolved[index] = pending with
                        {
                            MissingOrFailedTestNames = evidence.Where(item => !item.Satisfied)
                                .Select(item => item.ReportedEntry).ToArray()
                        };
                    if (evidence.Any(item => !item.Satisfied)) continue;

                    try
                    {
                        kernel.SubmitHumanInput(wait.Id,
                            $"Satisfied by {receipt.Kind} receipt {receipt.ReceiptId} for candidate {candidateBranchHeadSha}; TRX {string.Join(", ", receipt.TrxPaths)}; " +
                            string.Join("; ", evidence.Select(item =>
                                $"{item.Selector}: {item.Passed} passed, 0 failed, {item.Superseded} superseded by rerun")),
                            origin: HumanInputAnswerOrigin.Worker, supersedeSiblings: false);
                        resolved.Add(wait.Id);
                        unresolved.RemoveAt(index--);
                    }
                    catch (Exception exception)
                    {
                        unresolved[index] = new(wait.Id, [], $"{exception.GetType().Name}: {exception.Message}");
                    }
                    break;
                }
            }
            // Selectorless waits consume a full-gate receipt, independently of named TRX rows.
            // Keep them out of the grouped named-test fallback above.
            foreach (var wait in selectorlessWaits)
            {
                var attempt = attempts.FirstOrDefault(item => item.BriefVersion == goal.AuthoritativeBrief.Version);
                try
                {
                    if (attempt is null)
                    {
                        grouped ??= GroupedGateReceiptTrxEvidence.ReadPassedReceipts(
                            orchestratorDirectory, goal.Id, candidateBranchHeadSha);
                        var receipt = grouped.FirstOrDefault(item => item.BriefVersion == goal.AuthoritativeBrief.Version);
                        if (receipt is null) continue;

                        kernel.SubmitHumanInput(wait.Id,
                            $"Satisfied by {receipt.Kind} receipt {receipt.ReceiptId} for candidate {candidateBranchHeadSha}; TRX {string.Join(", ", receipt.TrxPaths)}; selectorless full-gate receipt.",
                            hasCurrentSelectorlessGateReceipt: briefVersion =>
                                GroupedGateReceiptTrxEvidence.ReadPassedReceipts(orchestratorDirectory, goal.Id, candidateBranchHeadSha)
                                    .Any(current => current.Kind == receipt.Kind && current.ReceiptId == receipt.ReceiptId &&
                                        current.BriefVersion == briefVersion));
                        resolved.Add(wait.Id);
                        continue;
                    }

                    kernel.SubmitHumanInput(wait.Id,
                        $"Satisfied by gate attempt {attempt.Id} for candidate {candidateBranchHeadSha}; TRX {string.Join(", ", attempt.Paths)}; selectorless full-gate receipt.",
                        // Revalidate the cited receipt under the submission guard using its current brief.
                        hasCurrentSelectorlessGateReceipt: briefVersion =>
                            ReadAttempts(orchestratorDirectory, goal.Id, candidateBranchHeadSha)
                                .Any(current => current.Id == attempt.Id && current.BriefVersion == briefVersion));
                    resolved.Add(wait.Id);
                }
                catch (Exception exception)
                {
                    unresolved.Add(new(wait.Id, [], $"{exception.GetType().Name}: {exception.Message}"));
                }
            }
            return new(resolved, unresolved);
        }
        finally
        {
            lineage?.Dispose();
        }
    }

    internal static bool Matches(string selector, string resultName) =>
        string.Equals(selector, resultName, StringComparison.Ordinal) ||
        (resultName.StartsWith(selector, StringComparison.Ordinal) && resultName.Length > selector.Length &&
            resultName[selector.Length] is '(' or '.');

    internal static IReadOnlyList<GateAttempt> ReadAttempts(
        string orchestratorDirectory, GoalId goalId, string? candidateSha)
    {
        if (string.IsNullOrWhiteSpace(candidateSha)) return [];
        var attempts = new List<GateAttempt>();
        var manifests = new Dictionary<string, (IReadOnlyList<GoalAcceptanceVerifier.AcceptanceManifestCheck> Checks,
            AcceptanceGateEngineSettings? EngineSettings)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var directory = Path.Combine(orchestratorDirectory, "acceptance-gate-attempts", goalId.Value);
            if (!Directory.Exists(directory)) return [];
            foreach (var metadataPath in Directory.GetFiles(directory, "*.attempt.json"))
            {
                try
                {
                    using var metadata = JsonDocument.Parse(File.ReadAllText(metadataPath));
                    var root = metadata.RootElement;
                    var id = GetString(root, "attemptId");
                    if (string.IsNullOrWhiteSpace(id) ||
                        !string.Equals(Path.GetFileName(metadataPath), $"{id}.attempt.json", StringComparison.Ordinal) ||
                        !string.Equals(GetString(root, "goalId"), goalId.Value, StringComparison.OrdinalIgnoreCase) ||
                        GetString(root, "kind") != ConductorParallelAcceptanceAttemptCoordinator.GateDispatchKind ||
                        !string.Equals(GetString(root, "branchHeadSha"), candidateSha, StringComparison.OrdinalIgnoreCase) ||
                        !root.TryGetProperty("outcome", out var outcome) || !outcome.TryGetInt32(out var value) ||
                        value != (int)ConductorParallelAcceptanceAttemptOutcome.Passed ||
                        !root.TryGetProperty("testResultPaths", out var testPaths) ||
                        testPaths.ValueKind != JsonValueKind.Array || testPaths.GetArrayLength() == 0)
                        continue;

                    // Follow the steward resolver's metadata-relative path convention. Its
                    // failure-bound selection API cannot select passing explicit candidates.
                    var paths = testPaths.EnumerateArray().Select(path =>
                    {
                        var text = path.GetString();
                        ArgumentException.ThrowIfNullOrWhiteSpace(text);
                        return Path.IsPathFullyQualified(text)
                            ? text : Path.GetFullPath(text, Path.GetDirectoryName(metadataPath)!);
                    }).ToArray();
                    var completedAt = DateTimeOffset.TryParse(GetString(root, "completedAt"), out var completed)
                        ? completed : DateTimeOffset.MinValue;
                    IReadOnlyList<TestResult> results;
                    try
                    {
                        results = paths.SelectMany(ProspectiveEvidenceTrxRows.Read).ToArray();
                    }
                    catch (Exception)
                    {
                        // Never accept a partial set when any TRX in this attempt is unreadable.
                        results = [];
                    }
                    attempts.Add(new(id, completedAt, paths, results,
                        root.TryGetProperty("briefVersion", out var brief) && brief.TryGetInt32(out var version) ? version : null,
                        ReadCheckOutcomes(root, metadataPath, orchestratorDirectory, manifests),
                        DeclaredTestIdentityPaths.CandidateRoot(GetString(root, "executionDirectory"), goalId)));
                }
                catch (Exception)
                {
                    // Malformed or inaccessible metadata is not passing gate evidence.
                }
            }
        }
        catch (Exception)
        {
            // Missing/inaccessible attempt stores leave the waits pending.
            return [];
        }
        return attempts.OrderByDescending(attempt => attempt.CompletedAt)
            .ThenBy(attempt => attempt.Id, StringComparer.Ordinal).ToArray();
    }

    private static GateCheckOutcomes? ReadCheckOutcomes(
        JsonElement metadata, string metadataPath, string orchestratorDirectory,
        Dictionary<string, (IReadOnlyList<GoalAcceptanceVerifier.AcceptanceManifestCheck> Checks,
            AcceptanceGateEngineSettings? EngineSettings)> manifests)
    {
        (IReadOnlyList<GoalAcceptanceVerifier.AcceptanceManifestCheck> Checks,
            AcceptanceGateEngineSettings? EngineSettings) declaration;
        try
        {
            var manifestPath = AcceptanceManifestLocator.Resolve(
                GetString(metadata, "executionDirectory") ?? orchestratorDirectory, orchestratorDirectory);
            if (!manifests.TryGetValue(manifestPath, out declaration))
            {
                using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
                var checks = manifest.RootElement.TryGetProperty("checks", out var checkElement)
                    ? checkElement.Deserialize<GoalAcceptanceVerifier.AcceptanceManifestCheck[]>(CheckJsonOptions) ?? [] : [];
                declaration = (checks, ReadManifestEngineSettings(manifest.RootElement));
                manifests[manifestPath] = declaration;
            }
        }
        catch (Exception)
        {
            // Without declarations, check selectors retain the test-result path.
            return null;
        }

        var (declared, settings) = declaration;
        var explicitOutcomes = new Dictionary<string, bool>(StringComparer.Ordinal);
        try
        {
            var resultPath = GetString(metadata, "resultPath") ?? $"{GetString(metadata, "attemptId")}.result.json";
            resultPath = Path.GetFullPath(resultPath, Path.GetDirectoryName(metadataPath)!);
            using var result = JsonDocument.Parse(File.ReadAllText(resultPath));
            var root = result.RootElement;
            if (GetString(root, "kind") != "accepted" || !root.TryGetProperty("acceptance", out var acceptance) ||
                acceptance.ValueKind != JsonValueKind.Object)
                return new(declared, explicitOutcomes, false, settings);

            if (acceptance.TryGetProperty("unmetCriteria", out var criteria) && criteria.ValueKind == JsonValueKind.Array)
            {
                foreach (var criterion in criteria.EnumerateArray())
                {
                    if (GetString(criterion, "name") is not { } name ||
                        !criterion.TryGetProperty("passed", out var passed) ||
                        passed.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) continue;
                    // Conflicting explicit records cannot erase a failure.
                    explicitOutcomes[name] = passed.GetBoolean() &&
                        (!explicitOutcomes.TryGetValue(name, out var previous) || previous);
                }
            }
            var noFailedChecks = false;
            if (acceptance.TryGetProperty("failedChecks", out var failures) && failures.ValueKind == JsonValueKind.Array)
            {
                noFailedChecks = failures.GetArrayLength() == 0;
                foreach (var failure in failures.EnumerateArray())
                    if (failure.GetString() is { } name) explicitOutcomes[name] = false;
            }
            return new(declared, explicitOutcomes,
                acceptance.TryGetProperty("passed", out var accepted) && accepted.ValueKind == JsonValueKind.True && noFailedChecks,
                settings);
        }
        catch (Exception)
        {
            // Missing or malformed results carry declarations but establish no outcomes.
            return new(declared, new Dictionary<string, bool>(StringComparer.Ordinal), false, settings);
        }
    }

    internal static AcceptanceGateEngineSettings? ReadManifestEngineSettings(JsonElement manifest)
    {
        if (!manifest.TryGetProperty("engine", out var engine)) return new();
        try
        {
            var settings = engine.Deserialize<AcceptanceGateEngineSettings>(CheckJsonOptions);
            if (settings?.MtpInvocations is not { } invocations || invocations.Any(invocation =>
                invocation is null || string.IsNullOrWhiteSpace(invocation.Project) || invocation.Arguments is null ||
                invocation.Arguments.Any(argument => argument is null))) return null;
            return settings;
        }
        catch (JsonException)
        {
            // Check outcomes do not depend on engine settings, but exclusion cannot be established.
            return null;
        }
    }

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    internal sealed record GateAttempt(
        string Id, DateTimeOffset CompletedAt, IReadOnlyList<string> Paths, IReadOnlyList<TestResult> Results,
        int? BriefVersion = null, GateCheckOutcomes? Checks = null, string? WorktreeRoot = null);

    internal sealed record GateCheckOutcomes(
        IReadOnlyList<GoalAcceptanceVerifier.AcceptanceManifestCheck> Declared,
        IReadOnlyDictionary<string, bool> Explicit, bool PassedWithNoFailedChecks,
        AcceptanceGateEngineSettings? EngineSettings = null);
}

internal sealed record ProspectiveEvidenceGateResolution(
    IReadOnlyList<HumanInputRequestId> ResolvedRequestIds,
    IReadOnlyList<ProspectiveEvidenceGateUnresolvedWait> UnresolvedWaits);

internal sealed record ProspectiveEvidenceGateUnresolvedWait(
    HumanInputRequestId RequestId, IReadOnlyList<string> MissingOrFailedTestNames,
    string? SubmissionFailure = null);
