using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class AdjudicationRouteCause
{
    internal static bool IsRoute(string shape) => shape.Trim().Equals("route", StringComparison.OrdinalIgnoreCase);

    internal static string? Validate(string shape, string? cause)
    {
        if (IsRoute(shape) && (!Enum.TryParse<RetryCause>(cause, ignoreCase: true, out var retryCause) ||
            !Enum.IsDefined(retryCause) || retryCause == RetryCause.Unknown))
        {
            var names = Enum.GetNames<RetryCause>().Where(name => name != nameof(RetryCause.Unknown));
            throw new ArgumentException($"Adjudicate route --cause must be one of <{string.Join('|', names)}>; {CliCommandHelp.AdjudicateUsage}");
        }

        return cause;
    }
}
