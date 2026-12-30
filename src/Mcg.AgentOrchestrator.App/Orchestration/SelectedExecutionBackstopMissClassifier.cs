using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class SelectedExecutionBackstopMissClassifier
{
    internal static (bool IsMiss, IReadOnlyList<string> UnmatchedTests,
        IReadOnlyList<SelectedExecutionBackstopLanding> UnclassifiableLandings) Classify(
        IReadOnlyList<string> failingTests, IEnumerable<SelectedExecutionBackstopLanding> coveredLandings)
    {
        var landings = coveredLandings.ToArray();
        var skipped = landings.Where(landing => landing.Applied)
            .SelectMany(landing => landing.SkippedClasses ?? [])
            .Select(name => name.Replace('+', '.')).ToHashSet(StringComparer.Ordinal);
        var unmatched = new List<string>();
        var isMiss = false;
        foreach (var identity in failingTests)
        {
            var test = TestIdentity.Parse(identity.Trim());
            // Keep namespace and generic spelling: a lossy match cannot establish a miss.
            var key = string.Join(".", test.NestedClassChain.Prepend(test.OuterClass));
            if (test.Namespace.Length > 0) key = test.Namespace + "." + key;
            if (test.Method.Length > 0 && key.Length > 0 && skipped.Contains(key)) isMiss = true;
            else unmatched.Add(identity);
        }
        return (isMiss, unmatched, isMiss ? [] : landings.Where(landing => landing.RecordUnreadable).ToArray());
    }
}
