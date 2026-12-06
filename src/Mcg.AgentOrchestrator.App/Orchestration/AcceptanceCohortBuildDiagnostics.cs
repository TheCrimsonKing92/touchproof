using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class AcceptanceCohortBuildDiagnostics
{
    private static readonly Regex CompilerErrorPattern = new(@"error CS\d+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static IReadOnlyList<string> FindCompilerErrorLines(AcceptanceVerificationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var errors = new List<string>();
        foreach (var check in result.Checks ?? [])
        {
            var output = check.OutputTail;
            if (check.Passed || check.Advisory || string.IsNullOrWhiteSpace(output) ||
                GoalAcceptanceVerifier.IsTransientCompilerLockFailure(output))
                continue;

            foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (CompilerErrorPattern.IsMatch(line))
                    errors.Add(line.TrimEnd());
            }
        }

        return errors;
    }
}
