using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record AuthorBriefDraftOutcome(string Kind, int ExitCode, string? MainHead,
    string? DraftPath, string? ReceiptPath, IReadOnlyList<AuthorBriefDraftCheck> Checks, string? Failure = null,
    string? HeldMainHead = null, string? FailureKind = null, AuthorDraftTrackedEdits? TrackedEdits = null,
    string? DraftRejection = null);

internal static class AuthorBriefDraftService
{
    internal static AuthorBriefDraftOutcome Run(string prefix, OrchestratorWorkspace workspace,
        AuthorBriefDraftSeams seams, TextWriter output, TextWriter error,
        CancellationToken cancellationToken = default, string draftsDirectory = "author-drafts",
        Func<DateTimeOffset>? utcNow = null, bool includeBoardFillMetadata = false)
    {
        string? draftPath = null;
        string? failureDetail = null;
        string? receiptPath = null;
        string? backlogItemId = null;
        string? mainHead = null;
        string? heldMainHead = null;
        string? failureKind = null;
        AuthorDraftTrackedEdits? trackedEdits = null;
        string? draftRejection = null;
        var processSeamEntered = false;
        int? exitCode = null;
        string? model = null;
        var kind = "failed";
        string? staleReason = null;
        string? staleKind = null;
        string? rawOutputPath = null;
        int? rawOutputBytes = null;
        IReadOnlyList<string> evidenceReferences = [];
        IReadOnlyList<string> implementingCommits = [];
        IReadOnlyList<AuthorBriefDraftCheck> checks = [];
        var rounds = new List<AuthorBriefDraftRoundRecord>();
        var roundCount = 0;
        string? backlogCoverage = null;
        try
        {
            var item = AuthorBriefDraftBacklog.Read(workspace.BacklogStorePath, prefix);
            backlogItemId = item.Id;
            var directory = Path.Combine(workspace.OrchestratorDirectory, draftsDirectory);
            var stem = $"{item.Id[..8]}-{(utcNow ?? (() => DateTimeOffset.UtcNow))():yyyyMMddTHHmmssfff}-{Guid.NewGuid():N}";
            Directory.CreateDirectory(directory);
            receiptPath = Path.Combine(directory, stem + ".receipt.json");
            var storedItem = BacklogStore.OpenReadOnly(workspace.BacklogStorePath)
                .GetByExactIdAsync(item.Id, cancellationToken).GetAwaiter().GetResult();
            var measureTagged = storedItem is not null && BoardFillReadyItemSelector.HasTag(storedItem, "measure");
            item = storedItem ?? item;
            var costGoal = CostGoalOutcomeMetric.IsCostBacklogItem(item, workspace);
            var resolvedModel = ConductorRoundModelResolver.Resolve(seams.Catalog, ModelFunctionPurposes.ConductorAuthor);
            model = resolvedModel.Alias;
            var repository = seams.Repository.ResolveMainHeadOrTrackedEdits();
            if (repository.TrackedEdits is { } edits)
            {
                kind = "held";
                trackedEdits = edits;
                failureDetail = $"{AuthorDraftTrackedEdits.Reason}: {edits.Render()}";
                WriteReceipt(failureDetail);
                error.WriteLine($"Error: {failureDetail}");
                return Outcome(1);
            }
            mainHead = repository.MainHead;
            var stack = GoalIntakeTargetStack.For(workspace);
            var lessons = new ConductorLessonSelector(workspace.OperatorLessonsStorePath)
                .Select(ConductorLessonSelector.AuthorTags("brief"));
            var initialPrompt = AuthorBriefDraftPrompt.Render(item, lessons, mainHead, stack, measureTagged,
                linkedLandedGoals: AuthorLinkedLandedGoals.ForWorkspace(workspace, item.Id));
            var bundledParts = BacklogBundleDetector.FindParts(item.Body);
            if (bundledParts.Count > 0 && string.IsNullOrWhiteSpace(item.BundledReason))
            {
                var partList = BacklogBundleDetector.RenderParts(bundledParts);
                output.WriteLine($"The draft would be split into these Wanted parts: {partList}");
                initialPrompt += $"\n\nDetected Wanted parts: {partList}\n" +
                    "Draft only the first slice. Treat the remaining parts as deferred.";
            }
            IReadOnlyList<string> roundDependencyGoals = [];
            IReadOnlyList<string> retainedDependencyGoals = [];
            WorkerProcessRunResult Dispatch(string prompt)
            {
                var dispatched = AuthorBriefDraftRound.DispatchAsync(prompt, workspace.ExecutionDirectory, (request, token) =>
                {
                    roundCount++;
                    processSeamEntered = true;
                    return seams.RunProcessAsync(request, token);
                }, resolvedModel, cancellationToken).GetAwaiter().GetResult();
                if (dispatched.ExitCode == 0 &&
                    AuthorBriefDraftResultParser.Parse(dispatched.StandardOutput) is { Kind: "draft" } parsed)
                    roundDependencyGoals = parsed.DependsOnGoals;
                return dispatched;
            }

            void VerifyMainHead()
            {
                if (seams.Repository.ResolveMainHead() != mainHead)
                    throw new InvalidOperationException("Main HEAD changed during the drafting round; rerun against current main.");
            }

            AuthorBriefDraftEvaluation Evaluate(string markdown)
            {
                retainedDependencyGoals = roundDependencyGoals;
                var draftChecks = AuthorBriefDraftChecks.Run(markdown, mainHead, seams.Repository, stack,
                    retainedDependencyGoals, measureTagged: measureTagged, costGoal: costGoal);
                var findings = BriefLint.Lint(markdown, workspace.ExecutionDirectory);
                return new(markdown, [.. draftChecks, .. findings
                    .Where(finding => finding.Severity is BriefLintSeverity.BlocksDispatch or BriefLintSeverity.BlocksCliStart)
                    .Select(finding => new AuthorBriefDraftCheck($"brief-lint:{finding.Kind}", false, LintDetail(finding)))], findings);
            }

            WorkerProcessRunResult DispatchRequired(string prompt)
            {
                var response = Dispatch(prompt);
                exitCode = response.ExitCode;
                if (exitCode != 0) throw new InvalidOperationException($"Author model exited {exitCode}: {response.StandardError}");
                return response;
            }

            var round = DispatchRequired(initialPrompt);
            var result = AuthorBriefDraftResultParser.Parse(round.StandardOutput, out var rejectionReason);
            if (result is null && rejectionReason == AuthorBriefDraftResultParser.MultipleDraftDocuments)
            {
                rounds.Add(new(1, false, null, rejectionReason, "Author returned differing draft documents."));
                round = DispatchRequired(AuthorBriefDraftPrompt.RenderMultipleDocumentRevision(initialPrompt));
                result = AuthorBriefDraftResultParser.Parse(round.StandardOutput);
            }
            if (result is null)
            {
                kind = "unparseable";
                if (rejectionReason == AuthorBriefDraftResultParser.MultipleDraftDocuments)
                    draftRejection = rejectionReason;
                if (roundCount == 2)
                    rounds.Add(new(roundCount, false, null, kind, "Author did not return one valid draft or stale JSON object."));
                try
                {
                    var bytes = Encoding.UTF8.GetBytes(round.StandardOutput ?? "");
                    var tail = bytes.Length > 65536 ? bytes[^65536..] : bytes;
                    var path = Path.Combine(directory, stem + ".raw.txt");
                    File.WriteAllBytes(path, tail);
                    rawOutputPath = path;
                    rawOutputBytes = tail.Length;
                }
                catch (Exception)
                {
                    // Diagnostic I/O must preserve the original model failure and receipt shape.
                }
                throw new InvalidOperationException("Author did not return one valid draft or stale JSON object.");
            }
            VerifyMainHead();
            kind = result.Kind;
            staleReason = result.Reason;
            evidenceReferences = result.EvidenceReferences;
            staleKind = result.StaleKind;
            implementingCommits = result.ImplementingCommits;
            if (kind == "stale")
            {
                rounds.Add(new(roundCount, false, null, "stale", staleReason));
                string? retirementFailure = null;
                try
                {
                    AuthorStaleRetirement.Retire(new BacklogStore(workspace.BacklogStorePath), item.Id,
                        staleReason ?? "", evidenceReferences, staleKind, implementingCommits,
                        candidate => seams.Repository.IsAncestorOfMain(candidate, mainHead!), cancellationToken);
                }
                catch (Exception ex)
                {
                    retirementFailure = $"author-stale-retirement: {ex.GetType().Name}: {ex.Message}";
                    error.WriteLine($"Error: {retirementFailure}");
                }
                WriteReceipt(retirementFailure);
                output.WriteLine(staleReason);
                return Outcome(2);
            }
            var retained = Evaluate(result.Markdown!);
            rounds.Add(new(roundCount, true, retained.Checks.Where(check => !check.Passed).Select(check => check.Name).ToArray()));
            retained = AuthorBriefDraftRevisionLoop.Run(initialPrompt, retained, Dispatch, Evaluate,
                VerifyMainHead, rounds, cancellationToken, firstRoundNumber: roundCount + 1);
            draftPath = Path.Combine(directory, stem + ".md");
            File.WriteAllText(draftPath, retained.Markdown);
            checks = retained.Checks;
            backlogCoverage = BacklogCoverage(retained.Markdown);
            WriteReceipt(null);
            output.WriteLine($"Draft: {draftPath}");
            foreach (var check in checks.Where(check => !check.Passed))
                output.WriteLine($"Failed {check.Name}: {check.Detail}");
            foreach (var finding in retained.Findings.Where(finding => finding.Severity == BriefLintSeverity.Advisory))
                output.WriteLine($"BRIEF-LINT {finding.SeverityToken} {finding.Kind}: {LintDetail(finding)}");
            var dependencyArguments = string.Concat(retainedDependencyGoals.Select(goal => $" --depends-on {goal}"));
            output.WriteLine($"goal --brief-file \"{draftPath}\" --backlog-item {item.Id} --backlog-coverage {backlogCoverage}{dependencyArguments}");
            return Outcome(checks.All(check => check.Passed) ? 0 : 1);
        }
        catch (Exception ex)
        {
            failureKind = exitCode is not null ? BoardFillFailureKind.ModelRound :
                BoardFillFailureKind.Classify(ex, processSeamEntered);
            // A hold is free of model spend; a repository change after dispatch remains a failure.
            if (ex is AuthorDraftRepositoryNotAtMainException notAtMain && mainHead is null)
            {
                kind = "held";
                heldMainHead = notAtMain.Main;
            }
            failureDetail = $"{ex.GetType().Name}: {ex.Message}";
            if (receiptPath is not null) WriteReceipt(ex is ConductorModelRoundException { ModelAlias: null }
                ? ex.Message : $"{ex.GetType().Name}: {ex.Message}");
            error.WriteLine($"Error: {ex.Message}");
            return Outcome(1);
        }

        AuthorBriefDraftOutcome Outcome(int code) => new(
            kind == "held" || failureDetail is null && kind is "draft" or "stale" ? kind : "failed",
            code, mainHead, draftPath, receiptPath, checks, failureDetail, heldMainHead, failureKind, trackedEdits,
            DraftRejection: draftRejection);

        void WriteReceipt(string? failure)
        {
            // Ordinary Author receipts retain their CLI contract; board-fill metadata is opt-in.
            object receipt = includeBoardFillMetadata || trackedEdits is not null ? rawOutputPath is null ? new
            {
                backlogItemId, mainHead, exitCode, kind, checks, staleReason, evidenceReferences,
                staleKind, implementingCommits, failure, model,
                failureKind, holdReason = trackedEdits is null ? null : AuthorDraftTrackedEdits.Reason,
                heldPaths = trackedEdits?.Paths,
                rounds, roundCount, backlogCoverage
            } : new
            {
                backlogItemId, mainHead, exitCode, kind, checks, staleReason, evidenceReferences,
                staleKind, implementingCommits, failure, model,
                rawOutputPath, rawOutputBytes, failureKind,
                holdReason = trackedEdits is null ? null : AuthorDraftTrackedEdits.Reason, heldPaths = trackedEdits?.Paths,
                rounds, roundCount, backlogCoverage
            } : rawOutputPath is null ? new
            {
                backlogItemId, mainHead, exitCode, kind, checks, staleReason, evidenceReferences,
                staleKind, implementingCommits, failure, model,
                rounds, roundCount, backlogCoverage
            } : new
            {
                backlogItemId, mainHead, exitCode, kind, checks, staleReason, evidenceReferences,
                staleKind, implementingCommits, failure, model,
                rawOutputPath, rawOutputBytes,
                rounds, roundCount, backlogCoverage
            };
            File.WriteAllText(receiptPath!, JsonSerializer.Serialize(receipt,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }));
        }
    }

    internal static string BacklogCoverage(string markdown) => markdown.Split('\n').Any(line =>
        line.StartsWith("Follow-up slices", StringComparison.Ordinal) ||
        line.StartsWith("## Follow-up slices", StringComparison.Ordinal)) ? "slice" : "full";

    private static string LintDetail(BriefLintFinding finding) => string.IsNullOrEmpty(finding.Remedy)
        ? finding.Message
        : $"{finding.Message} remedy: {finding.Remedy}";
}
