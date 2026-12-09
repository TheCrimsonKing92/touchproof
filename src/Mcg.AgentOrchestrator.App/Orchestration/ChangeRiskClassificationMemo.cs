using System.Collections.Immutable;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ChangeRiskClassificationMemo
{
    internal ChangeRiskTier? Classify(string directory, string integrationBranch, string goalBranch) =>
        Compute(directory, integrationBranch, goalBranch);

    internal static ImmutableArray<string> ReadChangedFiles(string directory, string integrationBranch, string goalBranch)
    {
        var diff = CommitPairReadMemo.Shared.ChangedFiles(directory, integrationBranch, goalBranch);
        return diff.UncacheableCommand is { Succeeded: false } ? [] : diff.Value;
    }

    private static ChangeRiskTier? Compute(string directory, string integrationBranch, string goalBranch)
    {
        try
        {
            var files = ReadChangedFiles(directory, integrationBranch, goalBranch);
            if (files.IsEmpty) return null;
            var summary = RepositoryChangeClassifier.Classify(files);
            var riskClass = LandingDecisionEngine.ClassifyRisk(summary);
            return (ChangeRiskTier)(int)riskClass;
        }
        catch
        {
            return null;
        }
    }
}
