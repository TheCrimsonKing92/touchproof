using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe. The disposable launcher frees only its own console, and window observations
// are scoped to its fixture's Node and console-host PIDs.
public sealed class ProviderStatusProbeConsoleWindowTests
{
    [Fact]
    public async Task NpmProbeDoesNotOpenVisibleNodeWindowAfterConsoleDetach()
    {
        if (!OperatingSystem.IsWindows()) return;
        var probeAssembly = typeof(ProviderStatusConsoleProbe).Assembly.Location;
        var directory = Directory.CreateTempSubdirectory("mcg-provider-console-").FullName;
        try
        {
            var dotnet = HandleListProcessLauncher.ResolveApplication("dotnet.exe");
            var start = WorkerProcessRunner.BuildDirectStartInfo(dotnet,
                [probeAssembly, "--provider-status-console"],
                directory);
            start.Environment.Remove("NODE_OPTIONS");
            using var process = HandleListProcessLauncher.Start(start);
            process.StandardInput.Close();
            using var timeout = new CancellationTokenSource(TestHangGuard.Bound);
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await TestHangGuard.CompletesWithinAsync(process.WaitForExitAsync(timeout.Token),
                    TestHangGuard.Bound, "console-less provider probe fixture exit");
                Assert.True(process.ExitCode == 0, await errors);
                using var receipt = JsonDocument.Parse(await output);
                var report = receipt.RootElement;
                var nodeFlags = report.GetProperty("nodeFlags").GetUInt32();
                if (nodeFlags == 0)
                    Assert.Contains("PowerShell console freed before Node creation.",
                        report.GetProperty("legacyDetachReceipt").GetString());
                var window = report.GetProperty("consoleWindow").GetInt64();
                var visible = report.GetProperty("consoleVisible").GetBoolean();
                var owned = report.GetProperty("newOwnedWindows");
                Assert.False((window != 0 && visible) || owned.GetArrayLength() != 0,
                    $"The npm status probe opened a visible Node console window (HWND 0x{window:x}, visible={visible}, new owned HWNDs={owned}).");
                Assert.Equal(nameof(ProviderConnectionResult.SignedIn), report.GetProperty("result").GetString());
            }
            finally
            {
                if (!process.HasExited)
                {
                    using var attached = process.AttachProcess();
                    attached.Kill(entireProcessTree: true);
                }
            }
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(directory);
        }
    }
}
