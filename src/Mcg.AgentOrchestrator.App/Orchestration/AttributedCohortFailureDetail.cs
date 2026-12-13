using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Enriches the durable cohort attribution; missing messages never change routing eligibility.
internal static class AttributedCohortFailureDetail
{
    internal static bool IsRepresentableTestName(string name) =>
        !name.Any(char.IsControl) && Regex.IsMatch(name,
            @"\A[^\s,;()\[\]]+(?:\([^,;()\[\]]*\)|\[[^,;()\[\]]*\])?\z");
}
