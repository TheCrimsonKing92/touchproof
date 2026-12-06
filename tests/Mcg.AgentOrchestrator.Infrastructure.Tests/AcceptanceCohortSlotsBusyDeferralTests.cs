using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class AcceptanceCohortSlotsBusyDeferralTests : AcceptanceCohortWorkflowTests
{
    [Theory]
    [InlineData("wrong-identity", "completed", "deferred-slots-busy", "", "cohort", false)]
    [InlineData("identity", "failed", "deferred-slots-busy", "", "cohort", false)]
    [InlineData("identity", "completed", "unknown", "", "cohort", false)]
    [InlineData("identity", "completed", "deferred-slots-busy", "receipt", "cohort", false)]
    [InlineData("identity", "completed", "deferred-slots-busy", "", "train", true)]
    [InlineData("identity", "completed", "deferred-slots-busy", "", "cohort", true)]
    public void RecoveryRequiresMatchingCompletedDeferral(
        string identity, string status, string verdict, string receipt, string kind, bool expected)
    {
        var root = CreateTempDirectory();
        try
        {
            var path = Path.Combine(root, "result.json");
            var attempt = new ConductorGroupedGateAttempt("attempt", kind, [], "main", "tree", "manifest",
                "identity", DateTimeOffset.UnixEpoch, 0, 1, path + ".attempt", path,
                path + ".exit", path + ".out", path + ".err", root, "{}");
            Assert.False(ConductorGroupedGateAttemptCoordinator.IsSlotsBusyDeferral(attempt));
            File.WriteAllText(path, "{}");
            Assert.False(ConductorGroupedGateAttemptCoordinator.IsSlotsBusyDeferral(attempt));
            File.WriteAllText(path, "{");
            Assert.False(ConductorGroupedGateAttemptCoordinator.IsSlotsBusyDeferral(attempt));
            File.WriteAllText(path, JsonSerializer.Serialize(new
                { IdentityValue = identity, Status = status, Verdict = verdict, ReceiptId = receipt }));
            Assert.Equal(expected, ConductorGroupedGateAttemptCoordinator.IsSlotsBusyDeferral(attempt));
        }
        finally { DeleteDirectory(root); }
    }
}
