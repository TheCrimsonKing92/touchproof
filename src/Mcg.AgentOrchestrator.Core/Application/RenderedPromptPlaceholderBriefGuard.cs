namespace Mcg.AgentOrchestrator.Core;

public static class RenderedPromptPlaceholderBriefGuard
{
    private const string PlaceholderPrefix = "See current specification, acceptance criterion ";

    public static void Validate(string brief)
    {
        if (string.IsNullOrWhiteSpace(brief))
            return;

        foreach (var criterion in AcceptanceCriteriaParser.ParseDeclared(brief))
        {
            if (IsRenderedPromptCriterion(criterion.Trim()))
            {
                throw new RenderedPromptPlaceholderBriefException(
                    "The brief contains rendered-prompt placeholder criteria. " +
                    "Use brief-export <goal-prefix> --file <path> to export an editable brief.");
            }
        }
    }

    private static bool IsRenderedPromptCriterion(string criterion)
    {
        if (!criterion.StartsWith(PlaceholderPrefix, StringComparison.Ordinal) || !criterion.EndsWith('.'))
            return false;

        var ordinal = criterion.AsSpan(PlaceholderPrefix.Length)[..^1];
        if (ordinal.IsEmpty || ordinal[0] is < '1' or > '9')
            return false;

        foreach (var digit in ordinal[1..])
        {
            if (digit is < '0' or > '9')
                return false;
        }

        return true;
    }
}

public sealed class RenderedPromptPlaceholderBriefException(string message) : InvalidOperationException(message);
