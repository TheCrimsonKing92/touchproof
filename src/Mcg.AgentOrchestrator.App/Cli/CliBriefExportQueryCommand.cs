using System.Text;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliBriefExportQueryCommand
{
    internal static void Execute(IReadOnlyList<string> args, IOrchestratorStateQueries stateQueries)
    {
        CliCommandHelp.ThrowIfInvalidFlags(args);
        if (args.Count != 4 || string.IsNullOrWhiteSpace(args[1]) || args[1].StartsWith('-') ||
            !args[2].Equals("--file", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(args[3]))
            throw new ArgumentException(CliCommandHelp.BriefExportUsage);

        var goal = CliTaskQueryCommand.ResolveGoalByPrefix(stateQueries, args[1]);
        var brief = goal.BriefVersions.SingleOrDefault(version => version.IsAuthoritative)
            ?? throw new InvalidOperationException($"Goal '{args[1]}' has no current brief.");
        var destination = Path.GetFullPath(args[3]);
        if (Path.Exists(destination))
            throw new InvalidOperationException($"Refused: destination already exists {destination}");
        var parent = Path.GetDirectoryName(destination);
        if (!Directory.Exists(parent))
            throw new InvalidOperationException($"Refused: parent directory does not exist {parent}");

        var bytes = new UTF8Encoding(false).GetBytes(brief.Text);
        using (var file = new FileStream(destination, FileMode.CreateNew, FileAccess.Write))
        {
            file.Write(bytes);
        }

        Console.WriteLine($"Exported brief v{brief.Version} for goal {CliIdentifierText.ShortId(goal.Id.Value)} to {destination}");
    }
}
