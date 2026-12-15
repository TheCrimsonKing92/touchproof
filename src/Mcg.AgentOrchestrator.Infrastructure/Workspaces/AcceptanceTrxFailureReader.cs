using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal enum AcceptanceTrxReadStatus
{
    Readable,
    Missing,
    Unreadable,
    Unparseable
}

internal sealed record AcceptanceTrxFailure(
    string? TestName,
    string Outcome,
    string? Message,
    string? StackTrace);

internal sealed record AcceptanceTrxReadResult(
    string Path,
    AcceptanceTrxReadStatus Status,
    IReadOnlyList<AcceptanceTrxFailure> Failures,
    string? Detail = null)
{
    internal bool HasCompleteResultSet { get; init; }
}

internal sealed record AcceptanceTrxClassOutcome(string ClassName, string? TestName, string Outcome,
    string? DeclaredClass = null, string? Method = null, string? DisplayName = null);

internal sealed record AcceptanceTrxClassOutcomes(
    AcceptanceTrxReadStatus Status, IReadOnlyList<AcceptanceTrxClassOutcome> Rows);

internal static class AcceptanceTrxFailureReader
{
    private static readonly Regex GenericArity = new(@"`[0-9]+", RegexOptions.CultureInvariant);

    internal static AcceptanceTrxReadResult Read(string path)
    {
        var (status, document, detail) = Load(path);
        return document is not null ? Read(document, path) : new(path, status, [], detail);
    }

    internal static AcceptanceTrxClassOutcomes ReadClassOutcomes(string path)
    {
        var (status, document, _) = Load(path);
        if (document is null) return new(status, []);

        var root = document.Root;
        if (root?.Name.LocalName != "TestRun") return new(AcceptanceTrxReadStatus.Unparseable, []);
        var ns = root.Name.Namespace;
        var definitions = DefinitionsByTestId(document);
        var results = root.Element(ns + "Results")?.Descendants(ns + "UnitTestResult").ToArray() ?? [];
        var total = root.Element(ns + "ResultSummary")?.Element(ns + "Counters")?.Attribute("total")?.Value;
        if (!int.TryParse(total, out var expectedRows) || expectedRows != results.Length || results.Length == 0)
            return new(AcceptanceTrxReadStatus.Unparseable, []);

        var rows = new List<AcceptanceTrxClassOutcome>(results.Length);
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var executions = new HashSet<(string TestId, string ExecutionId)>();
        foreach (var result in results)
        {
            var id = result.Attribute("testId")?.Value ?? string.Empty;
            if (!definitions.TryGetValue(id, out var definition) || ClassName(definition) is not { } className)
                return new(AcceptanceTrxReadStatus.Unparseable, []);

            reported.Add(id);
            if (result.Attribute("executionId")?.Value is { Length: > 0 } executionId)
                executions.Add(ExecutionKey(id, executionId));
            var method = definition.Descendants(ns + "TestMethod").FirstOrDefault();
            rows.Add(new(className, AcceptanceTrxTestIdentityResolver.Resolve(result, definition),
                result.Attribute("outcome")?.Value.Trim() ?? "Unknown", method?.Attribute("className")?.Value,
                method?.Attribute("name")?.Value, result.Attribute("testName")?.Value));
        }

        // Parameterized cases can share a test ID. Their declared execution IDs
        // distinguish an omitted case from the other rows for the same method.
        foreach (var entry in root.Element(ns + "TestEntries")?.Elements(ns + "TestEntry") ?? [])
        {
            var id = entry.Attribute("testId")?.Value ?? string.Empty;
            if (!definitions.TryGetValue(id, out var definition) || ClassName(definition) is not { } className)
                return new(AcceptanceTrxReadStatus.Unparseable, []);
            if (entry.Attribute("executionId")?.Value is not { Length: > 0 } executionId ||
                !executions.Contains(ExecutionKey(id, executionId)))
                rows.Add(new(className, null, "Missing"));
        }

        foreach (var (id, definition) in definitions)
        {
            if (reported.Contains(id)) continue;
            if (ClassName(definition) is not { } className)
                return new(AcceptanceTrxReadStatus.Unparseable, []);
            rows.Add(new(className, null, "Missing"));
        }

        return new(AcceptanceTrxReadStatus.Readable, rows);

        static (string, string) ExecutionKey(string id, string executionId) =>
            (id.ToUpperInvariant(), executionId.ToUpperInvariant());
    }

    private static string? ClassName(XElement definition)
    {
        var name = definition.Descendants().FirstOrDefault(element => element.Name.LocalName == "TestMethod")
            ?.Attribute("className")?.Value.Trim();
        return string.IsNullOrWhiteSpace(name) ? null : GenericArity.Replace(name, "");
    }

    private static (AcceptanceTrxReadStatus Status, XDocument? Document, string? Detail) Load(string path)
    {
        if (!File.Exists(path))
        {
            return (AcceptanceTrxReadStatus.Missing, null, null);
        }

        try
        {
            return (AcceptanceTrxReadStatus.Readable, XDocument.Load(path, LoadOptions.PreserveWhitespace), null);
        }
        catch (XmlException ex)
        {
            return (AcceptanceTrxReadStatus.Unparseable, null, FirstNonEmptyLine(ex.Message));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (AcceptanceTrxReadStatus.Unreadable, null, FirstNonEmptyLine(ex.Message));
        }
    }

    // Callers that attest retained bytes must parse those very bytes, avoiding a
    // separate hash/read race at the consuming boundary.
    internal static AcceptanceTrxReadResult Read(XDocument document, string path)
    {

        var definitionsByTestId = DefinitionsByTestId(document);

        var failures = document
            .Descendants()
            .Where(element =>
                element.Name.LocalName.Equals("UnitTestResult", StringComparison.Ordinal) &&
                !string.Equals(element.Attribute("outcome")?.Value?.Trim(), "Passed", StringComparison.OrdinalIgnoreCase))
            .Select(result =>
            {
                definitionsByTestId.TryGetValue(
                    result.Attribute("testId")?.Value ?? string.Empty,
                    out var definition);
                var errorInfo = result.Descendants().FirstOrDefault(element =>
                    element.Name.LocalName.Equals("ErrorInfo", StringComparison.Ordinal));
                return new AcceptanceTrxFailure(
                    AcceptanceTrxTestIdentityResolver.Resolve(result, definition),
                    result.Attribute("outcome")?.Value?.Trim() ?? "Unknown",
                    ElementValue(errorInfo, "Message"),
                    ElementValue(errorInfo, "StackTrace"));
            })
            .ToArray();

        return new AcceptanceTrxReadResult(path, AcceptanceTrxReadStatus.Readable, failures)
        {
            HasCompleteResultSet = HasCompleteResults(document)
        };
    }

    internal static bool HasCompleteResults(XDocument? document) =>
        document?.Root is { Name.LocalName: "TestRun" } root &&
        root.Element(root.Name.Namespace + "Results") is { } results &&
        ResultsMatchSummary(root, results);

    private static bool ResultsMatchSummary(XElement root, XElement results)
    {
        var ns = root.Name.Namespace;
        var summary = root.Element(ns + "ResultSummary");
        var counters = summary?.Element(ns + "Counters");
        var rows = results.Descendants(ns + "UnitTestResult").ToArray();
        var passed = rows.Count(row => string.Equals(
            row.Attribute("outcome")?.Value.Trim(), "Passed", StringComparison.OrdinalIgnoreCase));
        var failed = rows.Count(row => string.Equals(
            row.Attribute("outcome")?.Value.Trim(), "Failed", StringComparison.OrdinalIgnoreCase));
        var summaryOutcome = summary?.Attribute("outcome")?.Value.Trim();

        // A flake can explain failed test rows. Other fatal counters or run-level
        // errors leave part of the gate failure unexplained by those rows.
        return passed + failed == rows.Length &&
            CounterMatches(counters?.Attribute("total"), rows.Length) &&
            CounterMatches(counters?.Attribute("executed"), rows.Length) &&
            CounterMatches(counters?.Attribute("passed"), passed) &&
            CounterMatches(counters?.Attribute("failed"), failed) &&
            !AcceptanceTrxOutcomeTaxonomy.HasFatalCounter(name =>
                name == "failed" || CounterMatches(counters?.Attribute(name), 0) ? 0 : 1) &&
            summary?.Descendants(ns + "RunInfo").Any(info =>
                AcceptanceTrxOutcomeTaxonomy.IsFatal(info.Attribute("outcome")?.Value)) != true &&
            (summaryOutcome is null ||
                string.Equals(summaryOutcome, "Completed", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(summaryOutcome, failed == 0 ? "Passed" : "Failed", StringComparison.OrdinalIgnoreCase));
    }

    private static bool CounterMatches(XAttribute? counter, int actual) =>
        counter is null || (int.TryParse(counter.Value, out var expected) && expected == actual);

    private static Dictionary<string, XElement> DefinitionsByTestId(XDocument document) => document
        .Descendants()
        .Where(element =>
            element.Name.LocalName.Equals("UnitTest", StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(element.Attribute("id")?.Value))
        .GroupBy(element => element.Attribute("id")!.Value, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

    private static string? ElementValue(XElement? parent, string localName) =>
        parent?
            .Descendants()
            .FirstOrDefault(element => element.Name.LocalName.Equals(localName, StringComparison.Ordinal))
            ?.Value;

    private static string? FirstNonEmptyLine(string? value) =>
        value?
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));
}
