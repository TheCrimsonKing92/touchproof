using System.Xml.Linq;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ProspectiveEvidenceTrxRows
{
    internal sealed record Row(
        string FullIdentity, string ShortIdentity, string? ClassName, string? Outcome, string Path,
        string? AliasIdentity = null, string? BareIdentity = null, string? CodeBase = null,
        string? FileIdentity = null)
    {
        internal bool Passed => Outcome == "Passed";
    }

    internal static IEnumerable<Row> Read(string path)
    {
        if (ProspectiveEvidenceCtrfRows.TryRead(path) is { } ctrf)
        {
            foreach (var row in ctrf) yield return row;
            yield break;
        }

        var document = XDocument.Load(path, LoadOptions.None);
        var definitions = document.Descendants()
            .Where(element => element.Name.LocalName == "UnitTest" && element.Attribute("id") is not null)
            .GroupBy(element => element.Attribute("id")!.Value, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var result in document.Descendants().Where(element => element.Name.LocalName == "UnitTestResult"))
        {
            definitions.TryGetValue(result.Attribute("testId")?.Value ?? string.Empty, out var definition);
            var full = AcceptanceTrxTestIdentityResolver.Resolve(result, definition);
            if (full is null) continue;
            var className = definition?.Descendants().FirstOrDefault(element =>
                element.Name.LocalName == "TestMethod")?.Attribute("className")?.Value.Trim();
            if (string.IsNullOrWhiteSpace(className)) className = null;
            var method = definition?.Descendants().FirstOrDefault(element => element.Name.LocalName == "TestMethod");
            if (method?.Attribute("adapterTypeName")?.Value == GoTestJsonGateReceipt.AdapterTypeName)
            {
                var codeBase = method.Attribute("codeBase")?.Value;
                var alias = string.IsNullOrEmpty(codeBase) ? null : $"{codeBase}.{method.Attribute("name")?.Value}";
                var bareName = method.Attribute("name")?.Value;
                yield return new(full, definition?.Attribute("name")?.Value ?? full, className,
                    result.Attribute("outcome")?.Value, path, alias, string.IsNullOrEmpty(bareName) ? null : bareName,
                    string.IsNullOrEmpty(codeBase) ? null : codeBase);
                continue;
            }
            var namespaceEnd = className?.LastIndexOf('.') ?? -1;
            var shortIdentity = namespaceEnd >= 0 && full.StartsWith(className!, StringComparison.Ordinal)
                ? full[(namespaceEnd + 1)..] : full;
            var nestedBoundary = className?.LastIndexOf('+') ?? -1;
            var bareIdentity = nestedBoundary >= 0 && nestedBoundary < className!.Length - 1 &&
                full.StartsWith(className, StringComparison.Ordinal)
                ? className[(nestedBoundary + 1)..] + full[className.Length..] : null;
            yield return new(full, shortIdentity, className, result.Attribute("outcome")?.Value, path,
                BareIdentity: bareIdentity);
        }
    }

    internal static Row[] Match(string selector, IEnumerable<Row> rows)
    {
        var materialized = rows as Row[] ?? rows.ToArray();
        var extensions = ProspectiveEvidenceCtrfRows.FileExtensions(materialized);
        var variants = CrosswalkSelectorResolution.SuiteVariants(selector);
        var rendered = XunitDisplayArgumentTruncation.Render(selector);
        if (ReferenceEquals(rendered, selector))
            return materialized.Where(row => MatchesAny(selector, row, extensions, variants)).ToArray();

        var renderedVariants = CrosswalkSelectorResolution.SuiteVariants(rendered);
        return materialized.Where(row => MatchesAny(selector, row, extensions, variants) ||
            MatchesAny(rendered, row, extensions, renderedVariants)).ToArray();
    }

    private static bool MatchesAny(
        string selector, Row row, IReadOnlySet<string> extensions, IReadOnlyList<string> variants) =>
        ProspectiveEvidenceGateResolver.Matches(selector, row.FullIdentity) ||
        ProspectiveEvidenceGateResolver.Matches(selector, row.ShortIdentity) ||
        (row.AliasIdentity is not null && ProspectiveEvidenceGateResolver.Matches(selector, row.AliasIdentity)) ||
        (row.BareIdentity is not null && ProspectiveEvidenceGateResolver.Matches(selector, row.BareIdentity)) ||
        (row.FileIdentity is not null && string.Equals(selector.Replace('\\', '/'), row.FileIdentity,
            StringComparison.Ordinal)) ||
        ProspectiveEvidenceCtrfRows.MatchesSuite(selector, row, extensions, variants);

    internal static IReadOnlyList<string>? AmbiguousClassNames(IEnumerable<Row> matches)
    {
        var classes = matches.Select(row => row.ClassName).OfType<string>()
            .Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal).ToArray();
        return classes.Length >= 2 ? classes : null;
    }

    internal static string FormatEntry(string selector, IReadOnlyList<string>? ambiguousClassNames) =>
        ambiguousClassNames is { Count: >= 2 }
            ? $"{selector} (ambiguous: {string.Join(", ", ambiguousClassNames)})" : selector;
}
