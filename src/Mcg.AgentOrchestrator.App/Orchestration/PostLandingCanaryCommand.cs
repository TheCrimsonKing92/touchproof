using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record PostLandingCanaryProbeResult(
    bool Green,
    PostLandingCanaryFailureReason? FailureReason,
    int ExecutedTestCount,
    string Detail,
    string SlotResolution = "ambient-grid");

internal static class PostLandingCanaryCommand
{
    internal const string SubcommandName = "__post-landing-canary";
    internal const string ResultPrefix = "CANARY_RESULT ";
    internal const string TreeOutputStoreBudgetOption = "--tree-output-store-max-bytes";

    internal static IReadOnlyList<string> CreateProbeArguments(
        string appDllPath, string sourceRoot, string fixtureRoot, long? treeOutputStoreMaxBytes)
    {
        if (treeOutputStoreMaxBytes is { } budget)
        {
            // A pending canary can still run a binary from before this option was added.
            var commandSource = Path.Combine(sourceRoot, "src", "Mcg.AgentOrchestrator.App", "Orchestration",
                "PostLandingCanaryCommand.cs");
            if (File.Exists(commandSource) && File.ReadLines(commandSource)
                .Any(line => line.Contains(TreeOutputStoreBudgetOption, StringComparison.Ordinal)))
                return [appDllPath, SubcommandName, fixtureRoot, TreeOutputStoreBudgetOption,
                    budget.ToString(CultureInfo.InvariantCulture)];
        }
        return [appDllPath, SubcommandName, fixtureRoot];
    }

    internal static int Run(
        IReadOnlyList<string> args,
        IGoalAcceptanceVerifier? acceptanceVerifier = null,
        Func<IReadOnlyList<string>, int>? completedTestCounter = null,
        Func<string, AcceptanceRunExecutionOptions, IAcceptanceAttemptExecutionOwner>? executionOwnerFactory = null)
    {
        if ((args.Count != 2 && args.Count != 4) || !args[0].Equals(SubcommandName, StringComparison.Ordinal) ||
            (args.Count == 4 && !args[2].Equals(TreeOutputStoreBudgetOption, StringComparison.Ordinal)))
        {
            Console.Error.WriteLine($"Usage: {SubcommandName} <fixture-root> [{TreeOutputStoreBudgetOption} <bytes>]");
            return 2;
        }

        long? treeOutputStoreMaxBytes = null;
        if (args.Count == 4)
        {
            if (!long.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out var maxBytes))
            {
                Console.Error.WriteLine($"{TreeOutputStoreBudgetOption} requires a non-negative 64-bit integer.");
                return 2;
            }
            treeOutputStoreMaxBytes = maxBytes;
        }

        var slotResolution = string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(
            DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable))
            ? "ambient-grid"
            : "isolated-root";
        PostLandingCanaryProbeResult probe;
        try
        {
            var verifier = acceptanceVerifier ?? new GoalAcceptanceVerifier(CrosswalkExecutableComposition.ForProcess);
            var inheritedResultsPrefix = Environment.GetEnvironmentVariable(
                GoalAcceptanceVerifier.AcceptanceAttemptTrxPrefixVariable);
            var executionOptions = new AcceptanceRunExecutionOptions(
                ResultsPrefix: string.IsNullOrWhiteSpace(inheritedResultsPrefix)
                    ? null
                    : Path.GetFullPath(inheritedResultsPrefix))
            {
                TreeOutputStoreMaxBytes = treeOutputStoreMaxBytes
            };
            executionOwnerFactory ??= static (worktreePath, options) =>
                AcceptanceExecutionOwners.CreateAttempt(worktreePath, options: options);
            var executionOwner = executionOwnerFactory(args[1], executionOptions);
            var verification = AcceptanceExecutionOwnerLifetime.Run(
                executionOwner,
                () => verifier.RunOwnedAsync(
                        args[1],
                        goalId: null,
                        changedFiles: ["tests/Mcg.AgentOrchestrator.Core.Tests/CanaryTests.cs"],
                        stableSlotIndex: null,
                        stableSlotLease: null,
                        executionOwner)
                    .GetAwaiter()
                    .GetResult());
            var resultPaths = verification.TestResultPaths ?? [];
            var executedTestCount = completedTestCounter is null
                ? TestCoverageInvariant.ReadCompletedTests(resultPaths).Count
                : completedTestCounter(resultPaths);
            probe = verification.Passed && executedTestCount > 0
                ? new PostLandingCanaryProbeResult(
                    true,
                    null,
                    executedTestCount,
                    $"accept verdict with {executedTestCount} executed test(s)",
                    slotResolution)
                : verification.Passed
                    ? new PostLandingCanaryProbeResult(
                        false,
                        PostLandingCanaryFailureReason.EmptyReceipt,
                        0,
                        "accept verdict had an empty or missing core-tests receipt",
                        slotResolution)
                    : new PostLandingCanaryProbeResult(
                        false,
                        ClassifyFailure(verification, executedTestCount),
                        executedTestCount,
                        verification.OutputTail ?? "gate returned a reject verdict",
                        slotResolution);
        }
        catch (Exception ex)
        {
            probe = new PostLandingCanaryProbeResult(
                false,
                PostLandingCanaryFailureReason.InfrastructureError,
                0,
                $"{ex.GetType().Name}: {ex.Message}",
                slotResolution);
        }

        Console.WriteLine(ResultPrefix + JsonSerializer.Serialize(
            probe,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        Console.Out.Flush();
        return probe.Green ? 0 : 1;
    }

    internal static PostLandingCanaryFailureReason ClassifyFailure(
        AcceptanceVerificationResult verification,
        int executedTestCount)
    {
        // Missing gate checks or explicit environment interference are canary-infrastructure failures.
        // A gate rejection with checks remains a verdict failure even if its reporter did not flush a TRX.
        if (verification.Checks is null or { Count: 0 } ||
            verification.Checks.Any(check =>
                AcceptanceFailureClassifications.IsEnvironmentalApparatus(check.FailureClassification)))
        {
            return PostLandingCanaryFailureReason.InfrastructureError;
        }

        return PostLandingCanaryFailureReason.Reject;
    }
}
