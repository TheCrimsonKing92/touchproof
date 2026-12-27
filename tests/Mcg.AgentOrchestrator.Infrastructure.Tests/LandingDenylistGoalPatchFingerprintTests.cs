using System.Text;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static LandingExecutorGitFixture;
using static Mcg.AgentOrchestrator.Infrastructure.Tests.LandingExecutorTestsDenylistOwnerHold;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Real Git and the approval store are scoped to a fresh fixture repository per test.
public sealed class LandingDenylistGoalPatchFingerprintTests
{
    private const string GoalBranch = "goal-patch";
    private const string OtherProtected = "config/acceptance-manifest.json";
    private const string OriginalRegion = "region A original";
    private const string ApprovedRegion = "region A approved";
    private const string RevisedRegion = "region A revised";
    private const string OriginalMainRegion = "region B original";
    private const string EditedMainRegion = "region B edited\nregion B added";

    [Fact]
    public void Evaluate_MainEditsOtherRegionOfProtectedFile_KeepsApproval()
    {
        var repo = CreateGitRepository();
        try
        {
            var (main, approved, integrated, decisions, goalId) = IntegrateTextGoal(repo);
            Assert.NotEqual(ReadGit(repo, "rev-parse", $"{approved}:{Protected}"),
                ReadGit(repo, "rev-parse", $"{integrated}:{Protected}"));
            Assert.False(AcceptancePolicyChangeDecision.IsApprovedAsync(decisions, goalId, integrated).GetAwaiter().GetResult());

            var denylist = LandingExecutor.LoadLandingDenylist(repo, main).Denylist;
            var result = LandingDenylistOwnerGate.Evaluate(repo, denylist, decisions, goalId, main, integrated, [Protected]);

            Assert.Single(result.Matches);
            Assert.True(result.Approved, result.HoldReason);
            Assert.Empty(result.HoldReason);
        }
        finally { TryDeleteDirectory(repo); }
    }

    [Fact]
    public void Evaluate_CandidateChangesGoalRegionAfterIntegration_HoldsWithNewFingerprint()
    {
        var repo = CreateGitRepository();
        try
        {
            var (main, approved, integrated, decisions, goalId) = IntegrateTextGoal(repo);
            var denylist = LandingExecutor.LoadLandingDenylist(repo, main).Denylist;
            var inherited = LandingDenylistOwnerGate.Evaluate(repo, denylist, decisions, goalId, main, integrated, [Protected]);
            Assert.True(inherited.Approved, inherited.HoldReason);
            var changed = CommitText(repo, Protected, Regions(RevisedRegion, EditedMainRegion));

            var held = LandingDenylistOwnerGate.Evaluate(repo, denylist, decisions, goalId, main, changed, [Protected]);

            Assert.False(held.Approved);
            Assert.False(held.EvaluationFailed, held.HoldReason);
            Assert.StartsWith(LandingDenylistOwnerGate.HoldReasonPrefix, held.HoldReason, StringComparison.Ordinal);
            Assert.Contains($"fingerprint={held.Fingerprint}", held.HoldReason, StringComparison.Ordinal);
            Assert.NotEqual(LandingDenylistOwnerGate.ContentFingerprint(repo, main, approved, [Protected]), held.Fingerprint);
        }
        finally { TryDeleteDirectory(repo); }
    }

    [Fact]
    public void ContentFingerprint_IdenticalGoalPatches_MatchAcrossDifferentBlobs()
    {
        var repo = CreateGitRepository();
        try
        {
            var (main, approved, integrated, _, _) = IntegrateTextGoal(repo);
            var changed = CommitText(repo, Protected, Regions(RevisedRegion, EditedMainRegion));
            Assert.NotEqual(ReadGit(repo, "rev-parse", $"{approved}:{Protected}"),
                ReadGit(repo, "rev-parse", $"{integrated}:{Protected}"));

            var fingerprint = LandingDenylistOwnerGate.ContentFingerprint(repo, main, approved, [Protected]);

            Assert.Equal(fingerprint, LandingDenylistOwnerGate.ContentFingerprint(repo, main, integrated, [Protected]));
            Assert.NotEqual(fingerprint, LandingDenylistOwnerGate.ContentFingerprint(repo, main, changed, [Protected]));
        }
        finally { TryDeleteDirectory(repo); }
    }

    [Fact]
    public void Evaluate_ProtectedBinaryChangeDiffers_Holds()
    {
        var repo = CreateGitRepository();
        try
        {
            ReadGit(repo, "config", "core.autocrlf", "false");
            var main = Commit(repo, Protected, [0, 1, 2]);
            ReadGit(repo, "checkout", "-b", GoalBranch);
            var approved = Commit(repo, Protected, [0, 1, 3]);
            var (decisions, goalId) = RecordApproval(repo, approved);
            var changed = Commit(repo, Protected, [0, 1, 4]);
            var denylist = LandingExecutor.LoadLandingDenylist(repo, main).Denylist;

            var held = LandingDenylistOwnerGate.Evaluate(repo, denylist, decisions, goalId, main, changed, [Protected]);

            Assert.False(held.Approved);
            Assert.False(held.EvaluationFailed, held.HoldReason);
            Assert.StartsWith(LandingDenylistOwnerGate.HoldReasonPrefix, held.HoldReason, StringComparison.Ordinal);
            Assert.NotEqual(LandingDenylistOwnerGate.ContentFingerprint(repo, main, approved, [Protected]), held.Fingerprint);
        }
        finally { TryDeleteDirectory(repo); }
    }

    [Fact]
    public void Evaluate_SameBinaryChangeOverUnrelatedProtectedMainEdit_KeepsApproval()
    {
        var repo = CreateGitRepository();
        try
        {
            ReadGit(repo, "config", "core.autocrlf", "false");
            Commit(repo, Protected, [0, 1, 2]);
            CommitText(repo, OtherProtected, "original\n");
            ReadGit(repo, "checkout", "-b", GoalBranch);
            var approved = Commit(repo, Protected, [0, 1, 3]);
            var (decisions, goalId) = RecordApproval(repo, approved);
            var (main, integrated) = IntegrateMainEdit(repo, OtherProtected, "edited on main\n");
            var denylist = LandingExecutor.LoadLandingDenylist(repo, main).Denylist;
            Assert.Single(denylist.Match([OtherProtected]));
            Assert.Equal(Protected, ReadGit(repo, "diff", "--name-only", main, integrated));
            Assert.False(AcceptancePolicyChangeDecision.IsApprovedAsync(decisions, goalId, integrated).GetAwaiter().GetResult());

            var result = LandingDenylistOwnerGate.Evaluate(repo, denylist, decisions, goalId, main, integrated, [Protected]);

            Assert.Single(result.Matches);
            Assert.True(result.Approved, result.HoldReason);
            Assert.Empty(result.HoldReason);
        }
        finally { TryDeleteDirectory(repo); }
    }

    [Fact]
    public void ContentFingerprint_LocalDiffConfiguration_DoesNotChangeFingerprint()
    {
        var repo = CreateGitRepository();
        try
        {
            ReadGit(repo, "config", "core.autocrlf", "false");
            var main = CommitText(repo, Protected, "repeated\nrepeated\nrepeated\nanchor\n");
            var revision = CommitText(repo, Protected, "anchor\nrepeated\nrepeated\nrepeated\n");
            var fingerprint = LandingDenylistOwnerGate.ContentFingerprint(repo, main, revision, [Protected]);

            ReadGit(repo, "config", "diff.external", "./missing-external-diff");
            ReadGit(repo, "config", "diff.goal-patch.textconv", "./missing-textconv");
            var attributes = Path.Combine(repo, "global-attributes");
            File.WriteAllText(attributes, $"{Protected} diff=goal-patch\n");
            ReadGit(repo, "config", "core.attributesFile", attributes);
            ReadGit(repo, "config", "color.ui", "always");
            ReadGit(repo, "config", "diff.algorithm", "patience");
            ReadGit(repo, "config", "diff.indentHeuristic", "false");
            ReadGit(repo, "config", "core.bigFileThreshold", "1");

            Assert.Equal(fingerprint, LandingDenylistOwnerGate.ContentFingerprint(repo, main, revision, [Protected]));

            ReadGit(repo, "config", "diff.goal-patch.binary", "true");
            Assert.Equal(fingerprint, LandingDenylistOwnerGate.ContentFingerprint(repo, main, revision, [Protected]));

            File.AppendAllText(Path.Combine(repo, ".git", "info", "attributes"), $"\n{Protected} -diff\n");
            Assert.Equal(fingerprint, LandingDenylistOwnerGate.ContentFingerprint(repo, main, revision, [Protected]));
        }
        finally { TryDeleteDirectory(repo); }
    }

    private static (string Main, string Approved, string Integrated, ICollaborationItemStore Decisions, string GoalId)
        IntegrateTextGoal(string repo)
    {
        ReadGit(repo, "config", "core.autocrlf", "false");
        CommitText(repo, Protected, Regions(OriginalRegion, OriginalMainRegion));
        ReadGit(repo, "checkout", "-b", GoalBranch);
        var approved = CommitText(repo, Protected, Regions(ApprovedRegion, OriginalMainRegion));
        var (decisions, goalId) = RecordApproval(repo, approved);
        var (main, integrated) = IntegrateMainEdit(repo, Protected, Regions(OriginalRegion, EditedMainRegion));
        return (main, approved, integrated, decisions, goalId);
    }

    private static (string Main, string Integrated) IntegrateMainEdit(string repo, string path, string content)
    {
        ReadGit(repo, "checkout", "main");
        var main = CommitText(repo, path, content);
        ReadGit(repo, "checkout", GoalBranch);
        ReadGit(repo, "merge", "--no-ff", "--no-edit", "main");
        return (main, ReadGit(repo, "rev-parse", "HEAD"));
    }

    private static (ICollaborationItemStore Decisions, string GoalId) RecordApproval(string repo, string revision)
    {
        var (_, goal) = CreateVerifiedGoal(repo);
        var workspace = OrchestratorWorkspace.ForDirectory(repo);
        Approve(workspace, goal, revision);
        return (CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory), goal.Id.Value);
    }

    private static string Regions(string goalRegion, string mainRegion) =>
        mainRegion + "\n" + string.Concat(Enumerable.Repeat("unchanged\n", 12)) + goalRegion + "\n";

    private static string CommitText(string repo, string path, string content) =>
        Commit(repo, path, Encoding.UTF8.GetBytes(content));

    private static string Commit(string repo, string path, byte[] content)
    {
        var fullPath = Path.Combine(repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllBytes(fullPath, content);
        using (InProcessGitFunnel.Observe(realOnly: OperatingSystem.IsWindows()))
            ReadGit(repo, "add", "--", path);
        ReadGit(repo, "commit", "-m", $"Update {path}");
        return ReadGit(repo, "rev-parse", "HEAD");
    }
}
