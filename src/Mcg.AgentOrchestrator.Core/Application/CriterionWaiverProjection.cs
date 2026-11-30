using System.Text.Json;

namespace Mcg.AgentOrchestrator.Core;

internal static class CriterionWaiverProjection
{
    internal const string ArtifactIdentity = "goal/criterion-waivers.json";
    internal const string RefinedSpecArtifactIdentity = "goal/refined-spec.json";
    internal const string SpecificationHistoryArtifactIdentity = "goal/specification-history.json";

    internal static EffectiveAcceptanceCriteriaCorrection? SelectLatestWaiver(
        IReadOnlyList<EffectiveAcceptanceCriteriaCorrection> corrections,
        string? normalizedCriterion) =>
        corrections
            .Where(correction =>
                correction.IsWaiver &&
                string.Equals(correction.SupersededCriterion, normalizedCriterion, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(correction => correction.RecordedAt)
            .FirstOrDefault();

    internal static (byte[] Projection, byte[]? RequiredHistory)? ProjectForDelivery(
        Goal goal,
        Func<string, string>? retractHumanInput = null)
    {
        if (goal.AuthoritativeRefinedSpecVersion is not { } refinedSpecVersion)
            return null;

        retractHumanInput ??= static text => text;
        var refinedSpec = refinedSpecVersion.Spec;
        var waivers = (refinedSpec.AcceptanceCriteria ?? [])
            .Select((criterion, criterionIndex) => new
            {
                criterionIndex,
                waiver = SelectLatestWaiver(goal.EffectiveAcceptanceCriteriaCorrections, criterion?.Trim())
            })
            .Where(entry => entry.waiver is not null)
            .Select(entry => new
            {
                entry.criterionIndex,
                reason = retractHumanInput(entry.waiver!.WaiverReason!),
                actor = retractHumanInput(entry.waiver.Actor),
                recordedAt = entry.waiver.RecordedAt
            })
            .ToArray();

        var currentBriefVersion = goal.AuthoritativeBrief.Version;
        var clarificationAnswers = refinedSpec.ClarificationAnswerHistory
            .Select((answer, answerIndex) => new
            {
                answerIndex,
                answeredBriefVersion = answer.BriefVersion,
                currentBriefVersion,
                stale = answer.BriefVersion < currentBriefVersion
            })
            .ToArray();

        if (waivers.Length == 0 && !clarificationAnswers.Any(answer => answer.stale))
            return null;

        if (clarificationAnswers.Length == 0)
            return (JsonSerializer.SerializeToUtf8Bytes(new { waivers, clarificationAnswers }), null);

        // Answer indices always address the complete list in the authoritative stored version.
        var versions = goal.RefinedSpecVersions;
        var versionIndex = Enumerable.Range(0, versions.Count)
            .Last(index => ReferenceEquals(versions[index], refinedSpecVersion));
        var answerHistory = FormattableString.Invariant(
            $"{SpecificationHistoryArtifactIdentity}#/RefinedSpecVersions/{versionIndex}/Spec/ClarificationAnswerHistory");
        var requiredHistory = SerializeSpecificationHistory(goal);
        return (JsonSerializer.SerializeToUtf8Bytes(new { waivers, clarificationAnswers, answerHistory }), requiredHistory);
    }

    internal static byte[] SerializeSpecificationHistory(Goal goal) =>
        JsonSerializer.SerializeToUtf8Bytes(new { goal.BriefVersions, goal.RefinedSpecVersions });
}
