using System.Reflection;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Cli;
using CommandHelpEntry = Mcg.AgentOrchestrator.App.Cli.CliCommandHelp.CommandHelpEntry;

public sealed class CliUsageDerivedFlagTests
{
    [Fact]
    public void EveryValidatedEntryAcceptsExactlyItsUsageFlagsPlusHelp()
    {
        var dedicatedEntries = typeof(CliCommandHelp).GetFields(BindingFlags.NonPublic | BindingFlags.Static)
            .Where(field => field.FieldType == typeof(CommandHelpEntry))
            .Select(field => (CommandHelpEntry)field.GetValue(null)!)
            .ToArray();
        Assert.NotEmpty(dedicatedEntries);
        var genericEntries = CliArgumentParser.RecognizedCommands.Select(CommandHelpEntry.Generic);

        foreach (var entry in dedicatedEntries.Concat(genericEntries).Where(entry => entry.ValidateFlags))
        {
            var documentedFlags = Regex.Matches(entry.Usage, @"(?:^|[^\w-])(--[0-9A-Za-z][0-9A-Za-z-]*)")
                .Select(match => match.Groups[1].Value);
            var expected = documentedFlags.Append("--help").Append("-h").ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.True(expected.SetEquals(entry.Flags),
                $"{entry.Usage}{Environment.NewLine}Expected: {string.Join(", ", expected)}" +
                $"{Environment.NewLine}Accepted: {string.Join(", ", entry.Flags)}");
        }
    }

    [Fact]
    public void CommandHelpEntryHasNoValidatedConstructorTakingAFlagList()
    {
        var constructors = typeof(CommandHelpEntry)
            .GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

        var parameters = Assert.Single(constructors).GetParameters();
        Assert.Equal(["usage", "description", "extraLines"], parameters.Select(parameter => parameter.Name));
        Assert.Equal([typeof(string), typeof(string), typeof(IReadOnlyList<string>)],
            parameters.Select(parameter => parameter.ParameterType));
    }

    [Fact]
    public void InMemoryEntryAcceptsAlphaAndRejectsBetaWithExistingDiagnostics()
    {
        const string usage = "Usage: example [--alpha]";
        var entry = new CommandHelpEntry(usage, "Example command.");

        CliCommandHelp.ThrowIfInvalidFlags(["example", "--alpha"], entry);
        CliCommandHelp.ThrowIfInvalidFlags(["example", "--ALPHA"], entry);

        var unknown = Assert.Throws<ArgumentException>(() =>
            CliCommandHelp.ThrowIfInvalidFlags(["example", "--beta"], entry));
        Assert.Equal($"Unknown option '--beta'.{Environment.NewLine}{usage}", unknown.Message);

        var misspelled = Assert.Throws<ArgumentException>(() =>
            CliCommandHelp.ThrowIfInvalidFlags(["example", "--alph"], entry));
        Assert.Equal($"Unknown option '--alph'.{Environment.NewLine}Did you mean: --alpha?{Environment.NewLine}{usage}",
            misspelled.Message);
    }
}
