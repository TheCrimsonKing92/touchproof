using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.Core;

public sealed record BriefOwnerSentenceReading(string Owner, string Executor, string? VerificationTag);

public static partial class BriefOwnerSentence
{
    public static BriefOwnerSentenceReading? Read(string? criterion) => Inspect(criterion).Reading;

    public static bool HasVerificationTag(string? criterion) => Read(criterion)?.VerificationTag is not null;

    // Presentation recognizes a unique declaration even when explanatory prose follows it.
    internal static (BriefOwnerSentenceReading? Reading, string ExecutorResult) Inspect(
        string? criterion, bool requireFinal = true)
    {
        if (string.IsNullOrWhiteSpace(criterion)) return (null, "missing");
        var sentences = SentenceBoundaryRegex().Split(criterion.Trim())
            .Select(sentence => sentence.Trim()).Where(sentence => sentence.Length > 0).ToArray();
        var declarations = sentences.Select((sentence, index) =>
            (Match: DeclarationRegex().Match(sentence), Index: index))
            .Where(item => item.Match.Success).ToArray();
        if (declarations.Length > 1) return (null, "ambiguous");
        if (declarations.Length == 0) return (null, "missing");

        // Executor diagnostics historically tolerate mixed case and repeated periods on tags.
        var last = sentences.Length - 1;
        var suffix = sentences[last].TrimEnd('.');
        var hasTag = suffix.Equals("TEST-VERIFIABLE", StringComparison.OrdinalIgnoreCase) ||
            suffix.Equals("REAL-WORLD-DEPENDENT", StringComparison.OrdinalIgnoreCase);
        var declaration = declarations[0];
        if (requireFinal && declaration.Index != (hasTag ? last - 1 : last))
            return (null, "missing");

        var owner = declaration.Match.Groups["owner"].Value.ToLowerInvariant();
        var executor = declaration.Match.Groups["executor"].Value.ToLowerInvariant();
        if (!IsKnownRole(owner) || !IsKnownRole(executor)) return (null, "other-role");
        if (hasTag && sentences[last] is not ("TEST-VERIFIABLE" or "TEST-VERIFIABLE."
            or "REAL-WORLD-DEPENDENT" or "REAL-WORLD-DEPENDENT."))
            return (null, executor);

        return (new BriefOwnerSentenceReading(owner, executor, hasTag ? suffix : null), executor);
    }

    private static bool IsKnownRole(string role) =>
        Enum.TryParse<AgentRole>(role, ignoreCase: true, out _) ||
        role is "operator" or "acceptance" or "acceptance gate" or "acceptance-gate" or "gate";

    [GeneratedRegex(
        @"^(?<owner>[A-Za-z]+(?:[\s-]+gate)?)\s+owns;\s*(?<executor>[A-Za-z]+(?:[\s-]+gate)?)\s+executes\.$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeclarationRegex();

    [GeneratedRegex(@"(?<=[.!?])(?:\s+|$)|[\r\n]+", RegexOptions.CultureInvariant)]
    private static partial Regex SentenceBoundaryRegex();
}
