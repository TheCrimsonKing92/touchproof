using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliDriverUsageCommand
{
    internal const string Name = "driver-usage";
    internal static bool IsCommand(IReadOnlyList<string> args) => args.Count > 0 && args[0].Equals(Name, StringComparison.OrdinalIgnoreCase);
    internal static bool IsQuery(IReadOnlyList<string> args) => IsCommand(args) && args.Count > 1 &&
        (args[1].Equals("report", StringComparison.OrdinalIgnoreCase) || args[1].Equals("collect", StringComparison.OrdinalIgnoreCase) &&
            !args.Contains("--apply", StringComparer.OrdinalIgnoreCase));

    internal static int Run(IReadOnlyList<string> args, OrchestratorWorkspace workspace) => Run(args, workspace, Console.Out, Console.Error);

    internal static int Run(IReadOnlyList<string> args, OrchestratorWorkspace workspace, TextWriter output, TextWriter error)
    {
        try
        {
            if (args.Count < 2) throw new ArgumentException(CliCommandHelp.DriverUsageUsage);
            var action = args[1].ToLowerInvariant();
            var options = Parse(args, action);
            switch (action)
            {
                case "register":
                    var surface = Required(options, "--surface") switch
                    {
                        "claude-code" => DriverSurface.ClaudeCode,
                        "codex-desktop" => DriverSurface.CodexDesktop,
                        "codex-cli" => DriverSurface.CodexCli,
                        _ => throw new ArgumentException("Specify claude-code, codex-desktop, or codex-cli for --surface.")
                    };
                    var association = new DriverSessionAssociation(Required(options, "--context"), Required(options, "--driver-session"),
                        surface, Required(options, "--source-session"), Path.GetFullPath(Required(options, "--source-file")),
                        options.GetValueOrDefault("--model"), ReadWindow(options), options.GetValueOrDefault("--parent-source-session"),
                        MixedActivity: options.ContainsKey("--mixed"));
                    if (!association.IsValid) throw new ArgumentException("Invalid driver-session association.");
                    _ = SqliteDriverUsageStore.OpenReadOnly(workspace.DriverUsageStorePath);
                    Queue(workspace, args, OperatorIntentVerbs.DriverSessionRegister, association, output);
                    break;
                case "collect":
                    var id = Required(options, "--association");
                    var store = SqliteDriverUsageStore.OpenReadOnly(workspace.DriverUsageStorePath);
                    if (store.FindAssociation(id) is not { } registeredSession)
                        throw new ArgumentException("Unknown driver-session association. Use the applied registration intent ID.");
                    if (options.ContainsKey("--apply"))
                    {
                        Queue(workspace, args, OperatorIntentVerbs.DriverUsageRecord, new DriverUsageRecordOperatorIntentPayload(id), output);
                        break;
                    }
                    var collection = DriverUsageIntentHandler.ReadSource(registeredSession);
                    output.WriteLine($"Collection preview for {id}. Observations {collection.Observations.Count}. No usage recorded.");
                    foreach (var limitation in collection.Limitations) output.WriteLine($"  {limitation}");
                    break;
                case "report":
                    var contextTarget = ReadContextTarget(options);
                    var report = DriverUsageReportReader.Read(workspace, Required(options, "--context"), ReadWindow(options));
                    DriverUsageReportTextView.Write(output, report, contextTarget);
                    break;
                default:
                    throw new ArgumentException(CliCommandHelp.DriverUsageUsage);
            }
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or
            SqliteException or JsonException or InvalidDataException)
        {
            error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static Dictionary<string, string?> Parse(IReadOnlyList<string> args, string action)
    {
        string[] allowed = action switch
        {
            "register" => ["--context", "--driver-session", "--surface", "--source-session", "--source-file", "--from", "--to",
                "--model", "--parent-source-session", "--mixed", "--operator-actor", "--actor-kind"],
            "collect" => ["--association", "--apply", "--operator-actor", "--actor-kind"],
            "report" => ["--context", "--from", "--to", "--context-target"],
            _ => throw new ArgumentException(CliCommandHelp.DriverUsageUsage)
        };
        var options = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 2; i < args.Count; i++)
        {
            var flag = args[i].ToLowerInvariant();
            if (!allowed.Contains(flag) || options.ContainsKey(flag)) throw new ArgumentException($"Unexpected or repeated option '{args[i]}'.");
            if (flag is "--apply" or "--mixed") options.Add(flag, null);
            else if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(args[i + 1]))
                throw new ArgumentException($"Expected a value for {flag}.");
            else options.Add(flag, args[++i]);
        }
        return options;
    }

    private static string Required(Dictionary<string, string?> options, string option) =>
        options.GetValueOrDefault(option) ?? throw new ArgumentException($"Missing {option}.");

    private static long ReadContextTarget(Dictionary<string, string?> options)
    {
        if (!options.TryGetValue("--context-target", out var value))
            return DriverContextPerCallSummary.DefaultTarget;

        return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var target) && target > 0
            ? target : throw new ArgumentException("--context-target requires a positive integer.");
    }

    private static DriverUsageInterval ReadWindow(Dictionary<string, string?> options)
    {
        var from = ReadBound(Required(options, "--from"));
        var to = ReadBound(Required(options, "--to"));
        if (from >= to) throw new ArgumentException("--from must precede --to.");
        return new(from, to);
    }

    private static DateTimeOffset ReadBound(string value) =>
        Regex.IsMatch(value, @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|[+-]\d{2}:\d{2})$", RegexOptions.CultureInvariant) &&
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var bound)
            ? bound : throw new ArgumentException("Interval bounds require ISO 8601 timestamps with an explicit UTC offset.");

    private static void Queue<T>(OrchestratorWorkspace workspace, IReadOnlyList<string> args, string verb, T payload, TextWriter output)
    {
        var attribution = CliPersistentStateRunner.ResolveOperatorIntentAttribution(args, CliPersistentStateRunner.OperatorIntentSubmissionSource.Cli);
        var id = Guid.NewGuid().ToString("N");
        var store = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        var persisted = store.EnqueueAsync(new OperatorIntentRecord(id, id, verb, OperatorIntentScopes.Workspace, null,
            JsonSerializer.Serialize(payload, OperatorIntentJson.Options), [], attribution.Actor, attribution.Channel,
            attribution.AuthenticationAssurance, DateTimeOffset.UtcNow, ActorKind: attribution.ActorKind,
            DriverSessionId: attribution.DriverSessionId)).GetAwaiter().GetResult();
        output.WriteLine($"Operator intent queued. ID {persisted.Id}, status {persisted.Status}. Poll with operator-intent-status {persisted.Id}.");
    }
}
