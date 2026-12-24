using System.Diagnostics;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.Infrastructure.Tests.ConductorBatchLoopTestsSelfHandoff;
using static Mcg.AgentOrchestrator.Infrastructure.Tests.ConductorSelfHandoffPolicyTests;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

[Xunit.Collection(TestCollections.ProcessSpawning)]
[Xunit.Trait("Isolation", "ProcessSpawningSerialized")]
public sealed class ConductorSelfHandoffRealProcessTests(ITestOutputHelper output)
    : ConductorBatchLoopTests(output)
{
    public static bool IsWindows => OperatingSystem.IsWindows();

    [Xunit.Fact(DisplayName = "BatchLoop_infrastructure_landing_drains_before_self_handoff")]
    public void BatchLoopInfrastructureLandingDrainsBeforeSelfHandoff()
    {
        var kernel = new AgentOrchestratorKernel();
        var infraGoal = CreateVerifiedSimpleGoal(kernel, "Update conductor loop");
        var runningGoal = GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), "Existing worker");
        var runningTask = runningGoal.Tasks.Single();
        StartProcess(kernel, runningGoal, runningTask, DateTimeOffset.UtcNow, "abc123");
        var landed = false;
        var order = new List<string>();
        Process? successor = null;
        var handoffRoot = CreateTempDirectory("mcg-conduct-loop-drain-real-handoff");
        var loopStartedPath = Path.Combine(handoffRoot, "loop-started");
        var driver = MakeDriver(
            getFacts: goal => goal.Id == infraGoal.Id && landed
                ? new GoalLifecycleFacts(WorkspaceExists: true, IsMerged: true, IsRecorded: true, IsCleanedUp: true)
                : new GoalLifecycleFacts(WorkspaceExists: true),
            land: goal =>
            {
                landed = true;
                return new LandingResult(goal.Id.Value, goal.Id.Value[..8], new LandingDecision.Promote(), "integration", true, "Landed");
            },
            getLandingFileScopes: _ =>
                ["src/Mcg.AgentOrchestrator.App/Orchestration/ConductorBatchLoop.cs"]);

        try
        {
            var output = AsyncLocalConsoleRouter.Capture(() =>
            {
                var summary = new ConductorBatchLoop(
                    selfRelaunch: request =>
                    {
                        order.Add("handoff");
                        var handoff = ConductorLoopHandoff.TryStartSuccessor(
                            HandoffOptions(
                                handoffRoot,
                                release: () => order.Add("authority-release"),
                                verificationTimeout: TimeSpan.FromMilliseconds(50),
                                loopStartProbe: (_, _) => File.Exists(loopStartedPath),
                                useProtocolReady: true),
                            new ConductorLoopHandoffRequest(request.Tick, TimeSpan.Zero, 0, 1),
                            launchRequest =>
                            {
                                successor = Process.Start(new ProcessStartInfo("powershell")
                                {
                                    UseShellExecute = false,
                                    CreateNoWindow = true,
                                    ArgumentList =
                                    {
                                        "-NoProfile",
                                        "-Command",
                                        $"Set-Content -LiteralPath '{launchRequest.ReadyFilePath!.Replace("'", "''", StringComparison.Ordinal)}' " +
                                        $"-Value ('LOOP_HANDOFF_READY token={launchRequest.HandoffToken} pid=' + $PID); " +
                                        $"while (-not (Test-Path -LiteralPath '{launchRequest.ActivationFilePath!.Replace("'", "''", StringComparison.Ordinal)}')) {{ Start-Sleep -Milliseconds 25 }}; " +
                                        $"Set-Content -LiteralPath '{loopStartedPath.Replace("'", "''", StringComparison.Ordinal)}' -Value started; Start-Sleep -Seconds 10"
                                    }
                                })!;
                                return new ConductLoopLaunchResult(
                                    successor.Id,
                                    launchRequest.StdoutPath,
                                    launchRequest.StderrPath,
                                    "spawnPath=test-real-process");
                            });
                        return new ConductorSelfRelaunchResult(
                            handoff.Started,
                            handoff.Started ? null : "handoff",
                            handoff.Reason,
                            handoff);
                    },
                    selfRelaunchEnabled: true).Run(
                        kernel,
                        driver,
                        ConductorAutonomyPolicy.Conservative,
                        NoStopPath(),
                        maxIterations: 5,
                        watchInterval: TimeSpan.FromMilliseconds(1),
                        sleepFunc: _ =>
                        {
                            order.Add("terminal-receipt");
                            CompleteDispatchedTask(kernel, runningGoal, runningTask, DateTimeOffset.UtcNow, "def456");
                            return false;
                        });

                Assert.True(summary.Handoff?.Started);
            });

            Assert.True(order.IndexOf("terminal-receipt") < order.IndexOf("handoff"));
            Assert.True(order.IndexOf("handoff") < order.IndexOf("authority-release"));
            Assert.Contains("LOOP_RELAUNCH_DRAIN", output, StringComparison.Ordinal);
            Assert.Contains("active=1 admitting=false", output, StringComparison.Ordinal);
            Assert.Contains("LOOP_HANDOFF", output, StringComparison.Ordinal);
            Assert.False(successor!.HasExited);
        }
        finally
        {
            if (successor is { HasExited: false })
            {
                successor.Kill(entireProcessTree: true);
                successor.WaitForExit(5000);
            }
            successor?.Dispose();
            TryDeleteDirectory(handoffRoot);
        }
    }

    [Xunit.Fact(
        Skip = "Requires Windows process semantics.",
        SkipUnless = nameof(IsWindows))]
    public void HandoffParentExitWaitFailsFastOnHandoffFailureMarker()
    {
        var root = CreateTempDirectory("mcg-conduct-loop-failed-handoff-wait");
        Process? parent = null;
        PipeDrain? stdoutDrain = null;
        PipeDrain? stderrDrain = null;
        try
        {
            var marker = "LOOP_HANDOFF_FAILED synthetic-failure-" + Guid.NewGuid().ToString("N");
            var scriptPath = Path.Combine(root, "failed-handoff.cmd");
            File.WriteAllText(scriptPath, $"@echo {marker}{Environment.NewLine}@ping -n 31 127.0.0.1 >nul{Environment.NewLine}");
            var cmdPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "cmd.exe");
            var startInfo = new ProcessStartInfo(cmdPath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = root
            };
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add(scriptPath);

            parent = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start synthetic failed-handoff parent.");
            stdoutDrain = PipeDrain.Start(parent.StandardOutput, "failed-handoff-parent-stdout");
            stderrDrain = PipeDrain.Start(parent.StandardError, "failed-handoff-parent-stderr");

            var parentExited = WaitForHandoffParentExit(parent, stdoutDrain, stderrDrain, out var failure);

            Assert.False(parentExited, $"Synthetic failed-handoff parent unexpectedly exited. failure={failure}");
            Assert.Contains(marker, failure, StringComparison.Ordinal);
        }
        finally
        {
            if (parent is not null)
            {
                TryKillOwned(parent);
                parent.Dispose();
            }

            if (stdoutDrain is not null || stderrDrain is not null)
            {
                var deadline = Environment.TickCount64 + PipeDrain.DefaultTimeoutMilliseconds;
                stdoutDrain?.Join(deadline);
                stderrDrain?.Join(deadline);
            }

            TryDeleteDirectory(root);
        }
    }
}
