using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Application;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static ConductorDriverSharedHelpers;

internal static class RetainedFindingEvidenceResults
{
    internal static FocusedEvidenceRunResult RetainedEvidenceWithExecutedClasses(
        string artifactRoot,
        string request,
        string candidateSha,
        IReadOnlyList<string>? executedClasses = null)
    {
        var source = DualArmFindingEvidence(request, FindingEvidenceArmDisposition.Red, candidateSha);
        executedClasses ??= request
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(selection => selection.Split(':', 2)[1])
            .ToArray();
        var trxPath = Path.Combine(artifactRoot, $"{Guid.NewGuid():N}.trx");
        XNamespace trx = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
        var tests = executedClasses.Select((testClass, index) => new
        {
            Id = $"test-{index}",
            ClassName = $"Mcg.AgentOrchestrator.Infrastructure.Tests.{testClass}"
        }).ToArray();
        new XDocument(
            new XElement(
                trx + "TestRun",
                new XElement(
                    trx + "TestDefinitions",
                    tests.Select(test => new XElement(
                        trx + "UnitTest",
                        new XAttribute("id", test.Id),
                        new XElement(
                            trx + "TestMethod",
                            new XAttribute("className", test.ClassName),
                            new XAttribute("name", "Runs"))))),
                new XElement(
                    trx + "Results",
                    tests.Select(test => new XElement(
                        trx + "UnitTestResult",
                        new XAttribute("testId", test.Id),
                        new XAttribute("outcome", "Passed")))),
                new XElement(
                    trx + "ResultSummary",
                    new XElement(
                        trx + "Counters",
                        new XAttribute("total", tests.Length),
                        new XAttribute("executed", tests.Length),
                        new XAttribute("passed", tests.Length),
                        new XAttribute("failed", 0)))))
            .Save(trxPath);
        var sourceCandidate = source.Arms!.Single(arm => arm.Arm == FindingEvidenceArm.Candidate);
        var candidateCheck = sourceCandidate.Checks.Single() with
        {
            ArtifactsPath = artifactRoot,
            TestResultPaths = [trxPath],
            ExecutedTestCount = executedClasses.Count
        };
        var candidate = sourceCandidate with { Checks = [candidateCheck] };
        return source with
        {
            Checks = [candidateCheck],
            Arms = source.Arms.Select(arm =>
                arm.Arm == FindingEvidenceArm.Candidate ? candidate : arm).ToArray()
        };
    }
}
