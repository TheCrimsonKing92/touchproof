using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

internal static class CohortLegacyRowSeedFixture
{
    internal static void SeedAdmissionRows(CohortAcceptanceStore store,
        GateReadyCandidateProjection first, GateReadyCandidateProjection second)
    {
        var members = new ConductorAcceptanceCohortSelection([first, second]).BindMembers();
        const string failedCheck = "LegacyCohortTests.Failed";
        var attributed = SaveFailedReceipt("legacy-attributed", 'a');
        SetAttribution(store, attributed, AcceptanceCohortAttributionOutcome.FirstMemberFailed,
            [new(first.GoalId, 0, first.CandidateRevision, [failedCheck])]);
        var interaction = SaveFailedReceipt("legacy-interaction", 'b');
        SetAttribution(store, interaction, AcceptanceCohortAttributionOutcome.InteractionOnly);

        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO cohort_pair_suppressions (pair_fingerprint, cohort_id, created_at)
            VALUES ($fingerprint, $cohort, $created);
            """;
        command.Parameters.AddWithValue("$fingerprint", GroupedPairFingerprint.Compute(first, second));
        command.Parameters.AddWithValue("$cohort", interaction.Identity.Value);
        command.Parameters.AddWithValue("$created", interaction.CompletedAt.ToString("O"));
        Assert.Equal(1, command.ExecuteNonQuery());

        AcceptanceCohortReceipt SaveFailedReceipt(string receiptId, char treeDigit) =>
            store.SaveGateReceipt(new(receiptId,
                AcceptanceCohortIdentity.Create(members, first.MainRevision, new string(treeDigit, 40), "legacy-manifest"),
                AcceptanceCohortGateOutcome.Failed, DateTimeOffset.UnixEpoch, 0, [failedCheck], 1, []));
    }

    internal static void SetAttribution(CohortAcceptanceStore store, AcceptanceCohortReceipt receipt,
        AcceptanceCohortAttributionOutcome attribution,
        IReadOnlyList<AcceptanceCohortAttributedMember>? members = null,
        string? source = null)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE cohort_receipts SET attribution=$attribution, attributed_members_json=$members, attribution_source=$source
            WHERE cohort_id=$cohort;
            """;
        command.Parameters.AddWithValue("$cohort", receipt.Identity.Value);
        command.Parameters.AddWithValue("$attribution", attribution.ToString());
        command.Parameters.AddWithValue("$members", JsonSerializer.Serialize(members ?? []));
        command.Parameters.AddWithValue("$source", (object?)source ?? DBNull.Value);
        Assert.Equal(1, command.ExecuteNonQuery());
    }
}
