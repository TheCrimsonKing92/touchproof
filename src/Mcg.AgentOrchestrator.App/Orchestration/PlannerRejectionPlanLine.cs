using System.Globalization;
using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record PlannerRejectionPlanLine(int Number, string Text)
{
    private static readonly Regex Suffix = new(
        @"\bOffending plan line (?<number>[0-9]+): '(?<text>[^\r\n]*)'\z", RegexOptions.CultureInvariant);

    internal static PlannerRejectionPlanLine? ForCitation(string evidence, string citation)
    {
        var echoPrefix = $"Offending citation: '{citation}' ";
        var diagnosticPrefix = $"target citation '{citation}' ";
        foreach (var line in evidence.Split('\n'))
        {
            if (line.StartsWith(echoPrefix, StringComparison.Ordinal))
                return TryRead(line[echoPrefix.Length..]);

            if (line.StartsWith(diagnosticPrefix, StringComparison.Ordinal) &&
                TryRead(line[diagnosticPrefix.Length..]) is { } planLine)
                return planLine;
        }

        return null;
    }

    internal static PlannerRejectionPlanLine? TryRead(string diagnosticLine)
    {
        if (diagnosticLine.EndsWith('\r'))
            diagnosticLine = diagnosticLine[..^1];

        var match = Suffix.Match(diagnosticLine);
        return match.Success && int.TryParse(match.Groups["number"].ValueSpan, NumberStyles.None,
            CultureInfo.InvariantCulture, out var number) && number > 0
            ? new(number, match.Groups["text"].Value)
            : null;
    }
}
