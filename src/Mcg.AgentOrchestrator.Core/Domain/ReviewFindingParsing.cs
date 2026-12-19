using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mcg.AgentOrchestrator.Core;

public sealed record ReviewFindingParseDiagnostic(
    int? ItemIndex,
    string? StableId,
    FindingSeverity? Severity,
    string Reason)
{
    public string Field { get; init; } = ReviewFindingConvergence.FindingsField;
}

// Accepted findings and rejected format diagnostics have separate authority. A rejected
// fragment must never enter the finding ledger or authorize an evidence mutation.
public sealed record ReviewFindingParseResult(
    ReviewFindingRound Round,
    IReadOnlyList<ReviewFindingParseDiagnostic> AdvisoryRejections,
    ReviewFindingParseDiagnostic? FatalDiagnostic);

public static partial class ReviewFindingConvergence
{
    public const string FindingFormatViolationCode = "ERR_REVIEW_FINDING_FORMAT";
    public const string NoFileAnchor = "(no file anchor)";
    internal const string FindingsField = "findings";
    internal const string TouchedAnchorsField = "touched_anchors";
    private const string TouchedAnchorShape = "an object with file and region (hunk optional)";

    public static ReviewFindingParseResult ParseJson(
        string findingsJson, string touchedAnchorsJson, string? workingDirectory = null,
        AgentRole role = AgentRole.Reviewer, bool requireFindingClass = false)
    {
        var accepted = new List<ReviewFinding>();
        var warnings = new List<ReviewFindingParseDiagnostic>();
        ReviewFindingParseDiagnostic? fatal = null;
        var empty = new ReviewFindingRound([], []);
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        options.Converters.Add(new FindingSeverityJsonConverter());
        options.Converters.Add(new FindingClassJsonConverter());
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower));
        try
        {
            using var document = JsonDocument.Parse(findingsJson);
            if (document.RootElement.ValueKind == JsonValueKind.Null)
                throw new ArgumentException("findings JSON was null.");
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("findings JSON must be an array.");

            var items = document.RootElement.EnumerateArray().Select((element, index) =>
                (Element: element, Index: index,
                 StableId: ReadStableId(element), Severity: ReadSeverity(element, options))).ToArray();
            var duplicates = items.Where(item => !string.IsNullOrWhiteSpace(item.StableId))
                .GroupBy(item => item.StableId!, StringComparer.Ordinal)
                .Where(group => group.Count() > 1)
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
            foreach (var item in items)
            {
                var classRejection = GetClassRejection(item.Element, item.Severity, role, requireFindingClass, options);
                if (classRejection is not null && role == AgentRole.Reviewer)
                {
                    fatal ??= new(item.Index, item.StableId, item.Severity, classRejection);
                    continue;
                }

                string? rejection = classRejection;
                if (item.StableId is not null && duplicates.TryGetValue(item.StableId, out var group))
                {
                    rejection = $"Duplicate stable_id '{item.StableId}' in reviewer review findings.";
                    // A mixed duplicate group is a whole-round error even if its first item is advisory.
                    if (group.Any(member => member.Severity != FindingSeverity.Advisory))
                    {
                        fatal ??= new(item.Index, item.StableId, FindingSeverity.Blocking, rejection);
                        continue;
                    }
                }
                else if (rejection is null)
                {
                    try
                    {
                        if (item.Element.ValueKind == JsonValueKind.Object && item.Element.EnumerateObject()
                            .Count(property => string.Equals(property.Name, "stable_id", StringComparison.OrdinalIgnoreCase)) > 1)
                            throw new ArgumentException("Every review finding requires one unambiguous stable_id.");
                        var finding = item.Element.Deserialize<ReviewFinding>(options);
                        ValidateFindings([finding!]);
                        accepted.Add(NormalizeFindingLocation(finding! with { Severity = item.Severity }, workingDirectory));
                    }
                    catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
                    {
                        rejection = ex.Message;
                    }
                }

                if (rejection is null)
                    continue;
                var diagnostic = new ReviewFindingParseDiagnostic(item.Index, item.StableId, item.Severity, rejection);
                if (item.Severity == FindingSeverity.Advisory)
                    warnings.Add(diagnostic);
                else
                    fatal ??= diagnostic;
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return new(empty, warnings, new(null, null, null, ex.Message));
        }

        var anchorsFatal = ParseTouchedAnchors(touchedAnchorsJson, options, out var anchors);
        if (anchorsFatal is not null)
            return new(empty, [], fatal ?? anchorsFatal);

        return new(new(accepted, anchors), warnings, fatal);
    }

    private static ReviewFindingParseDiagnostic? ParseTouchedAnchors(
        string json, JsonSerializerOptions options, out List<ReviewFindingLocation> anchors)
    {
        anchors = [];
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array)
                return MalformedTouchedAnchors(
                    $"touched_anchors must be a JSON array. Each element must be {TouchedAnchorShape}. Got {DescribeJsonKind(root.ValueKind)}.");

            foreach (var element in root.EnumerateArray())
            {
                var index = anchors.Count;
                if (element.ValueKind != JsonValueKind.Object)
                    return MalformedTouchedAnchorElement(index, DescribeJsonKind(element.ValueKind) + ".");

                ReviewFindingLocation? anchor;
                try
                {
                    anchor = element.Deserialize<ReviewFindingLocation>(options);
                }
                catch (JsonException ex)
                {
                    return MalformedTouchedAnchorElement(index, $"an object with an invalid member. {ex.Message}");
                }

                if (anchor is null || string.IsNullOrWhiteSpace(anchor.File) || string.IsNullOrWhiteSpace(anchor.Region))
                    return MalformedTouchedAnchorElement(index, "an object with a missing or blank file or region.");

                anchors.Add(anchor);
            }

            return null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return MalformedTouchedAnchors(
                $"touched_anchors must be a JSON array. Each element must be {TouchedAnchorShape}. Got invalid JSON: {ex.Message}");
        }
    }

    private static ReviewFindingParseDiagnostic MalformedTouchedAnchorElement(int index, string actual) =>
        MalformedTouchedAnchors($"touched_anchors element {index} must be {TouchedAnchorShape}. Got {actual}", index);

    private static ReviewFindingParseDiagnostic MalformedTouchedAnchors(string reason, int? index = null) =>
        new(index, null, null, reason) { Field = TouchedAnchorsField };

    private static string DescribeJsonKind(JsonValueKind kind) => kind switch
    {
        JsonValueKind.Object => "an object",
        JsonValueKind.Array => "an array",
        JsonValueKind.String => "a string",
        JsonValueKind.Number => "a number",
        JsonValueKind.True or JsonValueKind.False => "a boolean",
        JsonValueKind.Null => "null",
        _ => kind.ToString()
    };

    private static string? GetClassRejection(
        JsonElement element, FindingSeverity severity, AgentRole role, bool requireFindingClass, JsonSerializerOptions options)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return null;

        var properties = element.EnumerateObject()
            .Where(property => string.Equals(property.Name, "class_id", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (properties.Length == 0 && (!requireFindingClass || role != AgentRole.Reviewer))
            return null;
        if (properties.Length != 1)
            return "Every review finding requires one unambiguous class_id.";

        try
        {
            var findingClass = properties[0].Value.Deserialize<FindingClass>(options);
            return role == AgentRole.Reviewer && findingClass.IsRegisteredBlocking && severity == FindingSeverity.Advisory
                ? "A registered blocking class_id cannot have advisory severity."
                : null;
        }
        catch (JsonException ex)
        {
            return ex.Message;
        }
    }

    private static ReviewFinding NormalizeFindingLocation(ReviewFinding finding, string? workingDirectory)
    {
        var file = finding.Location.File;
        if (file == NoFileAnchor)
            return finding;

        try
        {
            var path = file.Replace('\\', Path.DirectorySeparatorChar);
            var rooted = Path.IsPathRooted(path);
            if (!string.IsNullOrWhiteSpace(workingDirectory) && Path.IsPathFullyQualified(workingDirectory) &&
                (!rooted || Path.IsPathFullyQualified(path)))
            {
                var root = Path.GetFullPath(workingDirectory);
                var fullPath = Path.GetFullPath(path, root);
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                var boundary = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
                if (fullPath.Length > root.Length && fullPath.StartsWith(boundary, comparison))
                    return rooted
                        ? finding with { Location = finding.Location with { File = Path.GetRelativePath(root, fullPath).Replace('\\', '/') } }
                        : finding;
            }
            else if (!rooted)
            {
                // API results may have no working directory. Ordinary relative anchors retain their identity.
                var depth = 0;
                var contained = true;
                foreach (var segment in file.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (segment == "..")
                    {
                        if (--depth < 0)
                        {
                            contained = false;
                            break;
                        }
                    }
                    else if (segment != ".")
                        depth++;
                }
                if (contained && depth > 0 && !file.Contains('\0'))
                    return finding;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            // An unusable location must not reject an otherwise valid finding.
        }

        return finding with
        {
            Location = finding.Location with { File = NoFileAnchor },
            Description = finding.Description.Contains(file, StringComparison.Ordinal)
                ? finding.Description
                : $"{finding.Description} (location outside repository: {file})"
        };
    }

    private static string? ReadStableId(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return null;
        var properties = element.EnumerateObject()
            .Where(property => string.Equals(property.Name, "stable_id", StringComparison.OrdinalIgnoreCase)).ToArray();
        return properties.Length == 1 && properties[0].Value.ValueKind == JsonValueKind.String
            ? properties[0].Value.GetString() : null;
    }

    private static FindingSeverity ReadSeverity(JsonElement element, JsonSerializerOptions options)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return FindingSeverity.Blocking;
        var properties = element.EnumerateObject()
            .Where(property => string.Equals(property.Name, "severity", StringComparison.OrdinalIgnoreCase)).ToArray();
        return properties.Length == 1
            ? properties[0].Value.Deserialize<FindingSeverity>(options)
            : FindingSeverity.Blocking;
    }
}
