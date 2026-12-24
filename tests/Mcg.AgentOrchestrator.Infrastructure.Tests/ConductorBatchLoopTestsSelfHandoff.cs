using System.Diagnostics;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// The successor must survive the close of the breakaway-permitted job that this test creates.
[Xunit.Collection("DotnetBuildSlotsHostOnly")]
[Xunit.Trait("Isolation", "DotnetBuildSlotsHostOnly")]
[Xunit.Trait("Category", "LocalHostOnly")]
public sealed class ConductorBatchLoopTestsSelfHandoff : ConductorBatchLoopTests
{
    public ConductorBatchLoopTestsSelfHandoff(ITestOutputHelper output)
        : base(output)
    {
    }

    public static bool IsWindows => OperatingSystem.IsWindows();

    [Xunit.Fact(
        DisplayName = "ConductorLoopHandoff_successor_survives_parent_job_exit_and_emits_loop_start",
        Skip = "Requires Windows process-job semantics.",
        SkipUnless = nameof(IsWindows))]
    public void ConductorLoopHandoffSuccessorSurvivesParentJobExitAndEmitsLoopStart()
    {
        var root = CreateTempDirectory("mcg-conduct-loop-runtime-handoff");
        var appAssembly = typeof(ConductorBatchLoop).Assembly.Location;
        Process? parent = null;
        PipeDrain? stdoutDrain = null;
        PipeDrain? stderrDrain = null;
        int? successorPid = null;
        ConductorSupervisorProcessIdentity? successorIdentity = null;
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            AgentCatalogStore.Save(workspace.AgentCatalogPath, AgentCatalog.Default());
            var startInfo = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = root
            };
            startInfo.ArgumentList.Add(appAssembly);
            startInfo.ArgumentList.Add("conduct");
            startInfo.ArgumentList.Add("--loop");
            startInfo.ArgumentList.Add("--daemon");
            startInfo.ArgumentList.Add("--watch");
            startInfo.ArgumentList.Add("--poll-seconds");
            startInfo.ArgumentList.Add("1");
            startInfo.ArgumentList.Add("--max-duration");
            startInfo.ArgumentList.Add("3");
            startInfo.ArgumentList.Add("--quiet");
            startInfo.Environment[OrchestratorWorkspace.RepoRootEnvironmentVariable] = root;
            startInfo.Environment[OrchestratorProjectRegistry.RegistryHomeEnvironmentVariable] = Path.Combine(root, "project-registry");
            startInfo.Environment["MCG_ORCHESTRATOR_CONDUCT_BATCH_NAME"] = "batch98";
            foreach (var key in startInfo.Environment.Keys
                         .Where(key => key.StartsWith("MCG_ORCHESTRATOR_HANDOFF_", StringComparison.Ordinal))
                         .ToArray())
            {
                // The acceptance worker may itself be a conductor successor. This child is the
                // incumbent under test and must not inherit that outer authority-transfer request.
                startInfo.Environment.Remove(key);
            }

            var bootstrapToken = Guid.NewGuid().ToString("N");
            var bootstrapActivationPath = Path.Combine(root, "bootstrap.activate");
            File.WriteAllText(bootstrapActivationPath, bootstrapToken);
            startInfo.Environment["MCG_ORCHESTRATOR_HANDOFF_READY_PATH"] = Path.Combine(root, "bootstrap.ready");
            startInfo.Environment["MCG_ORCHESTRATOR_HANDOFF_ACTIVATE_PATH"] = bootstrapActivationPath;
            startInfo.Environment["MCG_ORCHESTRATOR_HANDOFF_TOKEN"] = bootstrapToken;
            startInfo.Environment["MCG_ORCHESTRATOR_HANDOFF_INCUMBENT_PID"] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            startInfo.Environment["MCG_ORCHESTRATOR_HANDOFF_WAIT_SECONDS"] = "5";

            parent = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start parent conductor process.");
            stdoutDrain = PipeDrain.Start(parent.StandardOutput, "self-handoff-parent-stdout");
            stderrDrain = PipeDrain.Start(parent.StandardError, "self-handoff-parent-stderr");
            using (var parentJob = OwnedProcessGroup.Attach(parent))
            {
                var parentExited = WaitForHandoffParentExit(parent, stdoutDrain, stderrDrain, out var parentExitWaitFailure);
                var phaseSnapshot = CaptureHandoffPhaseSnapshot(root, parent, stdoutDrain, stderrDrain);
                _output.WriteLine(phaseSnapshot);
                Assert.True(parentExited, $"{parentExitWaitFailure} {phaseSnapshot}");
                parentJob.Dispose();
            }

            var drainDeadline = Environment.TickCount64 + PipeDrain.DefaultTimeoutMilliseconds;
            var stdoutJoined = stdoutDrain.Join(drainDeadline);
            var stderrJoined = stderrDrain.Join(drainDeadline);
            var drainsJoined = stdoutJoined && stderrJoined;
            var stdout = stdoutDrain.Text;
            var stderr = stderrDrain.Text;
            if (!drainsJoined)
            {
                var diagnostic = PipeDrain.DescribeTimeout(
                    "Parent conductor handoff",
                    PipeDrain.DefaultTimeoutMilliseconds,
                    stdoutDrain,
                    stderrDrain);
                stdout = PipeDrain.AppendDiagnostic(stdout, diagnostic);
                stderr = PipeDrain.AppendDiagnostic(stderr, diagnostic);
            }
            Assert.True(parent.ExitCode == 0, $"Parent conductor exited {parent.ExitCode}. stdout={stdout} stderr={stderr}");
            successorPid = ParseHandoffProcessId(stdout);
            successorIdentity = TestOwnedProcessStop.TryIdentify(successorPid.Value);

            Assert.True(IsProcessRunning(successorPid.Value), $"Successor pid {successorPid.Value} did not survive parent job close. stdout={stdout} stderr={stderr}");
            Assert.Contains("guard=incumbent-held-until-successor-ready", stdout, StringComparison.Ordinal);
            Assert.Contains("spawnPath=windows-createprocess", stdout, StringComparison.Ordinal);
            Assert.Contains("breakawayRequested=true", stdout, StringComparison.Ordinal);
            Assert.Contains("breakawaySucceeded=true", stdout, StringComparison.Ordinal);
            Assert.Matches("residualJobMembership=(true|false)", stdout);

            var logDirectory = Path.Combine(root, ".orchestrator", "logs");
            var conductEventsPath = Path.Combine(logDirectory, ConductEventLogWriter.CurrentFileName);
            Assert.True(WaitUntil(() =>
                File.Exists(conductEventsPath) &&
                ReadAllTextShared(conductEventsPath).Contains("LOOP_START", StringComparison.Ordinal),
                TimeSpan.FromSeconds(15)), $"Successor did not journal LOOP_START. stdout={stdout} stderr={stderr}");

            Assert.True(WaitUntil(
                () => Directory.GetFiles(logDirectory, "operator-batch99-*.out.log").Length > 0,
                TimeSpan.FromSeconds(10)),
                $"Successor did not create batch99 stdout log. stdout={stdout} stderr={stderr}");
        }
        finally
        {
            File.WriteAllText(Path.Combine(root, ConductorBatchLoop.StopFileName), "stop");
            if (successorPid is { } pid && !WaitUntil(() => !IsProcessRunning(pid), TimeSpan.FromSeconds(10)))
            {
                TestOwnedProcessStop.StopTreeIfSame(successorIdentity);
            }

            if (parent is not null)
            {
                TryKillOwned(parent);
                parent.Dispose();
            }

            TryDeleteDirectory(root);
        }
    }

    private static string CaptureHandoffPhaseSnapshot(
        string root,
        Process parent,
        PipeDrain stdoutDrain,
        PipeDrain stderrDrain)
    {
        var parentState = parent.HasExited
            ? $"exited(code={parent.ExitCode})"
            : $"running(pid={parent.Id})";
        var logDirectory = Path.Combine(root, ".orchestrator", "logs");
        var eventsPath = Path.Combine(logDirectory, ConductEventLogWriter.CurrentFileName);
        var handoffDirectory = Path.Combine(root, ".orchestrator", "handoff");
        var eventTail = ReadFileTail(eventsPath);
        var handoffFiles = DescribeFiles(handoffDirectory, "*");
        var successorLogs = DescribeFiles(logDirectory, "operator-batch99-*.*.log");

        return $"HANDOFF_PHASE_SNAPSHOT parent={parentState}; stdout={Tail(stdoutDrain.Text)}; " +
            $"stderr={Tail(stderrDrain.Text)}; conductEvents={eventTail}; handoffFiles={handoffFiles}; successorLogs={successorLogs}";
    }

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

    private static string ReadFileTail(string path) =>
        File.Exists(path) ? Tail(TryReadAllTextShared(path)) : "missing";

    private static string DescribeFiles(string directory, string pattern) =>
        !Directory.Exists(directory)
            ? "missing"
            : string.Join(",", Directory.GetFiles(directory, pattern)
                .Select(path => $"{Path.GetFileName(path)}={ReadFileTail(path)}"));

    private static string Tail(string text)
    {
        const int maximumCharacters = 4_000;
        return text.Length <= maximumCharacters ? text : text[^maximumCharacters..];
    }

    private static int ParseHandoffProcessId(string output)
    {
        foreach (var line in output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.Contains("LOOP_HANDOFF tick=", StringComparison.Ordinal) ||
                !TryReadTokenValue(line, "pid=", out var pidText) ||
                !int.TryParse(pidText, out var pid))
            {
                continue;
            }

            return pid;
        }

        throw new InvalidOperationException("Parent conductor output did not include a LOOP_HANDOFF pid.");
    }

    private static bool TryReadTokenValue(string line, string token, out string value)
    {
        var start = line.IndexOf(token, StringComparison.Ordinal);
        if (start < 0)
        {
            value = string.Empty;
            return false;
        }

        start += token.Length;
        var end = line.IndexOf(' ', start);
        value = end < 0 ? line[start..] : line[start..end];
        return value.Length > 0;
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
