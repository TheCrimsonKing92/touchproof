using System.Collections.Frozen;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

public static class OperatorIntentBatchPolicy
{
    public static bool CanShareTick(string verb) => verb is
        OperatorIntentVerbs.CriterionEvidenceMap or
        OperatorIntentVerbs.CriterionEvidenceRecord or
        OperatorIntentVerbs.CriterionEvidenceSupersede or
        OperatorIntentVerbs.CriterionEvidenceRepair or
        OperatorIntentVerbs.CriterionEvidenceRephase or
        OperatorIntentVerbs.CriterionEvidenceBindPublication;

    internal static bool IsClarificationAnswer(OperatorIntentRecord intent)
    {
        if (intent.Verb != OperatorIntentVerbs.Answer)
            return false;

        try
        {
            return JsonSerializer.Deserialize<AnswerOperatorIntentPayload>(intent.PayloadJson, OperatorIntentJson.Options)
                is { TargetKind: OperatorAnswerTargetKind.Clarification, RouteRole: null };
        }
        catch (JsonException) { return false; }
        catch (NotSupportedException) { return false; }
    }

    internal static bool CanJoinPass(IReadOnlyList<string> appliedVerbs, OperatorIntentRecord intent) =>
        appliedVerbs.Count == 0 ||
        (CanShareTick(intent.Verb) && appliedVerbs.All(CanShareTick)) ||
        (IsClarificationAnswer(intent) && appliedVerbs.All(verb => verb == OperatorIntentVerbs.Answer));

    internal static (IReadOnlyList<OperatorIntentRecord> Prepared, IReadOnlySet<string>? RetryAnswerIds)
        SelectPreparationBatch(IEnumerable<OperatorIntentRecord> target)
    {
        var intents = target.ToArray();
        if (!intents.Any(SkipsGoalPreparation)) return (intents, null);

        // Match claim priority and stop when the next intent needs different preparation.
        var inClaimOrder = intents.OrderBy(intent => intent.Status != OperatorIntentStatus.Claimed).ToArray();
        var skipGoalPreparation = SkipsGoalPreparation(inClaimOrder[0]);
        var prepared = inClaimOrder.TakeWhile(intent => SkipsGoalPreparation(intent) == skipGoalPreparation).ToArray();
        if (!prepared.Any(intent => intent.Verb == OperatorIntentVerbs.Retry)) return (prepared, null);

        // A retry can claim an answer past the preparation boundary while it waits.
        var retryAnswerIds = intents.Where(intent => intent.Verb == OperatorIntentVerbs.Answer)
            .Select(intent => intent.Id).ToFrozenSet(StringComparer.Ordinal);
        return (prepared, retryAnswerIds);
    }

    // These intents edit a named duty and must see its stored state before any bulk publication bind.
    internal static bool SkipsGoalPreparation(OperatorIntentRecord intent) => intent.Verb is
        OperatorIntentVerbs.CriterionEvidenceSupersede or OperatorIntentVerbs.CriterionEvidenceBindPublication;

    // Clarification answers may share a pass because each writes rows keyed by its own item or intent.
    // retry reads retry-cause clarification and task lifecycle state changed by sibling intents.
    // adjudicate checks preconditions against the persisted goal version and writes decisions.
    // cancel-dispatch stops a process outside the goal snapshot.
    // verify-manual and progress transition task lifecycle state that other intents read.
    // Unknown and workspace verbs remain isolated until their own contracts prove batching safe.
}
