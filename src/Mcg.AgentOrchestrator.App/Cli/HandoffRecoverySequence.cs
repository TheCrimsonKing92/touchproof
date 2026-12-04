namespace Mcg.AgentOrchestrator.App.Cli;

internal static class HandoffRecoverySequence
{
    internal const string Text = """
        From the affected project's repository root in PowerShell, use a checkout with the compatible build and set $env:MCG_ORCHESTRATOR_LAUNCHER_INTREE = '1'. Run .\mcg-orchestrator.cmd conductor stop --drain, wait for LOOP_DRAINED in the project's conduct-events.log, and confirm the old owner has exited. In the same shell, run .\mcg-orchestrator.cmd conductor setup --plan and inspect the plan. Then run .\mcg-orchestrator.cmd conductor setup, remove the drain file at the path printed by the stop command, and run .\mcg-orchestrator.cmd conductor start --clear-stop.
        """;
}
