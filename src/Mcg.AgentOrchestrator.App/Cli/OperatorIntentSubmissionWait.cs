using System.Globalization;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class OperatorIntentSubmissionWait
{
    internal const string Flag = "--wait";
    private const string ValuePrefix = Flag + "=";
    private const int DefaultSeconds = 300;

    private static readonly AsyncLocal<(TimeProvider Clock, TimeSpan PollInterval, Action<TimeSpan> Delay)?>
        PollingOverride = new();

    internal static IReadOnlyList<string> Strip(IReadOnlyList<string> args, out int? waitSeconds)
    {
        waitSeconds = null;
        List<string>? remaining = null;
        for (var index = 0; index < args.Count; index++)
        {
            var arg = args[index];
            var bare = arg.Equals(Flag, StringComparison.OrdinalIgnoreCase);
            if (!bare && !arg.StartsWith(ValuePrefix, StringComparison.OrdinalIgnoreCase))
            {
                remaining?.Add(arg);
                continue;
            }

            if (waitSeconds.HasValue)
                throw new ArgumentException("Specify --wait only once.");

            var seconds = DefaultSeconds;
            if (!bare)
            {
                var value = arg.AsSpan(ValuePrefix.Length);
                if (value.ContainsAnyExceptInRange('0', '9') ||
                    !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out seconds) || seconds <= 0)
                    throw new ArgumentException("--wait=<seconds> requires an integer from 1 to 2147483647.");
            }

            waitSeconds = seconds;
            remaining = [.. args.Take(index)];
        }

        return remaining is null ? args : remaining;
    }

    internal static IReadOnlyList<string> Strip(IReadOnlyList<string> args, out bool json, out int? waitSeconds) =>
        Strip(OperatorIntentSubmissionOutput.StripJsonFlag(args, out json), json, out waitSeconds);

    internal static IReadOnlyList<string> Strip(IReadOnlyList<string> args, bool json, out int? waitSeconds)
    {
        var remaining = Strip(args, out waitSeconds);
        if (json && waitSeconds.HasValue)
            throw new ArgumentException(CliCommandHelp.GetUsage(args));
        return remaining;
    }

    internal static int RunIfRequested(string intentId, IOperatorIntentStore store, TextWriter output, int? waitSeconds) =>
        waitSeconds.HasValue ? RunIfRequested([intentId], store, output, waitSeconds) : 0;

    // The persisted-command handlers return whether the kernel state needs saving.
    internal static bool RunIfRequested(OperatorIntentRecord intent, IOperatorIntentStore store, TextWriter output, int? waitSeconds)
    {
        var exitCode = RunIfRequested(intent.Id, store, output, waitSeconds);
        if (exitCode != 0) throw new CliExitException(exitCode);
        return false;
    }

    internal static int RunIfRequested(IReadOnlyList<string> intentIds, IOperatorIntentStore store, TextWriter output, int? waitSeconds)
    {
        if (waitSeconds is not { } seconds)
            return 0;

        var (clock, pollInterval, delay) = PollingOverride.Value
            ?? (TimeProvider.System, TimeSpan.FromSeconds(1), Thread.Sleep);
        return CliCriterionEvidenceIntents.PrintStatus(
            ["operator-intent-status", .. intentIds, ValuePrefix + seconds.ToString(CultureInfo.InvariantCulture)],
            store, output, clock, pollInterval, delay);
    }

    internal static IDisposable Push(TimeProvider clock, TimeSpan pollInterval, Action<TimeSpan> delay)
    {
        var previous = PollingOverride.Value;
        PollingOverride.Value = (clock, pollInterval, delay);
        return new RestorePolling(() => PollingOverride.Value = previous);
    }

    private sealed class RestorePolling(Action restore) : IDisposable
    {
        private Action? _restore = restore;

        public void Dispose() => Interlocked.Exchange(ref _restore, null)?.Invoke();
    }
}
