using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MainVerificationUnconfirmedClassCredit
{
    internal static IReadOnlyList<string>? CreditableClasses(IReadOnlyList<string> executed, IReadOnlyList<string>? unconfirmed)
    {
        if (unconfirmed is null)
            return null;

        var excluded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var testName in unconfirmed)
        {
            var matched = false;
            foreach (var className in executed)
            {
                if (!TrxResultClassNames.Aliases(className).Any(alias => TrxResultClassNames.IsBoundaryMatch(testName, alias)))
                    continue;

                excluded.Add(className);
                matched = true;
            }

            if (!matched)
                return null;
        }

        return executed.Where(className => !excluded.Contains(className)).ToArray();
    }
}
