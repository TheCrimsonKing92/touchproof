using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.Core;

internal sealed record PlannerBriefAmendmentRequest(
    int CriterionIndex, string Defect, string Evidence, string ProposedText, string? FallbackText,
    PlannerBriefAmendmentKind Kind)
{
    private const string Prefix = "PLANNER_BRIEF_AMENDMENT:";
    private const string RestateScopePaths = "restate each as a full repository-relative path or prefix a root-level file with ./";
    private const int MaxScopeCandidates = 5;

    internal static HumanInputDirectiveParseResult? TryParse(
        IReadOnlyList<string> lines, Func<string, IReadOnlyList<string>?>? trackedFileLookup = null,
        string? briefText = null)
    {
        var amendments = lines.Select(line => line.Trim())
            .Where(line => line.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (amendments.Length == 0) return null;
        var directives = new List<HumanInputDirective>();
        var indexes = new HashSet<int>();
        foreach (var amendment in amendments)
        {
            var parsed = ParseLine(amendment, trackedFileLookup, briefText, out var index);
            if (parsed.IsMalformed) return parsed;
            if (!indexes.Add(index))
                return Malformed($"criterion_index {index.ToString(CultureInfo.InvariantCulture)} appears on more than one amendment line; emit at most one amendment line per criterion");
            directives.Add(parsed.Directive!);
        }
        return new(directives.Count == 1 ? directives[0] : null, null) { Directives = directives };
    }

    private static HumanInputDirectiveParseResult ParseLine(
        string amendment, Func<string, IReadOnlyList<string>?>? trackedFileLookup,
        string? briefText, out int criterionIndex)
    {
        criterionIndex = 0;
        try
        {
            using var document = JsonDocument.Parse(amendment[Prefix.Length..].Trim());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Malformed("payload must be a JSON object");
            if (!root.TryGetProperty("criterion_index", out var criterion) ||
                criterion.ValueKind != JsonValueKind.Number || !criterion.TryGetInt32(out var index) || index <= 0)
                return Malformed("criterion_index must be a positive 1-based integer");
            var defect = ReadRequiredString(root, "defect");
            if (defect is null) return Malformed("defect must be a non-empty string");
            var evidence = ReadRequiredString(root, "evidence");
            if (evidence is null) return Malformed("evidence must be a non-empty string in path:line form");
            var colon = evidence.LastIndexOf(':');
            if (colon <= 0 || string.IsNullOrWhiteSpace(evidence[..colon]) ||
                !int.TryParse(evidence.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var line) || line <= 0)
                return Malformed("evidence must contain a non-empty path followed by a positive line number in path:line form");
            var proposed = ReadRequiredString(root, "proposed_text");
            if (proposed is null) return Malformed("proposed_text must be a non-empty string");
            string? fallback = null;
            if (root.TryGetProperty("fallback_text", out var fallbackProperty) && fallbackProperty.ValueKind != JsonValueKind.Null)
            {
                if (fallbackProperty.ValueKind != JsonValueKind.String)
                    return Malformed("fallback_text must be a string or null");
                fallback = fallbackProperty.GetString()?.Trim();
            }
            var kind = PlannerBriefAmendmentKind.CriterionReplacement;
            if (root.TryGetProperty("kind", out var kindProperty))
            {
                switch (kindProperty.ValueKind == JsonValueKind.String ? kindProperty.GetString() : null)
                {
                    case "criterion_replacement":
                        break;
                    case "scope_grant":
                        kind = PlannerBriefAmendmentKind.ScopeGrant;
                        break;
                    default:
                        return Malformed("kind must be \"criterion_replacement\" or \"scope_grant\" when present");
                }
            }
            var payload = new PlannerBriefAmendmentPayload(index, 0, proposed, kind);
            var entries = PlannerBriefAmendmentBriefEditor.ReadScopeEntryMatches(payload)?.ToArray() ?? [];
            var request = new PlannerBriefAmendmentRequest(index, defect, evidence, proposed, fallback, kind);
            criterionIndex = index;
            var bareEntries = entries.Where(match => match.Entry.IndexOfAny(['/', '\\']) < 0).ToArray();
            if (bareEntries.Length > 0)
                return request.ResolveScopeEntries(payload, bareEntries, trackedFileLookup, briefText);
            if (kind == PlannerBriefAmendmentKind.ScopeGrant && briefText is not null && entries.Length > 0)
                return request.TryConvertDeclaredOnlyScopeGrant(payload, entries, briefText) ?? request.ToDirective();
            return request.ToDirective();
        }
        catch (JsonException)
        {
            return Malformed("payload is not valid JSON");
        }
    }

    private HumanInputDirectiveParseResult? TryConvertDeclaredOnlyScopeGrant(
        PlannerBriefAmendmentPayload payload, PlannerBriefAmendmentBriefEditor.ScopeEntryMatch[] entries,
        string briefText, IReadOnlyList<string>? resolutionLines = null)
    {
        if (PlannerBriefAmendmentBriefEditor.GetScopeOnlyAdditions(payload) is not { Length: > 0 } listed)
            return null;
        var declared = PlannerScopeGrantRecordCheck.ReadDeclaredPaths(briefText)
            .ToHashSet(PlannerBriefAmendmentBriefEditor.ScopePathComparer);
        if (!listed.All(declared.Contains))
            return null;

        var rewrite = ReadCriterionRewrite(ProposedTextBeyondScopeList(entries)) ?? ReadCriterionRewrite(FallbackText);
        if (rewrite is null)
            return null;

        var replacement = this with { Kind = PlannerBriefAmendmentKind.CriterionReplacement, ProposedText = rewrite };
        return replacement.ToDirective([.. resolutionLines ?? [],
            "Converted from a scope grant because every listed path was already in Scope."]);
    }

    private const RegexOptions RewriteOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant |
        RegexOptions.NonBacktracking | RegexOptions.Multiline | RegexOptions.IgnorePatternWhitespace;
    private static readonly Regex Requirement = new("""
            (?: ^ | [.!?;:]\s+ ) \s* (?: [-*]\s+ | \d+[.)]\s+ )?
            (?:
                (?:accept|assert|check|ensure|expect|preserve|reject|require|return|verify|pass|take|use|validate)\s+
              | [^!?;\r\n]+?\s+ (?:must|shall|should)\s+
            ) \S
            """, RewriteOptions);
    private static readonly Regex DescriptiveBehavior = new("""
        \S\s+ (?:takes?|accepts?|asserts?|expects?|returns?|rejects?|requires?|
            passes|fails|preserves?|receives?|uses?|checks?|verifies|reports?|includes?|supports?)\s+ \S
        """, RewriteOptions);
    private static readonly Regex Ownership = new(@"\b\w+\s+owns\b", RewriteOptions);
    private static readonly Regex Rationale = new(@"\b(?:because|since|so[ \t]+that)\b[^.!?;\r\n]*", RewriteOptions);
    // Match the grant reader's balanced, single-line entry notes, including nested parentheses.
    private static readonly Regex ScopeTrailer = new("""
        \A [\t\x20)]*
        (?: \( (?> [^()\r\n]+ | (?<depth>\() | (?<-depth>\)) )* (?(depth)(?!)) \) [\t\x20]* )*
        (?: to[\t\x20]+ (?:the[\t\x20]+)? scope\b )? [\t\x20.,;:!?–—-]*
        """, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace);

    private static string? ReadCriterionRewrite(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        // A description can simply explain the grant. Require criterion metadata for
        // that form, while allowing standalone requirements and imperatives.
        var body = Rationale.Replace(text, " ");
        var owner = Ownership.Match(body);
        if (owner.Success)
            body = body[..owner.Index];
        return Requirement.IsMatch(body) || (owner.Success && DescriptiveBehavior.IsMatch(body))
            ? text.Trim() : null;
    }

    private string ProposedTextBeyondScopeList(PlannerBriefAmendmentBriefEditor.ScopeEntryMatch[] entries)
    {
        // Match offsets are relative to the original proposal. Remove list prefixes from the end
        // so earlier offsets stay valid, including when several entries share one line.
        var text = new System.Text.StringBuilder(ProposedText);
        var lineStart = ProposedText.Length;
        foreach (var entry in entries.Reverse())
        {
            if (entry.Index >= lineStart)
                continue;
            lineStart = ProposedText.LastIndexOfAny(['\r', '\n'], entry.Index) + 1;
            var end = entry.Index + entry.Value.Length;
            var lineEnd = ProposedText.IndexOfAny(['\r', '\n'], end);
            if (lineEnd < 0)
                lineEnd = ProposedText.Length;
            var remainder = ProposedText[end..lineEnd];
            var contentStart = end + ScopeTrailer.Match(remainder).Length;
            // A grant note belongs to this entry even when the next line is a requirement.
            if (contentStart < lineEnd && ReadCriterionRewrite(ProposedText[contentStart..lineEnd]) is null)
                contentStart = lineEnd;
            text.Remove(lineStart, contentStart - lineStart);
        }
        // A standalone list introduction precedes the first entry's line.
        return text.ToString(lineStart, text.Length - lineStart).Trim();
    }

    private HumanInputDirectiveParseResult ResolveScopeEntries(
        PlannerBriefAmendmentPayload payload, PlannerBriefAmendmentBriefEditor.ScopeEntryMatch[] bareEntries,
        Func<string, IReadOnlyList<string>?>? trackedFileLookup, string? briefText)
    {
        var declared = Kind == PlannerBriefAmendmentKind.ScopeGrant && briefText is not null
            ? PlannerScopeGrantRecordCheck.ReadDeclaredPaths(briefText).ToHashSet(PlannerBriefAmendmentBriefEditor.ScopePathComparer)
            : null;
        bool IsDeclared(string entry) => declared?.Contains(PlannerBriefAmendmentBriefEditor.NormalizeScopePath(entry)) == true;
        if (trackedFileLookup is null)
        {
            var missing = bareEntries.Select(match => match.Entry).Where(entry => !IsDeclared(entry)).ToArray();
            if (missing.Length > 0)
                return Malformed($"proposed_text lists Scope entries without a directory ({string.Join(", ", missing)}); " +
                    RestateScopePaths);
        }

        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
        var resolutionLines = new List<string>();
        var unresolved = new List<(string Detail, string Source)>();
        foreach (var match in bareEntries.DistinctBy(match => match.Entry, StringComparer.Ordinal))
        {
            var entry = match.Entry;
            if (IsDeclared(entry))
            {
                resolved.Add(entry, "./" + entry);
                resolutionLines.Add($"Scope entry {entry} resolved to ./{entry} (declared in Scope)");
                continue;
            }

            var candidates = trackedFileLookup?.Invoke(entry)?.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (candidates is not { Length: 1 })
            {
                unresolved.Add(($"{entry}: {DescribeScopeCandidates(candidates)}", match.Source));
                continue;
            }

            var path = candidates[0];
            if (path.IndexOfAny(['/', '\\']) < 0)
                path = "./" + path;
            resolved.Add(entry, path);
            resolutionLines.Add($"Scope entry {entry} resolved to {path}");
        }

        if (unresolved.Count > 0)
            return Kind == PlannerBriefAmendmentKind.ScopeGrant
                ? new(null, PlannerScopeGrantRecordCheck.DescribeUnresolvedEntries(CriterionIndex, unresolved))
                : Malformed($"proposed_text lists unresolved Scope entries ({string.Join("; ", unresolved.Select(item => item.Detail))}); " + RestateScopePaths);

        var rewritten = this with { ProposedText = PlannerBriefAmendmentBriefEditor.RewriteScopeEntries(payload, resolved) };
        if (Kind == PlannerBriefAmendmentKind.ScopeGrant && briefText is not null)
        {
            var resolvedPayload = payload with { ProposedText = rewritten.ProposedText };
            var entries = PlannerBriefAmendmentBriefEditor.ReadScopeEntryMatches(resolvedPayload)!.ToArray();
            return rewritten.TryConvertDeclaredOnlyScopeGrant(resolvedPayload, entries, briefText, resolutionLines)
                ?? rewritten.ToDirective(resolutionLines);
        }
        return rewritten.ToDirective(resolutionLines);
    }

    private static string DescribeScopeCandidates(string[]? candidates)
    {
        if (candidates is null)
            return "tracked-file listing unavailable";
        if (candidates.Length == 0)
            return "no tracked paths matched";

        var paths = string.Join(", ", candidates.Take(MaxScopeCandidates));
        var omitted = candidates.Length - MaxScopeCandidates;
        return omitted > 0
            ? $"matches {paths} and {omitted.ToString(CultureInfo.InvariantCulture)} more"
            : $"matches {paths}";
    }

    internal static HumanInputDirectiveParseResult Resolve(HumanInputDirectiveParseResult amendment, string? question) =>
        question is null ? amendment : Malformed("substantive HUMAN_INPUT conflicts with the amendment clarification");

    private HumanInputDirectiveParseResult ToDirective(IReadOnlyList<string>? resolutionLines = null)
    {
        var question = string.Join(Environment.NewLine,
            $"Planner brief amendment requested for criterion {CriterionIndex.ToString(CultureInfo.InvariantCulture)}.",
            $"Defect: {Defect}",
            $"Evidence: {Evidence}",
            $"Proposed text: {ProposedText}",
            $"Fallback: {(string.IsNullOrWhiteSpace(FallbackText) ? "No fallback supplied." : FallbackText)}",
            "What is the ruling on this criterion amendment?");
        if (resolutionLines is not null)
            question += Environment.NewLine + string.Join(Environment.NewLine, resolutionLines);
        var fingerprint = HumanInputRequest.BuildQuestionFingerprint(
            $"planner-brief-amendment\ncriterion:{CriterionIndex.ToString(CultureInfo.InvariantCulture)}\ndefect:{Defect}");
        return new(new HumanInputDirective(question, fingerprint,
            fingerprint, HumanWaitKind.PlannerBriefAmendment, AmendmentCriterionIndex: CriterionIndex,
            AmendmentProposedText: ProposedText, AmendmentKind: Kind), null);
    }

    private static string? ReadRequiredString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(property.GetString()) ? property.GetString()!.Trim() : null;

    private static HumanInputDirectiveParseResult Malformed(string diagnostic) =>
        new(null, $"Malformed PLANNER_BRIEF_AMENDMENT: {diagnostic}.");
}
