using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test owns its prompt directory and mutates no environment.
public sealed class RetryCorrectionObligationPromptDeliveryTests
{
    private const string Candidate = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Xunit.Theory]
    [Xunit.InlineData("missing")]
    [Xunit.InlineData("candidate")]
    [Xunit.InlineData("condition")]
    [Xunit.InlineData("hash")]
    [Xunit.InlineData("feedback")]
    [Xunit.InlineData("duplicate")]
    public void TamperedObligation_BlocksDispatchDespiteExactTypedFeedback(string tamper)
    {
        WithPrompt((goal, task, package, path) =>
        {
            var accepted = task.AcceptedRetryFeedback!;
            var projection = RetryCorrectionObligationBriefSection.Projection(accepted.Obligation!, accepted.Message);
            projection = tamper switch
            {
                "missing" => string.Empty,
                "candidate" => projection.Replace(Candidate, new string('c', 40), StringComparison.Ordinal),
                "condition" => projection.Replace("source-size-ratchet", "unrelated-condition", StringComparison.Ordinal),
                "hash" => projection.Replace(accepted.Obligation!.FeedbackSha256, new string('0', 64), StringComparison.Ordinal),
                _ => projection.Replace(accepted.Message, "old finding repaired", StringComparison.Ordinal)
            };
            var prompt = WorkerContextPackageBuilder.Render(package);
            File.WriteAllText(path, tamper == "duplicate"
                ? prompt + Environment.NewLine + accepted.Message
                : prompt.Replace(RetryCorrectionObligationBriefSection.Projection(accepted.Obligation!, accepted.Message),
                    projection, StringComparison.Ordinal));

            var error = Xunit.Assert.Throws<WorkerSubscriptionPreflightException>(() =>
                WorkerRetryFeedbackPromptGuard.Validate(goal, task, package,
                    WorkerContextPackageBuilder.CreateReceipt(package), path));
            Xunit.Assert.Equal("retry-feedback-not-delivered", error.ErrorCode);
            Xunit.Assert.Null(task.LastDispatch);
            Xunit.Assert.Null(task.LastProcess);
        });
    }

    [Xunit.Fact]
    public void DeliveredObligation_RecordsBoundHashCandidateAndProjection()
    {
        WithPrompt((goal, task, package, path) =>
        {
            var accepted = task.AcceptedRetryFeedback!;
            var projection = RetryCorrectionObligationBriefSection.Projection(accepted.Obligation!, accepted.Message);
            File.WriteAllText(path, WorkerContextPackageBuilder.Render(package));
            var receipt = WorkerRetryFeedbackPromptGuard.Validate(goal, task, package,
                WorkerContextPackageBuilder.CreateReceipt(package), path)!;

            var delivery = Xunit.Assert.IsType<WorkerRetryFeedbackPromptReceipt>(receipt.RetryFeedbackPromptReceipt);
            Xunit.Assert.Equal(RetryCorrectionObligation.HashFeedback(accepted.Message), delivery.ObligationFeedbackSha256);
            Xunit.Assert.Equal(Candidate, delivery.ObligationCandidateSha);
            Xunit.Assert.Equal("source-size-ratchet", delivery.ObligationCondition);
            Xunit.Assert.Equal(WorkerContextArtifact.Hash(Encoding.UTF8.GetBytes(projection)), delivery.ObligationProjectionSha256);
            Xunit.Assert.Equal(WorkerContextArtifact.Hash(File.ReadAllBytes(path)), delivery.GeneratedPromptSha256);
            Xunit.Assert.Equal("task/criterion-retry-feedback.json", delivery.LogicalIdentity);
        });
    }

    [Xunit.Fact]
    public void UnresolvedRetryNoteReferenceBlocksDispatch()
    {
        WithPrompt((goal, task, package, path) =>
        {
            var reference = Xunit.Assert.Single(package.Artifacts,
                item => item.Identity.Value == "task/criterion-retry-feedback.json");
            var unresolved = WorkerContextArtifact.Create(reference.Identity, reference.Kind,
                JsonSerializer.SerializeToUtf8Bytes(new[] { "See accepted retry note, item 2, in brief/header-residual.md." }),
                reference.RoleVisibility, reference.DeliveryMode, reference.ContractVersion);
            package = package with { Artifacts = package.Artifacts.Select(item => item == reference ? unresolved : item).ToArray() };
            var prompt = WorkerContextPackageBuilder.Render(package);
            File.WriteAllText(path, prompt);
            var note = task.AcceptedRetryFeedback!.Message;
            Xunit.Assert.Equal(2, prompt.Split(note, StringSplitOptions.None).Length);

            var error = Xunit.Assert.Throws<WorkerSubscriptionPreflightException>(() =>
                WorkerRetryFeedbackPromptGuard.Validate(goal, task, package,
                    WorkerContextPackageBuilder.CreateReceipt(package), path));
            Xunit.Assert.Equal("retry-feedback-not-delivered", error.ErrorCode);
            Xunit.Assert.Contains("does not resolve", error.Message, StringComparison.Ordinal);
        });
    }

    [Xunit.Fact]
    public void LegacyFeedback_KeepsExistingDeliveryWithoutObligationFields()
    {
        WithPrompt((goal, task, package, path) =>
        {
            File.WriteAllText(path, WorkerContextPackageBuilder.Render(package));
            var receipt = WorkerRetryFeedbackPromptGuard.Validate(goal, task, package,
                WorkerContextPackageBuilder.CreateReceipt(package), path)!;
            var delivery = Xunit.Assert.IsType<WorkerRetryFeedbackPromptReceipt>(receipt.RetryFeedbackPromptReceipt);
            Xunit.Assert.Equal(RetryCorrectionObligation.HashFeedback(task.AcceptedRetryFeedback!.Message), delivery.AcceptedFeedbackSha256);
            Xunit.Assert.Null(delivery.ObligationFeedbackSha256);
            Xunit.Assert.Null(delivery.ObligationCandidateSha);
            Xunit.Assert.Null(delivery.ObligationProjectionSha256);
        }, legacy: true);
    }

    private static void WithPrompt(Action<Goal, TaskSpec, WorkerContextPackage, string> check, bool legacy = false)
    {
        var root = Path.Combine(Path.GetTempPath(), "mcg-obligation-prompt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var task = new TaskSpec(TaskId.New(), "Apply correction", AgentRole.Developer);
            var goal = kernel.CreateGoal("Deliver candidate-bound correction", [task]);
            kernel.RetryTaskAutomatically(goal.Id, task.Id, "alpha.cs exceeds the ceiling", RetryCause.NewSourceFinding,
                authoritativeRetryFeedback: true,
                obligation: legacy ? null : RetryCorrectionObligation.ForSourceSizeRatchet(Candidate));
            File.WriteAllText(Path.Combine(root, "artifact-registry.json"), "{\"artifacts\":[]}");
            var source = kernel.BuildTaskBriefSource(goal.Id, task.Id);
            var package = WorkerProfileDispatcher.BuildContextPackage(goal, task, root, root, source);
            check(goal, task, package, Path.Combine(root, "prompt.md"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
