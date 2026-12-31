using Mcg.AgentOrchestrator.Core;

internal static class FindingFailureFixture
{
    internal const string TestIdentity = "GateReadyCandidateProjectorTests.DefaultHarnessProducesSerializedResourceKey";

    internal static void WriteFailureTrx(string path, string testName) =>
        File.WriteAllText(path, $"""
            <TestRun><Results><UnitTestResult testName="{testName}" outcome="Failed">
            <Output><ErrorInfo><Message>fatal: synthetic too big</Message>
            <StackTrace>at Synthetic.First()
            at Synthetic.Second()</StackTrace></ErrorInfo></Output>
            </UnitTestResult></Results></TestRun>
            """);

    internal static FindingEvidenceReceipt Receipt(
        string id, string sha, string trxPath, FindingEvidenceArm arm = FindingEvidenceArm.Candidate) =>
        new(id, sha, new FindingEvidenceRequest([]), Accepted: true, Passed: false, Summary: "candidate RED",
            Arms: [new FindingEvidenceArmReceipt(arm, sha,
                FindingEvidenceArmDisposition.Red, Accepted: true, Passed: false, Summary: "candidate RED",
                FailingTestIdentities: [TestIdentity], TestResultPaths: [trxPath])]);
}
