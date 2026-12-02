using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class WorkerRetryFeedbackPromptGuard
{
    internal const string ErrorCode = "retry-feedback-not-delivered";
    internal static WorkerContextPackageReceipt? Validate(
        Goal goal,
        TaskSpec task,
        WorkerContextPackage? package,
        WorkerContextPackageReceipt? receipt,
        string promptPath)
    {
        if (package is null)
        {
            return receipt;
        }

        var acceptedRetry = task.AcceptedRetryFeedback;
        if (acceptedRetry is null)
        {
            return receipt;
        }

        var expectedFeedback = new[] { acceptedRetry.Message };
        if (!task.CriterionRetryFeedback.SequenceEqual(expectedFeedback, StringComparer.Ordinal))
        {
            throw Failure(task, "authoritative current-round feedback does not match the newest accepted retry note");
        }

        var artifact = package.Artifacts.SingleOrDefault(item =>
            item.Identity.Value == WorkerSpecificationArtifacts.RetryFeedbackIdentity);
        if (artifact is null || artifact.DeliveryMode != ContextDeliveryMode.InlineFull || artifact.AuthoritativeBytes is null)
        {
            throw Failure(task, "typed retry-feedback artifact is absent or not inline");
        }

        var acceptedRetryNoteIdentity = WorkerSpecificationArtifacts.AcceptedRetryNoteArtifactIdentity(task, goal.RefinedSpec);
        var typedFeedback = JsonSerializer.Deserialize<string[]>(artifact.AuthoritativeBytes);
        if (acceptedRetryNoteIdentity is not null)
        {
            if (typedFeedback is not [var reference] ||
                reference != WorkerSpecificationArtifacts.AcceptedRetryNoteReference(acceptedRetryNoteIdentity))
            {
                throw Failure(task, "the typed retry-feedback reference does not resolve to accepted retry note item 1");
            }
        }
        else if (typedFeedback is null || !typedFeedback.SequenceEqual(expectedFeedback, StringComparer.Ordinal))
        {
            throw Failure(task, "typed retry-feedback bytes do not contain the newest accepted retry note");
        }

        var projection = WorkerContextPackageBuilder.RenderArtifact(artifact);
        var promptBytes = File.ReadAllBytes(promptPath);
        var promptText = Encoding.UTF8.GetString(promptBytes);
        if (!promptText.Contains(projection, StringComparison.Ordinal))
        {
            throw Failure(task, "the generated prompt does not contain the exact typed retry-feedback projection");
        }

        var noteBody = acceptedRetryNoteIdentity is null ? acceptedRetry.Message :
            WorkerSpecificationArtifacts.AcceptedRetryNoteBody(acceptedRetry.Message, goal.RefinedSpec);
        if (acceptedRetryNoteIdentity is not null)
        {
            var acceptedNoteProjection = WorkerSpecificationArtifacts.RenderAcceptedRetryNote(acceptedRetry, noteBody);
            var noteArtifact = package.Artifacts.SingleOrDefault(item => item.Identity.Value == acceptedRetryNoteIdentity);
            if (noteArtifact is not { DeliveryMode: ContextDeliveryMode.InlineFull, AuthoritativeBytes: { } noteBytes } ||
                !ContainsNoteItem(acceptedRetryNoteIdentity, Encoding.UTF8.GetString(noteBytes), acceptedNoteProjection) ||
                !promptText.Contains(WorkerContextPackageBuilder.RenderArtifact(noteArtifact), StringComparison.Ordinal))
            {
                throw Failure(task, "the generated prompt does not contain accepted retry note item 1 in full");
            }
        }

        if (task.RequiredRole == AgentRole.Developer)
        {
            var first = promptText.IndexOf(acceptedRetry.Message, StringComparison.Ordinal);
            if (first < 0 || promptText.IndexOf(acceptedRetry.Message,
                    first + acceptedRetry.Message.Length, StringComparison.Ordinal) >= 0)
            {
                throw Failure(task, "the generated prompt must contain the full accepted retry note exactly once");
            }
        }

        var obligation = acceptedRetry.Obligation;
        var obligationProjection = obligation is null ? null : acceptedRetryNoteIdentity is not null
            ? WorkerSpecificationArtifacts.RenderVerbatimObligation(obligation, noteBody)
            : RetryCorrectionObligationBriefSection.Projection(obligation, acceptedRetry.Message);
        if (obligation is not null &&
            (obligation.FeedbackSha256 != RetryCorrectionObligation.HashFeedback(acceptedRetry.Message) ||
             !promptText.Contains(obligationProjection!, StringComparison.Ordinal)))
        {
            throw Failure(task, "the generated prompt does not contain the candidate-bound correction obligation");
        }

        return (receipt ?? throw Failure(task, "context-package receipt is absent")) with
        {
            RetryFeedbackPromptReceipt = new WorkerRetryFeedbackPromptReceipt(
                WorkerSpecificationArtifacts.RetryFeedbackIdentity,
                task.Id.Value,
                acceptedRetry.AcceptedAt,
                RetryFeedbackDeliveryClassifier.HashFeedback(acceptedRetry.Message),
                artifact.ContentHash,
                WorkerContextArtifact.Hash(Encoding.UTF8.GetBytes(projection)),
                WorkerContextArtifact.Hash(promptBytes),
                artifact.DeliveryMode,
                obligation?.FeedbackSha256,
                obligation?.CandidateSha,
                obligation?.ConditionIdentity,
                obligationProjection is null ? null : WorkerContextArtifact.Hash(Encoding.UTF8.GetBytes(obligationProjection)))
        };
    }

    private static bool ContainsNoteItem(string identity, string text, string projection)
    {
        var separator = Environment.NewLine + Environment.NewLine;
        return identity == WorkerSpecificationArtifacts.HeaderResidualIdentity
            ? text.Equals(projection, StringComparison.Ordinal) || text.StartsWith(projection + separator, StringComparison.Ordinal)
            : text.EndsWith(separator + projection, StringComparison.Ordinal);
    }

    private static WorkerSubscriptionPreflightException Failure(TaskSpec task, string detail) => new(
        $"Worker dispatch blocked: {ErrorCode}: {detail} for task {task.Id.Value}.",
        ErrorCode,
        [$"blocked: {ErrorCode}: {detail} for task {task.Id.Value}"]);
}
