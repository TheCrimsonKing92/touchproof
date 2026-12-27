using static ConductorDriverSharedHelpers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

internal static class PreReviewFailedTrxEvidence
{
    internal static FocusedEvidenceRunResult FailedTrxEvidence(
        string request, string path, string testClass = "ExampleTests")
    {
        XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
        new XDocument(new XElement(ns + "TestRun",
            new XElement(ns + "TestDefinitions", new XElement(ns + "UnitTest", new XAttribute("id", "test-1"),
                new XAttribute("name", $"{testClass}.Fails"), new XElement(ns + "TestMethod",
                    new XAttribute("className", testClass), new XAttribute("name", "Fails")))),
            new XElement(ns + "Results", new XElement(ns + "UnitTestResult", new XAttribute("testId", "test-1"),
                new XAttribute("testName", $"{testClass}.Fails"), new XAttribute("outcome", "Failed"))),
            new XElement(ns + "ResultSummary", new XAttribute("outcome", "Failed"),
                new XElement(ns + "Counters", new XAttribute("total", 1), new XAttribute("executed", 1),
                    new XAttribute("passed", 0), new XAttribute("failed", 1))))).Save(path);
        return new(request, true, false, "retained executed test failure",
            [new("focused-tests", false, 1, "typed failure", TestResultPaths: [path],
                FailingTestIdentities: [$"{testClass}.Fails"], ExecutedTestCount: 1)]);
    }
}
