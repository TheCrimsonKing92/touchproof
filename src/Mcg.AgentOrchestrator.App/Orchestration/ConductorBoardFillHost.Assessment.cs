using System.Text;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record BoardFillRoundResult(AuthorBriefDraftOutcome Outcome, string? Markdown,
    BoardFillPremiseVerification Verification, bool RevisionAttempted = false,
    BoardFillRoundFirstPass? FirstPass = null);

internal sealed record BoardFillRoundFirstPass(string Markdown, BoardFillPremiseVerification Verification,
    IReadOnlyList<AuthorBriefDraftCheck> Checks, IReadOnlyList<AuthorBriefDraftCheck> PreflightChecks);

internal sealed partial class ConductorBoardFillHost
{
    private async Task<BoardFillRoundResult> RunRoundAsync(string id, string? feedback)
    {
        // The draft seam's exceptions remain faulted tasks for the existing harvest contract.
        var outcome = _draft(id, _shutdown.Token);
        string? markdown = null;
        if (outcome.Kind == "draft" && outcome.DraftPath is { } path)
        {
            try { markdown = await File.ReadAllTextAsync(path, _shutdown.Token).ConfigureAwait(false); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (OperationCanceledException) { }
        }
        var verification = await VerifyPremiseAsync(markdown, outcome.MainHead).ConfigureAwait(false);
        var preflight = BoardFillPreflightChecks.Run(markdown ?? "");
        if (_revise is null || outcome.Kind != "draft" || markdown is null ||
            string.IsNullOrWhiteSpace(outcome.MainHead) || outcome.DraftPath is null ||
            _shutdown.IsCancellationRequested || (!BoardFillVerdictRevision.ShouldRevise(verification, preflight) &&
                (feedback is null || outcome.Checks.All(check => check.Passed))))
            return new(outcome, markdown, verification);

        var firstPass = new BoardFillRoundFirstPass(markdown, verification, outcome.Checks, preflight);
        var request = new BoardFillVerdictRevisionRequest(id, outcome.MainHead,
            AuthorBriefDraftPrompt.RenderVerdictRevision(markdown, verification, preflight) +
            (feedback is null ? "" : "\n" + feedback));
        BoardFillVerdictRevisionResult revision;
        try { revision = await _revise(request, _shutdown.Token).ConfigureAwait(false); }
        catch (Exception) { return new(outcome, markdown, verification, RevisionAttempted: true); }
        if (!BoardFillVerdictRevision.Accept(request, revision) ||
            !TryReplaceDraft(outcome.DraftPath, revision.Markdown!))
            return new(outcome, markdown, verification, RevisionAttempted: true);

        // An accepted revision is final, even when its new checks or verification fail.
        outcome = outcome with { Checks = revision.Checks };
        markdown = revision.Markdown!;
        verification = await VerifyPremiseAsync(markdown, request.MainHead).ConfigureAwait(false);
        return new(outcome, markdown, verification, RevisionAttempted: true, FirstPass: firstPass);
    }

    private async Task<BoardFillPremiseVerification> VerifyPremiseAsync(string? markdown, string? mainHead)
    {
        var premise = BoardFillVerifierContract.Premise(markdown ?? "");
        var verification = new BoardFillPremiseVerification("unavailable", BoardFillVerifierContract.BulletCount(premise), [],
            markdown is null ? "draft-unreadable" : mainHead is null ? "missing-main-head" : "verifier-not-configured");
        if (markdown is not null && mainHead is { } head && _verifier is not null)
        {
            try { verification = await _verifier.VerifyAsync(premise, head, _shutdown.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { verification = verification with { Status = "failed", Detail = "cancelled" }; }
            catch (Exception exception) { verification = verification with { Status = "failed", Detail = exception.GetType().Name }; }
        }
        return verification;
    }

    private bool TryReplaceDraft(string path, string markdown)
    {
        try
        {
            _shutdown.Token.ThrowIfCancellationRequested();
            var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetBytes(markdown);
            AtomicFile.WriteAllBytes(path, bytes,
                validateTemporary: _ => _shutdown.Token.ThrowIfCancellationRequested());
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (OperationCanceledException) { return false; }
    }

    private void Assess(BoardFillDraftRound round, string? markdown, BoardFillPremiseVerification verification,
        AgentOrchestratorKernel kernel, bool? revisionAttempted = null, BoardFillRoundFirstPass? firstPass = null)
    {
        var items = _backlog();
        var goals = kernel.Goals.ToArray();
        var current = items.FirstOrDefault(item => item.Id == round.BacklogItemId);
        var readiness = _readiness(kernel, items);
        IReadOnlyList<BoardFillLandedTestEvidence>? landed = null;
        if (current is not null && _landedTestEvidence is not null &&
            (BoardFillFileability.ScopeTestPaths(markdown).Length > 0 ||
             BoardFillFileability.ScopeTestPaths(firstPass?.Markdown).Length > 0))
        {
            try { landed = _landedTestEvidence(current.Id, goals); }
            catch (Exception) { } // Unavailable integration history must not prevent storing the assessment.
        }
        var assessment = Evaluate(round, markdown, verification, BoardFillPreflightChecks.Run(markdown ?? ""));
        // Kernel/backlog state belongs to the tick thread. Evaluate both immutable passes
        // against this same harvest snapshot, preserving every first-pass failing reason.
        var firstAssessment = firstPass is null ? assessment : Evaluate(round with { Checks = firstPass.Checks },
            firstPass.Markdown, firstPass.Verification, firstPass.PreflightChecks);
        _store.Assess(round.Id, assessment, revisionAttempted,
            revisionAttempted is null ? null : firstAssessment.FailingReasons);
        if (revisionAttempted == true && current is not null && _appendBacklogNote is not null &&
            !string.IsNullOrWhiteSpace(round.MainHead) &&
            verification.Verdicts.Any(verdict => verdict.Verdict == "contradicted"))
        {
            try
            {
                _appendBacklogNote(current.Id, BoardFillContradictionHold.Format(round.MainHead,
                    BoardFillReadyItemSelector.ChangeStamp(current), BoardFillVerifierContract.Premise(markdown ?? ""),
                    verification.Verdicts));
            }
            catch (Exception) { } // Assessment is durable; a failed annotation must not strand harvest.
        }

        BoardFillDraftAssessment Evaluate(BoardFillDraftRound passRound, string? passMarkdown,
            BoardFillPremiseVerification passVerification, IReadOnlyList<AuthorBriefDraftCheck> preflight) =>
            BoardFillFileability.Evaluate(passRound, passMarkdown, passVerification, preflight,
                BoardFillScopeDepends.Propose(passMarkdown ?? "", goals, round.BacklogItemId), current, goals, readiness, landed);
    }
}
