using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliRemoteExecutorsQueryCommand
{
    internal static bool IsCommand(IReadOnlyList<string> args) => args.Count > 0 &&
        args[0].Equals("remote-executors", StringComparison.OrdinalIgnoreCase) && !CliCommandHelp.IsCommandSpecificHelp(args);

    internal static void Execute(IReadOnlyList<string> args, OrchestratorWorkspace workspace)
    {
        DateTimeOffset? since = null;
        var last = 10;
        var json = false;
        for (var i = 1; i < args.Count; i++)
        {
            if (args[i] == "--json") { json = true; continue; }
            if (args[i] is not ("--since" or "--last") || i + 1 == args.Count) { Invalid(); return; }
            var flag = args[i++];
            if (flag == "--last")
            {
                if (!int.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out last) || last <= 0) { Invalid(); return; }
            }
            else
            {
                if (!DateTimeOffset.TryParseExact(args[i],
                    ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd"],
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)) { Invalid(); return; }
                since = at.ToUniversalTime();
            }
        }
        var report = RemoteExecutorReportReader.Read(workspace, since, last);
        if (json)
        {
            Console.WriteLine(AgentReadEnvelope.Serialize(AgentReadEnvelope.RemoteExecutorsSchema,
                AgentReadEnvelope.RemoteExecutorsSchemaVersion, report, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            return;
        }
        Console.WriteLine($"unreadable_outcome_lines={report.UnreadableOutcomeLines}\tunreadable_probe_lines={report.UnreadableProbeLines}");
        Console.WriteLine("executor\tattempts\toutcomes\taccepted_share\tlast_success\tlast_probe");
        foreach (var row in report.Executors)
        {
            Console.WriteLine(FormattableString.Invariant($"{Cell(row.ExecutorId)}\t{row.Attempts}\t{JsonSerializer.Serialize(row.OutcomeCounts)}\t{row.AcceptedShare?.ToString("R", CultureInfo.InvariantCulture) ?? "null"}\t{row.LastSuccessAt?.ToString("O") ?? "null"}\t{JsonSerializer.Serialize(row.LastProbe, new JsonSerializerOptions(JsonSerializerDefaults.Web))}"));
            foreach (var attempt in row.RecentAttempts)
                Console.WriteLine(FormattableString.Invariant($"attempt\t{Cell(row.ExecutorId)}\t{attempt.ObservedAt:O}\t{Cell(attempt.GateAttemptId)}\t{Cell(attempt.Lane)}\t{Cell(attempt.Outcome)}\t{Cell(attempt.Reason)}"));
            Console.WriteLine(FormattableString.Invariant($"slots\t{Cell(row.ExecutorId)}\t{row.ConfiguredSlots?.ToString(CultureInfo.InvariantCulture) ?? "null"}\t{row.PeakConcurrentAttempts}\t{row.ConcurrentAttempts}"));
            foreach (var lane in row.Lanes)
                Console.WriteLine(FormattableString.Invariant($"lane\t{Cell(row.ExecutorId)}\t{Cell(lane.Lane)}\t{lane.Samples}\t{Seconds(lane.MedianSeconds)}\t{Seconds(lane.LastSeconds)}\t{Seconds(lane.SoloMedianSeconds)}\t{Seconds(lane.ConcurrentMedianSeconds)}"));
            Console.WriteLine($"admission\t{Cell(row.ExecutorId)}\t{(row.AdmissionEnabled is { } enabled ? enabled ? "enabled" : "disabled" : "not-configured")}");
        }
        if (RemoteShadowAgreementSummary.Read(RemoteExecutorHealthLedger.ResolveStorePath(workspace.RootDirectory), since) is { } counts)
            Console.WriteLine(RemoteShadowAgreementSummary.Format(counts));
    }
    private static string Seconds(double? value) => value?.ToString("R", CultureInfo.InvariantCulture) ?? "null";
    private static string Cell(string? value) => value is null ? "" : OneLineText.Flatten(value);
    private static void Invalid() => Console.Error.WriteLine(CliCommandHelp.RemoteExecutorsUsage);
}
