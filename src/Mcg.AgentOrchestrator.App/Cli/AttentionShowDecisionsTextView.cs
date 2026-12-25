using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class AttentionShowDecisionsTextView
{
    internal static void PrintThenDuties(OrchestratorWorkspace workspace, IReadOnlyCollection<Goal> goals)
    {
        var decisions = OwnerDecisionReader.ReadAsync(OwnerQuestionReadModelFactory.ForWorkspace(workspace))
            .GetAwaiter().GetResult();
        var clarificationIds = decisions.Entries.Where(entry => entry.Kind == OwnerQuestionKind.Clarification)
            .Select(entry => entry.ItemId).ToArray();
        var feasibilityIds = clarificationIds.Length == 0 ? new HashSet<string>(StringComparer.Ordinal) :
            CollaborationItemStore.OpenExisting(workspace.OrchestratorDirectory)
                .ListOpenItemsForDisplayAsync(clarificationIds).GetAwaiter().GetResult()
                .Where(FeasibilityAnswerForm.IsFeasibilityClarification).Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var now = TimeProvider.System.GetUtcNow();
        var author = new ConductorAuthorHoldReader(workspace.OrchestratorDirectory);
        Console.WriteLine($"Decisions ({decisions.Entries.Count}):");
        if (decisions.Entries.Count == 0) Console.WriteLine("  none");
        foreach (var entry in decisions.Entries)
        {
            TimeSpan? age = entry.RaisedAt is { } raisedAt
                ? TimeSpan.FromTicks(Math.Max(0, (now - raisedAt).Ticks)) : null;
            var text = entry.Text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\n    ");
            Console.WriteLine($"  [{entry.Kind}] {entry.GoalPrefix} item={entry.ItemId} age={OwnerConsoleBoardRenderer.Age(age)}: {text}");
            if (author.StorePresent && entry.Kind is OwnerQuestionKind.HumanInput or OwnerQuestionKind.Clarification)
            {
                var kind = entry.Kind == OwnerQuestionKind.HumanInput
                    ? OperatorAnswerTargetKind.HumanInput : OperatorAnswerTargetKind.Clarification;
                Console.WriteLine($"    {author.Read(entry.GoalId, kind, entry.ItemId).Describe()}");
            }
            if (entry.Kind == OwnerQuestionKind.Clarification && feasibilityIds.Contains(entry.ItemId))
                Console.WriteLine($"    answer form: {FeasibilityAnswerForm.Text}");
        }
        var reasons = decisions.HiddenByReason.Count == 0 ? "" :
            $" ({string.Join(", ", decisions.HiddenByReason.Select(pair => $"{pair.Key}={pair.Value}"))})";
        Console.WriteLine($"Hidden decisions: {decisions.Snapshot.Hidden.Count}{reasons}");
        Console.WriteLine();
        PostLandingDutiesTextView.Print(goals);
    }
}
