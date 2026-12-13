using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed partial class CohortAcceptanceStore
{
    private readonly string _databasePath;
    private readonly TimeProvider _clock;

    public CohortAcceptanceStore(string databasePath) : this(databasePath, TimeProvider.System)
    {
    }

    internal CohortAcceptanceStore(string databasePath, TimeProvider clock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _clock = clock;
        _databasePath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
        CohortAcceptanceStoreSetup.Setup(_databasePath);
    }

    public AcceptanceCohortReceipt SaveGateReceipt(AcceptanceCohortReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (receipt.Identity.Members.Count != 2)
        {
            throw new ArgumentException("A shared cohort receipt must reference exactly two members.", nameof(receipt));
        }
        using var connection = Open();
        var existing = ReadReceipt(connection, receipt.Identity.Value, transaction: null);
        if (existing is not null)
        {
            return existing;
        }

        ValidateInfrastructureClassification(receipt);

        if ((receipt.Outcome == AcceptanceCohortGateOutcome.Passed || receipt.ValidForLanding) &&
            (receipt.GateExitCode != 0 ||
             !(receipt.GateChecks.Count > 0
                 ? CohortTestResultEvidence.Assess(receipt.GateChecks) is { Coherent: true, Passed: true } &&
                     DeclaredPathsMatch(receipt)
                 : AcceptanceCohortGateEvidence.HasCoherentTrxEvidence(receipt.GateTestResultPaths))))
        {
            throw new ArgumentException(
                "A passing cohort receipt requires exit code zero and normalized bound TRX evidence.",
                nameof(receipt));
        }

        receipt = CaptureGateEvidence(receipt);
        if ((receipt.Outcome == AcceptanceCohortGateOutcome.Passed || receipt.ValidForLanding) &&
            !receipt.HasAuthoritativeLandingEvidence)
        {
            throw new InvalidDataException("Cohort gate evidence custody did not produce content-bound landing evidence.");
        }

        using var transaction = connection.BeginTransaction();
        existing = ReadReceipt(connection, receipt.Identity.Value, transaction);
        if (existing is not null)
        {
            transaction.Commit();
            return existing;
        }

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO cohort_receipts(
                    cohort_id, receipt_id, main_revision, combined_tree_revision, manifest_identity,
                    outcome, attribution, valid_for_landing, completed_at, gate_elapsed_ms, failed_checks_json,
                    infrastructure_reason_code, infrastructure_detail,
                    gate_exit_code, gate_test_result_paths_json, gate_evidence_artifacts_json, gate_attempt_id, gate_lane_plan_path)
                VALUES ($cohort, $receipt, $main, $tree, $manifest, $outcome, $attribution, $valid, $completed, $elapsed, $failed,
                    $infrastructureReason, $infrastructureDetail, $exitCode, $testResultPaths, $evidenceArtifacts, $gateAttempt, $gateLanePlan);
                """;
            command.Parameters.AddWithValue("$cohort", receipt.Identity.Value);
            command.Parameters.AddWithValue("$receipt", receipt.ReceiptId);
            command.Parameters.AddWithValue("$main", receipt.Identity.ObservedMainRevision);
            command.Parameters.AddWithValue("$tree", receipt.Identity.CombinedTreeRevision);
            command.Parameters.AddWithValue("$manifest", receipt.Identity.ManifestIdentity);
            command.Parameters.AddWithValue("$outcome", receipt.Outcome.ToString());
            command.Parameters.AddWithValue("$attribution", receipt.Attribution.ToString());
            command.Parameters.AddWithValue("$valid", receipt.ValidForLanding ? 1 : 0);
            command.Parameters.AddWithValue("$completed", receipt.CompletedAt.ToUniversalTime().ToString("O"));
            command.Parameters.AddWithValue("$elapsed", receipt.GateElapsedMilliseconds);
            command.Parameters.AddWithValue("$failed", JsonSerializer.Serialize(receipt.FailedChecks));
            command.Parameters.AddWithValue(
                "$infrastructureReason",
                (object?)receipt.InfrastructureReasonCode ?? DBNull.Value);
            command.Parameters.AddWithValue(
                "$infrastructureDetail",
                (object?)receipt.InfrastructureDetail ?? DBNull.Value);
            command.Parameters.AddWithValue("$exitCode", (object?)receipt.GateExitCode ?? DBNull.Value);
            command.Parameters.AddWithValue(
                "$testResultPaths",
                JsonSerializer.Serialize(receipt.GateTestResultPaths));
            command.Parameters.AddWithValue(
                "$evidenceArtifacts",
                JsonSerializer.Serialize(receipt.GateEvidenceArtifacts));
            command.Parameters.AddWithValue("$gateAttempt", (object?)receipt.GateAttemptId ?? DBNull.Value);
            command.Parameters.AddWithValue("$gateLanePlan", (object?)receipt.GateLanePlanPath ?? DBNull.Value);
            command.ExecuteNonQuery();
        }

        for (var index = 0; index < receipt.Identity.Members.Count; index++)
        {
            var member = receipt.Identity.Members[index];
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO cohort_members(
                    cohort_id, member_ordinal, goal_id, branch_revision, candidate_revision,
                    landing_paths_json, resource_keys_json, risk_tier, promotion_disposition,
                    merge_status, merge_reason, brief_version, landed)
                VALUES ($cohort, $ordinal, $goal, $branch, $candidate, $paths, $resources,
                    $risk, $promotion, $mergeStatus, $mergeReason, $briefVersion, 0);
                """;
            command.Parameters.AddWithValue("$cohort", receipt.Identity.Value);
            command.Parameters.AddWithValue("$ordinal", index);
            command.Parameters.AddWithValue("$goal", member.GoalId.Value);
            command.Parameters.AddWithValue("$branch", member.BranchRevision);
            command.Parameters.AddWithValue("$candidate", member.CandidateRevision);
            command.Parameters.AddWithValue("$paths", JsonSerializer.Serialize(member.LandingPaths));
            command.Parameters.AddWithValue("$resources", JsonSerializer.Serialize(member.ResourceKeys));
            command.Parameters.AddWithValue("$risk", member.ChangeRiskTier.ToString());
            command.Parameters.AddWithValue("$promotion", member.AutoPromotionDisposition.ToString());
            command.Parameters.AddWithValue("$mergeStatus", member.MergeStatus);
            command.Parameters.AddWithValue("$mergeReason", member.MergeReason);
            command.Parameters.AddWithValue("$briefVersion", (object?)member.BriefVersion ?? DBNull.Value);
            command.ExecuteNonQuery();
        }

        transaction.Commit();
        return receipt;
    }

    public AcceptanceCohortReceipt? TryReadReceipt(string cohortId)
    {
        using var connection = Open();
        return ReadReceipt(connection, cohortId, transaction: null);
    }

    public IReadOnlyList<AcceptanceCohortReceipt> ReadPassedReceiptsForGoal(GoalId goalId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT cohort_id FROM cohort_members WHERE goal_id=$goal ORDER BY rowid DESC;";
        command.Parameters.AddWithValue("$goal", goalId.Value);
        using var reader = command.ExecuteReader();
        var cohortIds = new List<string>();
        while (reader.Read())
        {
            cohortIds.Add(reader.GetString(0));
        }

        reader.Close();
        return cohortIds
            .Select(cohortId => ReadReceipt(connection, cohortId, transaction: null))
            .Where(receipt => receipt?.HasAuthoritativeLandingEvidence == true)
            .Cast<AcceptanceCohortReceipt>()
            .OrderByDescending(receipt => receipt.CompletedAt)
            .ThenByDescending(receipt => receipt.ReceiptId, StringComparer.Ordinal)
            .ToArray();
    }

    public IReadOnlyList<GoalFinalizedLanding> ReadFinalizedLandingsForGoal(GoalId goalId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.receipt_id, m.candidate_revision, li.combined_commit_revision
            FROM cohort_members m
            JOIN cohort_receipts r ON r.cohort_id=m.cohort_id
            JOIN cohort_landing_intents li ON li.cohort_id=r.cohort_id AND li.receipt_id=r.receipt_id
            WHERE m.goal_id=$goal AND m.landed=1 AND li.state='finalized'
              AND r.outcome='Passed' AND r.valid_for_landing=1 AND r.gate_exit_code=0
              AND NOT EXISTS (SELECT 1 FROM cohort_invalidations i WHERE i.cohort_id=r.cohort_id);
            """;
        command.Parameters.AddWithValue("$goal", goalId.Value);
        using var reader = command.ExecuteReader();
        var landings = new List<GoalFinalizedLanding>();
        while (reader.Read())
            landings.Add(new GoalFinalizedLanding(
                "cohort-receipt", reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return landings.OrderBy(landing => landing.ReceiptId, StringComparer.Ordinal).ToArray();
    }

    public AcceptanceCohortReceipt InvalidateLanding(
        string cohortId,
        AcceptanceCohortInvalidationReason reason,
        string detail)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cohortId);
        ArgumentException.ThrowIfNullOrWhiteSpace(detail);
        var result = CohortReceiptTransitions.Apply(this, new CohortReceiptEvent.Invalidate(cohortId, reason, detail), _clock);
        return result.Receipt ?? throw new InvalidOperationException("Cohort receipt was missing during invalidation.");
    }

    internal SqliteConnection Open() => SqliteStoreConnectionPolicy.Open(
        _databasePath, readOnly: false, SqliteStoreDurability.PreserveDefaults, foreignKeys: true,
        operationTag: "CohortAcceptanceStore.Open", busyTimeoutMilliseconds: 5_000, cacheMode: SqliteCacheMode.Shared);

    private AcceptanceCohortReceipt CaptureGateEvidence(AcceptanceCohortReceipt receipt)
    {
        var attemptCustodyKey = string.Join(
            ':',
            receipt.ReceiptId,
            receipt.CompletedAt.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture),
            receipt.GateElapsedMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var receiptFolder = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(attemptCustodyKey)));
        var custodyDirectory = Path.Combine(
            _databasePath + ".artifacts",
            receipt.Identity.Value,
            receiptFolder);
        Directory.CreateDirectory(custodyDirectory);

        var artifacts = new List<AcceptanceCohortEvidenceArtifact>();
        var custodyTrxPaths = new List<string>();
        var relocated = new Dictionary<string, AcceptanceCohortEvidenceArtifact>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < receipt.GateTestResultPaths.Count; index++)
        {
            var source = Path.GetFullPath(receipt.GateTestResultPaths[index]);
            if (!File.Exists(source))
            {
                if (receipt.Outcome == AcceptanceCohortGateOutcome.Passed || receipt.ValidForLanding)
                {
                    throw new InvalidDataException($"Cohort TRX evidence disappeared before custody: {source}");
                }
                continue;
            }

            var declared = receipt.GateChecks.SelectMany(check => check.AllArtifacts).SingleOrDefault(a => a.Path == source);
            var kind = declared?.Kind ?? "trx";
            if (declared is not null && !CohortTestResultEvidence.IsOwnedPath(
                    receipt.GateChecks.Single(check => check.AllArtifacts.Contains(declared)).ArtifactRoot, source))
                throw new InvalidDataException("Declared cohort artifact escaped its allocation before custody.");
            var target = Path.Combine(custodyDirectory, kind == AcceptanceCohortCheckEvidence.NormalizedFormat
                ? $"normalized-{index:D3}.ctrf.json" : $"trx-{index:D3}.trx");
            var retained = CopyContentBoundArtifact(source, target, kind);
            if (declared is not null && (declared.Sha256 != retained.Sha256 || declared.Length != retained.Length))
                throw new InvalidDataException("Declared cohort artifact changed before custody.");
            artifacts.Add(retained);
            relocated.Add(source, retained);
            custodyTrxPaths.Add(Path.GetFullPath(target));
        }

        var gateChecks = receipt.GateChecks.Select(check => check with
        {
            ArtifactRoot = Path.GetFullPath(custodyDirectory),
            Artifacts = check.Artifacts.Where(a => relocated.ContainsKey(a.Path)).Select(a => relocated[a.Path]).ToArray(),
            SupplementalArtifacts = check.SupplementalArtifacts.Where(a => relocated.ContainsKey(a.Path)).Select(a => relocated[a.Path]).ToArray()
        }).ToArray();
        if (receipt.GateChecks.Count > 0 && receipt.Outcome == AcceptanceCohortGateOutcome.Passed &&
            CohortTestResultEvidence.Assess(gateChecks) is not { Coherent: true, Passed: true })
            throw new InvalidDataException("Retained declared cohort evidence is not green.");

        var verdictBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            receipt.ReceiptId,
            CohortId = receipt.Identity.Value,
            Outcome = receipt.Outcome.ToString(),
            receipt.CompletedAt,
            receipt.GateElapsedMilliseconds,
            FailedChecks = receipt.FailedChecks.ToArray(),
            receipt.GateExitCode,
            GateChecks = gateChecks,
            GateTestResultSha256 = artifacts
                .Select(artifact => artifact.Sha256)
                .ToArray()
        });
        artifacts.Add(WriteContentBoundArtifact(
            Path.Combine(custodyDirectory, "gate-verdict.json"),
            verdictBytes,
            "gate-verdict"));

        return receipt with
        {
            GateTestResultPaths = custodyTrxPaths.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            GateEvidenceArtifacts = artifacts,
            GateChecks = gateChecks,
            DeclaredEvidenceValidated = CohortTestResultEvidence.Assess(gateChecks) is { Coherent: true, Passed: true }
        };
    }

    private static AcceptanceCohortEvidenceArtifact CopyContentBoundArtifact(
        string source,
        string target,
        string kind)
    {
        using var sourceStream = File.OpenRead(source);
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData(sourceStream));
        sourceStream.Position = 0;
        try
        {
            using var targetStream = new FileStream(
                target,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: 64 * 1024,
                FileOptions.SequentialScan);
            sourceStream.CopyTo(targetStream);
            targetStream.Flush(flushToDisk: true);
        }
        catch (IOException) when (File.Exists(target))
        {
            using var existing = File.OpenRead(target);
            var existingHash = Convert.ToHexStringLower(SHA256.HashData(existing));
            if (!existingHash.Equals(expectedHash, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Immutable cohort evidence target already contains different content: {target}");
            }
        }

        return new AcceptanceCohortEvidenceArtifact(
            kind,
            Path.GetFullPath(target),
            expectedHash,
            new FileInfo(target).Length);
    }

    private static AcceptanceCohortEvidenceArtifact WriteContentBoundArtifact(
        string target,
        byte[] content,
        string kind)
    {
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData(content));
        try
        {
            using var stream = new FileStream(
                target,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: 4096,
                FileOptions.SequentialScan);
            stream.Write(content);
            stream.Flush(flushToDisk: true);
        }
        catch (IOException) when (File.Exists(target))
        {
            using var existing = File.OpenRead(target);
            var existingHash = Convert.ToHexStringLower(SHA256.HashData(existing));
            if (!existingHash.Equals(expectedHash, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Immutable cohort evidence target already contains different content: {target}");
            }
        }

        return new AcceptanceCohortEvidenceArtifact(
            kind,
            Path.GetFullPath(target),
            expectedHash,
            content.LongLength);
    }

    internal static AcceptanceCohortReceipt? ReadReceipt(
        SqliteConnection connection,
        string cohortId,
        SqliteTransaction? transaction)
    {
        if (!cohortId.StartsWith($"{AcceptanceCohortIdentity.Version}-", StringComparison.Ordinal))
        {
            return null;
        }
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT receipt_id, main_revision, combined_tree_revision, manifest_identity, outcome,
                   attribution, valid_for_landing, completed_at, gate_elapsed_ms, failed_checks_json,
                   infrastructure_reason_code, infrastructure_detail,
                   gate_exit_code, gate_test_result_paths_json, gate_evidence_artifacts_json,
                   attributed_members_json, unrelated_failures_json, attribution_source, gate_attempt_id, gate_lane_plan_path
            FROM cohort_receipts WHERE cohort_id=$cohort;
            """;
        command.Parameters.AddWithValue("$cohort", cohortId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var receiptId = reader.GetString(0);
        var main = reader.GetString(1);
        var tree = reader.GetString(2);
        var manifest = reader.GetString(3);
        var outcome = Enum.Parse<AcceptanceCohortGateOutcome>(reader.GetString(4));
        var attribution = Enum.Parse<AcceptanceCohortAttributionOutcome>(reader.GetString(5));
        var valid = reader.GetInt32(6) == 1;
        var completed = DateTimeOffset.Parse(reader.GetString(7), System.Globalization.CultureInfo.InvariantCulture);
        var elapsed = reader.GetInt64(8);
        var failed = JsonSerializer.Deserialize<string[]>(reader.GetString(9)) ?? [];
        var infrastructureReasonCode = reader.IsDBNull(10) ? null : reader.GetString(10);
        var infrastructureDetail = reader.IsDBNull(11) ? null : reader.GetString(11);
        if (outcome == AcceptanceCohortGateOutcome.InfrastructureFailure)
        {
            infrastructureReasonCode = string.IsNullOrWhiteSpace(infrastructureReasonCode)
                ? AcceptanceCohortInfrastructureReasonCodes.LegacyUnknown
                : infrastructureReasonCode;
        }
        else
        {
            infrastructureReasonCode = null;
            infrastructureDetail = null;
        }
        int? gateExitCode = reader.IsDBNull(12) ? null : reader.GetInt32(12);
        var gateTestResultPaths = JsonSerializer.Deserialize<string[]>(reader.GetString(13)) ?? [];
        var gateEvidenceArtifacts = JsonSerializer.Deserialize<AcceptanceCohortEvidenceArtifact[]>(reader.GetString(14)) ?? [];
        var attributedMembers = JsonSerializer.Deserialize<AcceptanceCohortAttributedMember[]>(reader.GetString(15)) ?? [];
        var unrelatedFailures = JsonSerializer.Deserialize<AcceptanceCohortUnrelatedFailure[]>(reader.GetString(16)) ?? [];
        var attributionSource = reader.IsDBNull(17) ? null : reader.GetString(17);
        var gateAttemptId = reader.IsDBNull(18) ? null : reader.GetString(18);
        var gateLanePlanPath = reader.IsDBNull(19) ? null : reader.GetString(19);
        reader.Close();

        using var membersCommand = connection.CreateCommand();
        membersCommand.Transaction = transaction;
        membersCommand.CommandText = """
            SELECT goal_id, branch_revision, candidate_revision, landing_paths_json, resource_keys_json,
                   risk_tier, promotion_disposition, merge_status, merge_reason, brief_version
            FROM cohort_members WHERE cohort_id=$cohort ORDER BY member_ordinal;
            """;
        membersCommand.Parameters.AddWithValue("$cohort", cohortId);
        using var membersReader = membersCommand.ExecuteReader();
        var members = new List<AcceptanceCohortMemberBinding>(2);
        while (membersReader.Read())
        {
            members.Add(new AcceptanceCohortMemberBinding(
                new GoalId(membersReader.GetString(0)),
                membersReader.GetString(1),
                membersReader.GetString(2),
                JsonSerializer.Deserialize<string[]>(membersReader.GetString(3)) ?? [],
                JsonSerializer.Deserialize<string[]>(membersReader.GetString(4)) ?? [],
                Enum.Parse<Mcg.AgentOrchestrator.Core.Conductor.ChangeRiskTier>(membersReader.GetString(5)),
                Enum.Parse<Mcg.AgentOrchestrator.Core.Conductor.ConductorTransitionDecision>(membersReader.GetString(6)),
                membersReader.GetString(7),
                membersReader.GetString(8), membersReader.IsDBNull(9) ? null : membersReader.GetInt32(9)));
        }
        membersReader.Close();
        if (members.Count != 2)
        {
            throw new InvalidDataException($"Cohort receipt {cohortId} does not have exactly two member rows.");
        }

        var identity = AcceptanceCohortIdentity.Create(members, main, tree, manifest);
        if (!identity.Value.Equals(cohortId, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Stored cohort identity {cohortId} failed canonical reconstruction.");
        }
        AcceptanceCohortInvalidation? invalidation = null;
        using (var invalidationCommand = connection.CreateCommand())
        {
            invalidationCommand.Transaction = transaction;
            invalidationCommand.CommandText = """
                SELECT invalidation_id, reason, detail, invalidated_at, observed_main_revision,
                       combined_tree_revision, manifest_identity, ordered_member_bindings_json
                FROM cohort_invalidations
                WHERE cohort_id=$cohort
                ORDER BY invalidated_at DESC, invalidation_id DESC
                LIMIT 1;
                """;
            invalidationCommand.Parameters.AddWithValue("$cohort", cohortId);
            using var invalidationReader = invalidationCommand.ExecuteReader();
            if (invalidationReader.Read())
            {
                invalidation = new AcceptanceCohortInvalidation(
                    invalidationReader.GetString(0),
                    cohortId,
                    Enum.Parse<AcceptanceCohortInvalidationReason>(invalidationReader.GetString(1)),
                    invalidationReader.GetString(2),
                    DateTimeOffset.Parse(invalidationReader.GetString(3), System.Globalization.CultureInfo.InvariantCulture),
                    invalidationReader.GetString(4),
                    invalidationReader.GetString(5),
                    invalidationReader.GetString(6),
                    JsonSerializer.Deserialize<AcceptanceCohortMemberBinding[]>(invalidationReader.GetString(7)) ?? []);
                var invalidationIdentity = AcceptanceCohortIdentity.Create(
                    invalidation.OrderedMembers,
                    invalidation.ObservedMainRevision,
                    invalidation.CombinedTreeRevision,
                    invalidation.ManifestIdentity);
                if (!invalidation.ObservedMainRevision.Equals(identity.ObservedMainRevision, StringComparison.Ordinal) ||
                    !invalidation.CombinedTreeRevision.Equals(identity.CombinedTreeRevision, StringComparison.Ordinal) ||
                    !invalidation.ManifestIdentity.Equals(identity.ManifestIdentity, StringComparison.Ordinal) ||
                    !invalidationIdentity.Value.Equals(identity.Value, StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"Stored cohort invalidation {invalidation.InvalidationId} does not bind its receipt identity.");
                }
            }
        }

        var declaredChecks = ReadDeclaredChecks(gateEvidenceArtifacts);
        return new AcceptanceCohortReceipt(
            receiptId, identity, outcome, completed, elapsed, failed, gateExitCode,
            gateTestResultPaths, attribution, valid,
            infrastructureReasonCode, infrastructureDetail)
        {
            GateEvidenceArtifacts = gateEvidenceArtifacts,
            GateChecks = declaredChecks,
            GateAttemptId = gateAttemptId,
            GateLanePlanPath = gateLanePlanPath,
            DeclaredEvidenceValidated = CohortTestResultEvidence.Assess(declaredChecks) is { Coherent: true, Passed: true },
            Invalidation = invalidation,
            AttributedMembers = attributedMembers,
            UnrelatedFailures = unrelatedFailures,
            AttributionSource = attributionSource
        };
    }

    private static void ValidateInfrastructureClassification(AcceptanceCohortReceipt receipt)
    {
        if (receipt.Outcome == AcceptanceCohortGateOutcome.InfrastructureFailure)
        {
            if (!AcceptanceCohortInfrastructureReasonCodes.IsSingleToken(receipt.InfrastructureReasonCode))
            {
                throw new ArgumentException(
                    "An infrastructure-failure cohort receipt requires a nonblank single-token reason code.",
                    nameof(receipt));
            }
            if (receipt.InfrastructureDetail is { Length: > 256 } ||
                receipt.InfrastructureDetail?.IndexOfAny(['\r', '\n', '\t']) >= 0)
            {
                throw new ArgumentException(
                    "An infrastructure-failure cohort receipt detail must be single-line and at most 256 characters.",
                    nameof(receipt));
            }
            return;
        }

        if (receipt.InfrastructureReasonCode is not null || receipt.InfrastructureDetail is not null)
        {
            throw new ArgumentException(
                "Only infrastructure-failure cohort receipts may carry infrastructure reason evidence.",
                nameof(receipt));
        }
    }
}
