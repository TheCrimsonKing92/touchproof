using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliGateStatsLandingsCommand
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static void Execute(IReadOnlyList<string> args, GateLandingsSources sources, TextWriter output,
        Func<string, IEnumerable<string>>? readLines = null)
    {
        int? last = null;
        var json = false;
        for (var i = 2; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--json" when !json:
                    json = true;
                    break;
                case "--last" when last is null && ++i < args.Count &&
                    int.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count > 0:
                    last = count;
                    break;
                default:
                    throw new ArgumentException(CliCommandHelp.GateStatsUsage);
            }
        }

        var report = GateLandingsReport.Build(sources, last ?? 10, readLines ?? SharedJsonlFile.ReadLines);
        var model = JsonSerializer.SerializeToElement(report, Json);
        if (json)
        {
            output.WriteLine(model.GetRawText());
            return;
        }

        output.WriteLine(string.Join('\t', model.EnumerateObject()
            .Where(property => property.Value.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
            .Select(property => Cell(property.Name, property.Value))));
        foreach (var landing in model.GetProperty("landings").EnumerateArray())
            output.WriteLine(string.Join('\t', Cells(landing)));
        foreach (var metric in model.GetProperty("fleet").EnumerateObject())
            output.WriteLine(string.Join('\t', Cells(metric.Value).Prepend($"metric={Escape(metric.Name)}")));
    }

    private static IEnumerable<string> Cells(JsonElement model, string prefix = "")
    {
        foreach (var property in model.EnumerateObject())
        {
            var key = prefix + Escape(property.Name).Replace(".", "%2E", StringComparison.Ordinal);
            if (property.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var cell in Cells(property.Value, key + "."))
                    yield return cell;
            }
            else yield return Cell(key, property.Value);
        }
    }

    private static string Cell(string key, JsonElement value) => key + "=" + (value.ValueKind switch
    {
        JsonValueKind.Null => "unknown",
        JsonValueKind.String => Escape(value.GetString()!),
        _ => value.GetRawText()
    });

    private static string Escape(string value) => value.Replace("%", "%25", StringComparison.Ordinal)
        .Replace("\t", "%09", StringComparison.Ordinal).Replace("\r", "%0D", StringComparison.Ordinal)
        .Replace("\n", "%0A", StringComparison.Ordinal).Replace("=", "%3D", StringComparison.Ordinal);
}
