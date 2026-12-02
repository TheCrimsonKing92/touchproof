using System.Text;

namespace Mcg.AgentOrchestrator.Core;

internal static class PlannerEvidenceTextNormalizer
{
    internal static string? Normalize(string? text)
    {
        if (text is null) return null;

        var normalized = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var character in text)
        {
            if (character is '"' or '\'' or '`' or '\u00AB' or '\u00BB' or '\u2039' or '\u203A'
                or (>= '\u2018' and <= '\u201F')) continue;

            if (char.IsWhiteSpace(character))
            {
                pendingSpace = normalized.Length > 0;
                continue;
            }

            if (pendingSpace) normalized.Append(' ');
            normalized.Append(character);
            pendingSpace = false;
        }

        return normalized.ToString();
    }
}
