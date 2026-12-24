using System.Diagnostics;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

internal static class ConductorSelfHandoffFixture
{
    internal static bool WaitForHandoffParentExit(
        Process parent,
        PipeDrain stdoutDrain,
        PipeDrain stderrDrain,
        out string failure)
    {
        // The incumbent is entitled to the production successor-readiness budget. The additional
        // slack covers the two managed-host boots and this test's three-second max-duration.
        var deadline = Environment.TickCount64 + (long)(
            ConductorLoopHandoff.DefaultVerificationTimeout + TimeSpan.FromSeconds(30)).TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            var output = stdoutDrain.Text + Environment.NewLine + stderrDrain.Text;
            if (TryDescribeHandoffFailure(output, out failure))
            {
                return false;
            }

            if (parent.WaitForExit(250))
            {
                output = stdoutDrain.Text + Environment.NewLine + stderrDrain.Text;
                if (TryDescribeHandoffFailure(output, out failure))
                {
                    return false;
                }

                failure = string.Empty;
                return true;
            }
        }

        failure = $"Parent conductor did not exit within the successor-readiness budget of " +
            $"{ConductorLoopHandoff.DefaultVerificationTimeout + TimeSpan.FromSeconds(30)}.";
        return false;
    }

    private static bool TryDescribeHandoffFailure(string output, out string failure)
    {
        var marker = TryGetLineContaining(output, "LOOP_HANDOFF_FAILED");
        if (marker is not null)
        {
            failure = $"Parent conductor reported LOOP_HANDOFF_FAILED before exiting. marker={marker}; outputTail={Tail(output)}";
            return true;
        }

        failure = string.Empty;
        return false;
    }

    private static string? TryGetLineContaining(string output, string marker)
    {
        var markerStart = output.IndexOf(marker, StringComparison.Ordinal);
        if (markerStart < 0)
        {
            return null;
        }

        var lineStart = output.LastIndexOf('\n', markerStart);
        lineStart = lineStart < 0 ? 0 : lineStart + 1;
        var lineEnd = output.IndexOf('\n', markerStart);
        lineEnd = lineEnd < 0 ? output.Length : lineEnd;
        return output[lineStart..lineEnd].TrimEnd('\r');
    }

    private static string Tail(string text)
    {
        const int maximumCharacters = 4_000;
        return text.Length <= maximumCharacters ? text : text[^maximumCharacters..];
    }

    internal static void TryKillOwned(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (ArgumentException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }
}
