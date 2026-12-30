using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Read executed-result cost, never wall time or an equal share of lane time.
internal static class ImpactReplayTrxDurations
{
    internal static (IReadOnlyList<(string? ClassName, double? Seconds)> Results, bool Complete) Read(
        string path, IReadOnlyList<AcceptanceTestClassDescriptor> classes, ImpactReplaySummaryDurations? summary = null)
    {
        try
        {
            return ReadDocument(XDocument.Load(path), classes);
        }
        catch (Exception ex) when (summary is not null && (ex is FileNotFoundException or DirectoryNotFoundException))
        {
            return summary.ReadMissingTrx(path) ?? ([], false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
        { return ([], false); }
    }

    internal static (IReadOnlyList<(string? ClassName, double? Seconds)> Results, bool Complete) ReadDocument(
        XDocument document, IReadOnlyList<AcceptanceTestClassDescriptor> classes) =>
        ReadDocument(document, classes, out _);

    internal static (IReadOnlyList<(string? ClassName, double? Seconds)> Results, bool Complete) ReadDocument(
        XDocument document, IReadOnlyList<AcceptanceTestClassDescriptor> classes, out string[] skippedOnlyClasses)
    {
        var definitions = document.Descendants().Where(e => e.Name.LocalName == "UnitTest")
            .Where(e => e.Attribute("id") is not null)
            .GroupBy(e => e.Attribute("id")!.Value).ToDictionary(g => g.Key, g => g.First());
        var results = new List<(string? ClassName, double? Seconds)>();
        var executions = new HashSet<string>(StringComparer.Ordinal);
        var skipped = new HashSet<string>(StringComparer.Ordinal);
        foreach (var result in document.Descendants().Where(e => e.Name.LocalName == "UnitTestResult"))
        {
            if (result.Attribute("executionId")?.Value is { Length: > 0 } execution && !executions.Add(execution)) continue;
            var outcome = result.Attribute("outcome")?.Value;

            definitions.TryGetValue(result.Attribute("testId")?.Value ?? "", out var definition);
            var method = definition?.Descendants().FirstOrDefault(e => e.Name.LocalName == "TestMethod");
            var className = method?.Attribute("className")?.Value;
            className = className is null ? ImpactReplayTrxEvidence.ResolveClass(result.Attribute("testName")?.Value, classes)
                : AcceptanceTrxTestIdentityResolver.NormalizeSelector(className);
            if (string.Equals(outcome, "NotExecuted", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(outcome, "Skipped", StringComparison.OrdinalIgnoreCase))
            {
                if (className is not null) skipped.Add(className);
                continue;
            }

            double? seconds = TimeSpan.TryParse(result.Attribute("duration")?.Value, CultureInfo.InvariantCulture,
                out var duration) && duration >= TimeSpan.Zero ? duration.TotalSeconds : null;
            results.Add((className, seconds));
        }
        foreach (var result in results)
            if (result.ClassName is not null) skipped.Remove(result.ClassName);
        skippedOnlyClasses = skipped.Order(StringComparer.Ordinal).ToArray();
        return (results, results.Count > 0 && results.All(r => r.Seconds is not null));
    }
}
