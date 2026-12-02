using System.Diagnostics.Tracing;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Tracing;

namespace Mcg.ConductorHeapOwnerReport;

internal static class GcHeapSizeCounter
{
    internal static async Task<ulong?> ReadAsync(int pid)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var provider = new EventPipeProvider("System.Runtime", EventLevel.Informational, 0,
                new Dictionary<string, string> { ["EventCounterIntervalSec"] = "1" });
            using var session = await new DiagnosticsClient(pid)
                .StartEventPipeSessionAsync(provider, false, 4, deadline.Token).ConfigureAwait(false);
            var sample = new TaskCompletionSource<ulong?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task drain = Task.Run(() =>
            {
                try
                {
                    using var source = new EventPipeEventSource(session.EventStream);
                    source.Dynamic.All += data =>
                    {
                        if (data.ProviderName == "System.Runtime" && data.EventName == "EventCounters" &&
                            data.PayloadValue(0) is IDictionary<string, object> envelope &&
                            envelope.TryGetValue("Payload", out object? fields) &&
                            fields is IDictionary<string, object> payload &&
                            payload.TryGetValue("Name", out object? name) && name is "gc-heap-size" &&
                            payload.TryGetValue("Mean", out object? value) && value is double mb &&
                            double.IsFinite(mb) && mb >= 0 && mb < ulong.MaxValue / 1_000_000d)
                            sample.TrySetResult((ulong)Math.Round(mb * 1_000_000));
                    };
                    source.Process();
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException ||
                    ex.Message == "Read past end of stream.")
                {
                    // FastSerialization uses a plain Exception for an abruptly closed stream.
                }
                finally
                {
                    sample.TrySetResult(null);
                }
            });

            try
            {
                return await sample.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            finally
            {
                // Stop before disposing so the parser can consume the complete stream.
                using var stopDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    await session.StopAsync(stopDeadline.Token).ConfigureAwait(false);
                    await drain.WaitAsync(stopDeadline.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is DiagnosticsClientException or IOException or OperationCanceledException)
                {
                    session.EventStream.Dispose();
                    await drain.ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is DiagnosticsClientException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            return null;
        }
    }
}
