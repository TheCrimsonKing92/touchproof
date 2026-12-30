using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.Core;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record SoloRepairFinding(string Candidate, string Main, string Baseline, string Check,
    string Identity, string? Project, string? Request, string? BaselineCheck, bool Inherited,
    string Attempt, SoloAcceptanceArtifact? Proof, IReadOnlyList<SoloAcceptanceArtifact> CandidateArtifacts,
    IReadOnlyList<SoloAcceptanceArtifact> BaselineArtifacts, string? Reason, string? Feedback = null)
{
    // Preserve legacy group and attribution keys when the executable selection is qualified by path.
    public string? LegacyRequest { get; init; }
    public SoloRepairFailureSignature? FailureSignature { get; init; }
    public string? SiblingGroupKey { get; init; }
    public string? ProofBaselineCheck { get; init; }
    public bool LaneEnvironmentVerified { get; init; }
    public SoloRepairAttributionPair? OperatorAttributionPair { get; init; }
    public SoloRepairAttributionPair? CarriedAttributionPair { get; init; }
    internal string? RequestIdentity => LegacyRequest ?? Request;
    internal string GroupKey => SoloBaselineRepairStore.Key(Project, Identity);
    internal string LegacyGroupKey => SoloBaselineRepairStore.Key((Baseline ?? string.Empty).ToLowerInvariant(), Check, Project,
        RequestIdentity, BaselineCheck, Identity);
    internal string Key => SoloBaselineRepairStore.Key(Candidate, Main, Check, Identity);
    internal bool HasSameSelection(SoloRepairFinding other) =>
        Check == other.Check && Identity == other.Identity && Project == other.Project &&
        RequestIdentity == other.RequestIdentity && BaselineCheck == other.BaselineCheck;
    internal bool MatchesAttributionPair(string candidate, string main) => Candidate == candidate && Main == main && Baseline == main;
    internal string ClassifiedCandidate => OperatorAttributionPair?.Candidate ?? CarriedAttributionPair?.Candidate ?? Candidate;
    internal string ClassifiedMain => OperatorAttributionPair?.Main ?? CarriedAttributionPair?.Main ?? Main;
    internal SoloRepairAttributionPair AutomaticAttributionPair(string goal) =>
        CarriedAttributionPair ?? new(goal, SoloBaselineRepairStore.AttributionFindingKey(this), Candidate, Main);
    internal bool HasConflictingProofs => Reason == SoloBaselineRepairStore.ConflictingProofs;
}

internal sealed record SoloRepairGroup(string Key, string IntakePayload, string? RepairGoal,
    SoloRepairGroupState State, string IntakeIdentity, string? RetiredGoal, long? BoundAt, long? ValidatedAt)
{
    internal bool SuppliesLandingEvidence => State == SoloRepairGroupState.Bound && RepairGoal is not null;

    internal bool CanUseStoredValidation(long now) => SuppliesLandingEvidence &&
        (ValidatedAt.HasValue || IntakeIdentity == Key && !SoloBaselineRepairTransitions.BindingDeadlineReached(BoundAt, now));

    internal static SoloRepairGroupState ReadState(string? state, string? goal) => state is not null
        ? Enum.Parse<SoloRepairGroupState>(state)
        : goal is null ? SoloRepairGroupState.Reserved : SoloRepairGroupState.Bound;
}

internal readonly record struct SoloRepairDependency(SoloRepairLinkState State, long? LinkedAt, long? SatisfiedAt, long? LinkedGeneration)
{
    internal bool BlocksStoredValidation(long now) => State == SoloRepairLinkState.Escalated ||
        State == SoloRepairLinkState.Linked && SatisfiedAt is null &&
        SoloBaselineRepairTransitions.BindingDeadlineReached(LinkedAt, now);
}

internal sealed record SoloRepairFindingRetirement(SoloRepairFinding Finding, string SupersedingAttempt);
internal sealed record SoloRepairOperatorResolution(
    string Resolution, string Explanation, IReadOnlyList<string> Evidence, string IntentId, long AtUtcTicks);
internal sealed record SoloRepairEscalatedLinkRetirement(string FindingKey, int Remaining,
    SoloRepairOperatorResolution Resolution);
internal enum SoloRepairOperatorResolutionOutcome { Applied, Replayed, NoUnresolvedAttribution, FindingNotRetained }

[JsonConverter(typeof(JsonStringEnumConverter<SoloRepairCheckReason>))]
internal enum SoloRepairCheckReason
{
    [JsonStringEnumMemberName("zero-selection")]
    ZeroSelection
}

internal sealed record SoloRepairCheckReceipt(string Outcome, string Detail, IReadOnlyList<SoloAcceptanceArtifact> Artifacts,
    IReadOnlyList<SoloAcceptanceArtifact>? CandidateArtifacts = null, string? Feedback = null,
    SoloAcceptanceArtifact? Proof = null)
{
    public bool LaneEnvironmentVerified { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SoloRepairCheckTiming? Timing { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SoloRepairCheckReason? Reason { get; init; }
}
internal sealed record SoloRepairVerifierResult(string Identity, SoloRepairCheckReceipt Receipt, bool ProjectBound = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SoloRepairCheckTiming? Timing { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SoloRepairLinkedBaseline? LinkedBaseline { get; init; }
    public string? ReceiptSource { get; init; }
    public string? CandidateReceiptSource { get; init; }
}

internal sealed record SoloRepairCheckTiming(string Host, string LeaseWaitMs, string PreparationMs,
    SoloRepairArmTiming Candidate, SoloRepairArmTiming Baseline, bool Shared);
internal sealed record SoloRepairArmTiming(string TotalMs, string BuildMs, string TestMs, string Status);
internal sealed record SoloRepairLinkedBaseline(SoloAcceptanceFailureReceipt GateReceipt, SoloRepairFinding Finding,
    string CheckoutSha, string BaselineSha, bool AllowCandidatePass, string CheckName, string Host);

internal sealed class SoloBaselineRepairStore
{
    internal const string FileName = "solo-baseline-repair.db";
    internal const string ConflictingProofs = "Conflicting verifier proofs for the same revision pair and exact test.";
    internal const string ExactIdentityPassed = "The original exact identity passed.";

    internal static string CandidateDidNotConfirm(string candidate, string detail) =>
        $"The candidate arm at {candidate} did not confirm the original exact failure: {detail}";

    private readonly string _path;
    private readonly TimeProvider _clock;
    private readonly object _currencyLock = new();
    private readonly Dictionary<string, EvidenceCurrency> _currency = new(StringComparer.Ordinal);

    internal SoloBaselineRepairStore(string path, TimeProvider? clock = null)
    {
        _path = path;
        _clock = clock ?? TimeProvider.System;
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: false);
        using var command = Command(db, """
            CREATE TABLE IF NOT EXISTS solo_repair_finding (
                goal TEXT NOT NULL, identity_key TEXT NOT NULL, rank INTEGER NOT NULL, finding TEXT NOT NULL,
                retired_by_attempt TEXT, focused_retirement INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (goal, identity_key));
            CREATE INDEX IF NOT EXISTS solo_repair_finding_test ON solo_repair_finding (
                json_extract(finding, '$.Project'), json_extract(finding, '$.Identity')) WHERE rank = 3;
            CREATE TABLE IF NOT EXISTS solo_repair_group (
                group_key TEXT PRIMARY KEY, intake_payload TEXT NOT NULL, repair_goal TEXT,
                state TEXT, reserved_at_utc_ticks INTEGER, intake_ticks TEXT, bound_at_utc_ticks INTEGER,
                validated_at_utc_ticks INTEGER, intake_identity TEXT, prior_intakes TEXT,
                retired_goal TEXT, disposition_detail TEXT, disposition_at_utc_ticks INTEGER);
            CREATE TABLE IF NOT EXISTS solo_repair_dependency (
                goal TEXT NOT NULL, group_key TEXT NOT NULL, state TEXT, linked_at_utc_ticks INTEGER,
                satisfied_at_utc_ticks INTEGER, group_fault_tick TEXT, generation INTEGER, disposition_detail TEXT,
                disposition_at_utc_ticks INTEGER, PRIMARY KEY (goal, group_key));
            CREATE TABLE IF NOT EXISTS solo_repair_check (
                request_key TEXT PRIMARY KEY, result TEXT, claimed_at_utc_ticks INTEGER);
            CREATE TABLE IF NOT EXISTS solo_repair_check_execution (
                request_key TEXT PRIMARY KEY, result TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS solo_repair_revision_wait (
                goal TEXT PRIMARY KEY, state TEXT NOT NULL, missing INTEGER NOT NULL, counted_ticks TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS solo_repair_attribution_wait (
                goal TEXT NOT NULL, finding_key TEXT NOT NULL, candidate TEXT NOT NULL, main TEXT NOT NULL,
                state TEXT NOT NULL, first_wait_at_utc_ticks INTEGER NOT NULL, first_tick TEXT NOT NULL, last_tick TEXT NOT NULL,
                observation_id TEXT NOT NULL, request_key TEXT, evidence TEXT NOT NULL,
                disposition_detail TEXT, disposition_at_utc_ticks INTEGER,
                PRIMARY KEY (goal, finding_key, candidate, main));
            CREATE INDEX IF NOT EXISTS solo_repair_attribution_disposition
                ON solo_repair_attribution_wait (goal, state, candidate, main, finding_key);
            CREATE TABLE IF NOT EXISTS solo_repair_conflicting_proof (
                goal TEXT NOT NULL, identity_key TEXT NOT NULL, proof TEXT NOT NULL,
                PRIMARY KEY (goal, identity_key, proof));
            """);
        command.Transaction = transaction;
        command.ExecuteNonQuery();
        command.CommandText = "SELECT 1 FROM pragma_table_info('solo_repair_finding') WHERE name = 'retired_by_attempt'";
        if (command.ExecuteScalar() is null)
        {
            command.CommandText = "ALTER TABLE solo_repair_finding ADD COLUMN retired_by_attempt TEXT";
            command.ExecuteNonQuery();
        }
        command.CommandText = "SELECT 1 FROM pragma_table_info('solo_repair_check') WHERE name = 'claimed_at_utc_ticks'";
        if (command.ExecuteScalar() is null)
        {
            command.CommandText = "ALTER TABLE solo_repair_check ADD COLUMN claimed_at_utc_ticks INTEGER";
            command.ExecuteNonQuery();
        }
        command.CommandText = "SELECT 1 FROM pragma_table_info('solo_repair_finding') WHERE name = 'focused_retirement'";
        if (command.ExecuteScalar() is null)
        {
            command.CommandText = "ALTER TABLE solo_repair_finding ADD COLUMN focused_retirement INTEGER NOT NULL DEFAULT 0";
            command.ExecuteNonQuery();
        }
        AddBindingColumns(command, "SELECT name FROM pragma_table_info('solo_repair_group')",
            ("state", "ALTER TABLE solo_repair_group ADD COLUMN state TEXT"),
            ("reserved_at_utc_ticks", "ALTER TABLE solo_repair_group ADD COLUMN reserved_at_utc_ticks INTEGER"),
            ("intake_ticks", "ALTER TABLE solo_repair_group ADD COLUMN intake_ticks TEXT"),
            ("bound_at_utc_ticks", "ALTER TABLE solo_repair_group ADD COLUMN bound_at_utc_ticks INTEGER"),
            ("validated_at_utc_ticks", "ALTER TABLE solo_repair_group ADD COLUMN validated_at_utc_ticks INTEGER"),
            ("intake_identity", "ALTER TABLE solo_repair_group ADD COLUMN intake_identity TEXT"),
            ("prior_intakes", "ALTER TABLE solo_repair_group ADD COLUMN prior_intakes TEXT"),
            ("retired_goal", "ALTER TABLE solo_repair_group ADD COLUMN retired_goal TEXT"),
            ("disposition_detail", "ALTER TABLE solo_repair_group ADD COLUMN disposition_detail TEXT"),
            ("disposition_at_utc_ticks", "ALTER TABLE solo_repair_group ADD COLUMN disposition_at_utc_ticks INTEGER"));
        AddBindingColumns(command, "SELECT name FROM pragma_table_info('solo_repair_dependency')",
            ("state", "ALTER TABLE solo_repair_dependency ADD COLUMN state TEXT"),
            ("linked_at_utc_ticks", "ALTER TABLE solo_repair_dependency ADD COLUMN linked_at_utc_ticks INTEGER"),
            ("satisfied_at_utc_ticks", "ALTER TABLE solo_repair_dependency ADD COLUMN satisfied_at_utc_ticks INTEGER"),
            ("group_fault_tick", "ALTER TABLE solo_repair_dependency ADD COLUMN group_fault_tick TEXT"),
            ("generation", "ALTER TABLE solo_repair_dependency ADD COLUMN generation INTEGER"),
            ("disposition_detail", "ALTER TABLE solo_repair_dependency ADD COLUMN disposition_detail TEXT"),
            ("disposition_at_utc_ticks", "ALTER TABLE solo_repair_dependency ADD COLUMN disposition_at_utc_ticks INTEGER"));
        AddBindingColumns(command, "SELECT name FROM pragma_table_info('solo_repair_revision_wait')",
            ("disposition_detail", "ALTER TABLE solo_repair_revision_wait ADD COLUMN disposition_detail TEXT"),
            ("disposition_at_utc_ticks", "ALTER TABLE solo_repair_revision_wait ADD COLUMN disposition_at_utc_ticks INTEGER"));
        AddBindingColumns(command, "SELECT name FROM pragma_table_info('solo_repair_attribution_wait')",
            ("resolution", "ALTER TABLE solo_repair_attribution_wait ADD COLUMN resolution TEXT"),
            ("resolution_explanation", "ALTER TABLE solo_repair_attribution_wait ADD COLUMN resolution_explanation TEXT"),
            ("resolution_evidence", "ALTER TABLE solo_repair_attribution_wait ADD COLUMN resolution_evidence TEXT"),
            ("resolution_intent", "ALTER TABLE solo_repair_attribution_wait ADD COLUMN resolution_intent TEXT"),
            ("resolution_at_utc_ticks", "ALTER TABLE solo_repair_attribution_wait ADD COLUMN resolution_at_utc_ticks INTEGER"),
            ("resolution_carried_from_main", "ALTER TABLE solo_repair_attribution_wait ADD COLUMN resolution_carried_from_main TEXT"));
        AddBindingColumns(command, "SELECT name FROM pragma_table_info('solo_repair_finding')",
            ("escalated_link_resolution", "ALTER TABLE solo_repair_finding ADD COLUMN escalated_link_resolution TEXT"));
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS solo_repair_change_version (
                id INTEGER PRIMARY KEY CHECK (id = 1), epoch TEXT NOT NULL, version INTEGER NOT NULL);
            INSERT OR IGNORE INTO solo_repair_change_version VALUES (1, lower(hex(randomblob(16))), 0);
            """;
        command.ExecuteNonQuery();
        // Observe row changes in the same transaction as their writers so other store instances see them.
        const string advanceVersion = """
            BEGIN
                UPDATE solo_repair_change_version SET version = version + 1 WHERE id = 1;
            END;
            """;
        foreach (var operation in new[] { "INSERT", "UPDATE", "DELETE" })
        {
            command.CommandText = $"""
                CREATE TRIGGER IF NOT EXISTS solo_repair_finding_version_{operation}
                    AFTER {operation} ON solo_repair_finding {advanceVersion}
                CREATE TRIGGER IF NOT EXISTS solo_repair_group_version_{operation}
                    AFTER {operation} ON solo_repair_group {advanceVersion}
                CREATE TRIGGER IF NOT EXISTS solo_repair_dependency_version_{operation}
                    AFTER {operation} ON solo_repair_dependency {advanceVersion}
                CREATE TRIGGER IF NOT EXISTS solo_repair_check_version_{operation}
                    AFTER {operation} ON solo_repair_check {advanceVersion}
                CREATE TRIGGER IF NOT EXISTS solo_repair_check_execution_version_{operation}
                    AFTER {operation} ON solo_repair_check_execution {advanceVersion}
                CREATE TRIGGER IF NOT EXISTS solo_repair_attribution_wait_version_{operation}
                    AFTER {operation} ON solo_repair_attribution_wait {advanceVersion}
                CREATE TRIGGER IF NOT EXISTS solo_repair_conflicting_proof_version_{operation}
                    AFTER {operation} ON solo_repair_conflicting_proof {advanceVersion}
                """;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    internal (string Epoch, long Version) ReadChangeVersion()
    {
        using var db = Open();
        using var command = Command(db, "SELECT epoch, version FROM solo_repair_change_version WHERE id = 1");
        using var row = command.ExecuteReader();
        if (!row.Read()) throw new InvalidDataException("The solo repair change version is missing.");
        return (row.GetString(0), row.GetInt64(1));
    }

    private static void AddBindingColumns(SqliteCommand command, string readColumns,
        params (string Column, string AddColumn)[] migrations)
    {
        command.CommandText = readColumns;
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var rows = command.ExecuteReader())
            while (rows.Read()) present.Add(rows.GetString(0));
        foreach (var (column, addColumn) in migrations)
        {
            if (present.Contains(column)) continue;
            command.CommandText = addColumn;
            command.ExecuteNonQuery();
        }
    }

    internal static string Key(params string?[] fields) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields))).ToLowerInvariant();

    internal void Retain(string goal, IReadOnlyList<SoloRepairFinding> findings,
        Func<SoloRepairFinding, bool>? isProofAvailable = null)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        var now = TimeProvider.System.GetUtcNow().UtcTicks;
        var retained = new Dictionary<string, SoloRepairFinding>(StringComparer.Ordinal);
        foreach (var incoming in findings)
        {
            // Independently proven rows supersede missing evidence for the same revision pair.
            var finding = incoming.SiblingGroupKey is null ? incoming : incoming with { SiblingGroupKey = null };
            var rank = finding.Inherited ? 3 : finding.Reason is null ? 2 : finding.Request is not null ? 1 : 0;
            SoloRepairFinding? disputed = null;
            var (storageKey, stored) = ReadSelectionFinding(db, transaction, goal, finding);
            if (stored?.OperatorAttributionPair is not null) continue;
            var replacesUnverified = finding is { LaneEnvironmentVerified: true, Reason: null } &&
                stored is { LaneEnvironmentVerified: false };
            if (replacesUnverified && stored is { Inherited: true }) disputed = stored;
            var prior = rank is 2 or 3 && !replacesUnverified ? stored : null;
            var replaceUnavailableProof = prior is { Reason: null } && prior.Proof != finding.Proof &&
                isProofAvailable?.Invoke(prior) == false;
            if (replaceUnavailableProof && prior!.Inherited) disputed = prior;
            if (!replaceUnavailableProof && prior is not null && prior.Baseline == finding.Baseline)
            {
                if (prior.HasConflictingProofs)
                {
                    RecordConflictingProof(db, transaction, goal, storageKey, finding);
                    continue;
                }
                if (prior.Reason is null && prior.Inherited != finding.Inherited)
                {
                    RecordConflictingProof(db, transaction, goal, storageKey, prior);
                    RecordConflictingProof(db, transaction, goal, storageKey, finding);
                    if (prior.Inherited) disputed = prior;
                    finding = prior with { Inherited = false, Reason = ConflictingProofs, Feedback = null, CarriedAttributionPair = null };
                    rank = 4;
                }
            }
            var preferExactMain = rank == 2 && prior is { Inherited: false, Reason: null } &&
                prior.Baseline != finding.Baseline && finding.Baseline == finding.Main;
            using var command = Command(db, """
                INSERT INTO solo_repair_finding (goal, identity_key, rank, finding) VALUES ($goal, $key, $rank, $finding)
                ON CONFLICT (goal, identity_key) DO UPDATE SET rank = excluded.rank, finding = excluded.finding,
                    retired_by_attempt = CASE WHEN focused_retirement = 1 THEN NULL ELSE retired_by_attempt END,
                    focused_retirement = 0
                WHERE (solo_repair_finding.retired_by_attempt IS NULL OR solo_repair_finding.focused_retirement = 1)
                    AND (excluded.rank > solo_repair_finding.rank OR $preferExactMain OR $replaceUnavailableProof OR $replacesUnverified)
                """, ("$goal", goal), ("$key", storageKey), ("$rank", rank),
                ("$finding", JsonSerializer.Serialize(finding)), ("$preferExactMain", preferExactMain),
                ("$replaceUnavailableProof", replaceUnavailableProof), ("$replacesUnverified", replacesUnverified));
            command.Transaction = transaction;
            var changed = command.ExecuteNonQuery() != 0;
            if (disputed is not null) RemoveConflictingDependency(db, transaction, goal, disputed, now);
            if (changed) retained[storageKey] = finding;
        }

        // Let each row see all retained siblings before choosing its group's link.
        foreach (var (storageKey, finding) in retained)
            if (finding.Inherited) LinkInheritedFinding(db, transaction, goal, storageKey, finding, now);
        transaction.Commit();
    }

    private static void LinkInheritedFinding(SqliteConnection db, SqliteTransaction transaction, string goal,
        string storageKey, SoloRepairFinding finding, long now)
    {
        // Goal-wide dependencies would also block Developer dispatch for introduced failures in this partition.
        var groups = ReadRepairGroups(db, transaction, finding, out var reservationKey);
        var group = groups.FirstOrDefault(group => group.RepairGoal == goal) ?? PreferredGroup(groups);
        var groupKey = group?.Key ?? reservationKey;
        if (finding.FailureSignature is not null && groupKey != finding.GroupKey)
        {
            // Keep the binding reachable even if the row whose key we reused loses its proof.
            using var binding = Command(db, """
                UPDATE solo_repair_finding SET finding = $finding WHERE goal = $goal AND identity_key = $key
                """, ("$finding", JsonSerializer.Serialize(finding with { SiblingGroupKey = groupKey })),
                ("$goal", goal), ("$key", storageKey));
            binding.Transaction = transaction;
            binding.ExecuteNonQuery();
        }
        SoloBaselineRepairTransitions.Apply(transaction,
            new SoloRepairBindingEvent.Link(groupKey, goal,
                SoloBaselineRepairTransitions.ReadLinkGeneration(transaction, groupKey, goal)), now);
    }

    internal SoloRepairFinding? ReadUnresolvedAttributionFinding(string goal, string candidate, string main)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: true);
        var findingKey = SoloBaselineRepairTransitions.ReadUnresolvedAttribution(db, transaction, goal, candidate, main);
        return findingKey is null ? null : ReadResolvableFinding(db, transaction, new(goal, findingKey, candidate, main)).Finding;
    }

    internal SoloRepairOperatorResolutionOutcome ResolveUnresolvedAttribution(string goal, string? candidate, string? main,
        AttributionResolutionOperatorIntentPayload payload, string intentId, DateTimeOffset appliedAt) =>
        ResolveUnresolvedAttribution(goal, candidate, main, payload, intentId, appliedAt, out _);

    internal SoloRepairOperatorResolutionOutcome ResolveUnresolvedAttribution(string goal, string? candidate, string? main,
        AttributionResolutionOperatorIntentPayload payload, string intentId, DateTimeOffset appliedAt,
        out SoloRepairEscalatedLinkRetirement? escalatedRetirement,
        SoloRepairFailureSignature? failureSignature = null, SoloRepairFinding? signatureSource = null)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: false);
        escalatedRetirement = ReadEscalatedLinkRetirement(db, transaction, goal, intentId);
        if (escalatedRetirement is not null) return SoloRepairOperatorResolutionOutcome.Replayed;
        using (var replay = Command(db, """
            SELECT 1 FROM solo_repair_attribution_wait WHERE goal = $goal AND resolution_intent = $intent LIMIT 1
            """, ("$goal", goal), ("$intent", intentId)))
        {
            replay.Transaction = transaction;
            if (replay.ExecuteScalar() is not null) return SoloRepairOperatorResolutionOutcome.Replayed;
        }
        var retired = payload.Resolution == AttributionResolutionOperatorIntentPayload.Retired;
        if (candidate is null || main is null ||
            SoloBaselineRepairTransitions.ReadUnresolvedAttribution(db, transaction, goal, candidate, main) is not { } findingKey)
        {
            if (retired && (escalatedRetirement = RetireEscalatedLinkByOperator(db, transaction, goal, payload,
                    intentId, appliedAt.UtcTicks)) is not null)
            {
                transaction.Commit();
                return SoloRepairOperatorResolutionOutcome.Applied;
            }
            return SoloRepairOperatorResolutionOutcome.NoUnresolvedAttribution;
        }
        var pair = new SoloRepairAttributionPair(goal, findingKey, candidate, main);
        var (storageKey, finding) = ReadResolvableFinding(db, transaction, pair);
        if (finding is null || finding.Inherited &&
            (finding.OperatorAttributionPair is not { } prior || prior.Candidate != pair.Candidate || prior.Main == pair.Main))
            return SoloRepairOperatorResolutionOutcome.FindingNotRetained;

        var inherited = payload.Resolution == AttributionResolutionOperatorIntentPayload.Inherited;
        var classified = finding with
        {
            OperatorAttributionPair = pair,
            CarriedAttributionPair = null,
            Inherited = inherited,
            Baseline = inherited ? pair.Main : finding.Baseline,
            Reason = null,
            Feedback = inherited ? null : finding.Feedback ?? payload.Explanation
        };
        // Use the signature only if the retained finding and its candidate evidence still match the caller's read.
        if (inherited && failureSignature is not null && signatureSource is not null &&
            AttributionFindingKey(signatureSource) == findingKey && signatureSource.Proof == finding.Proof &&
            finding.CandidateArtifacts is { } candidateArtifacts && candidateArtifacts.SequenceEqual(signatureSource.CandidateArtifacts))
            classified = classified with { FailureSignature = failureSignature };

        using var update = retired
            ? Command(db, """
                UPDATE solo_repair_finding SET retired_by_attempt = $attempt, focused_retirement = 0
                WHERE goal = $goal AND identity_key = $key AND retired_by_attempt IS NULL
                """, ("$goal", goal), ("$key", storageKey), ("$attempt", $"operator-resolution:{intentId}"))
            : Command(db, """
                UPDATE solo_repair_finding SET rank = $rank, finding = $finding
                WHERE goal = $goal AND identity_key = $key AND retired_by_attempt IS NULL
                """, ("$goal", goal), ("$key", storageKey), ("$rank", inherited ? 3 : 2),
                ("$finding", JsonSerializer.Serialize(classified)));
        update.Transaction = transaction;
        if (update.ExecuteNonQuery() != 1 ||
            SoloBaselineRepairTransitions.ApplyOperatorResolution(transaction, pair, payload.Resolution,
                payload.Explanation, JsonSerializer.Serialize(payload.Evidence), intentId, appliedAt.UtcTicks) != 1)
            throw new InvalidOperationException("attribution-resolution-write-conflict");
        if (inherited) LinkInheritedFinding(db, transaction, goal, storageKey, classified, appliedAt.UtcTicks);
        transaction.Commit();
        return SoloRepairOperatorResolutionOutcome.Applied;
    }

    internal bool CarryOperatorResolution(SoloRepairFinding finding, SoloRepairAttributionPair source, string destinationMain)
    {
        if (source.Main == destinationMain || source.FindingKey != AttributionFindingKey(finding)) return false;
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: false);
        var (storageKey, stored) = ReadSelectionFinding(db, transaction, source.Goal, finding);
        if (stored is null || !stored.HasSameSelection(finding) || stored.OperatorAttributionPair != source ||
            stored.Reason is not null) return false;

        var destination = source with { Main = destinationMain };
        var resolution = stored.Inherited ? AttributionResolutionOperatorIntentPayload.Inherited
            : AttributionResolutionOperatorIntentPayload.Introduced;
        if (!SoloBaselineRepairTransitions.CarryOperatorResolution(transaction, source, destination, resolution))
            return false;

        using var update = Command(db, """
            UPDATE solo_repair_finding SET finding = $finding
            WHERE goal = $goal AND identity_key = $key AND retired_by_attempt IS NULL
            """, ("$goal", source.Goal), ("$key", storageKey),
            ("$finding", JsonSerializer.Serialize(stored with { OperatorAttributionPair = destination })));
        update.Transaction = transaction;
        if (update.ExecuteNonQuery() != 1) return false;
        transaction.Commit();
        return true;
    }

    internal bool CarryAutomaticAttribution(SoloRepairFinding finding, SoloRepairAttributionPair source,
        string destinationCandidate, string destinationMain, TimeProvider clock)
    {
        if (source.Main == destinationMain || source.FindingKey != AttributionFindingKey(finding)) return false;
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: false);
        var (storageKey, stored) = ReadSelectionFinding(db, transaction, source.Goal, finding);
        if (stored is not { OperatorAttributionPair: null, Reason: null } || !stored.HasSameSelection(finding) ||
            stored.Proof != finding.Proof || stored.Inherited != finding.Inherited ||
            stored.AutomaticAttributionPair(source.Goal) != source) return false;

        var destination = source with { Candidate = destinationCandidate, Main = destinationMain };
        if (!SoloBaselineRepairTransitions.CarryAutomaticAttribution(transaction, source, destination, clock.GetUtcNow().UtcTicks))
            return false;

        using var update = Command(db, """
            UPDATE solo_repair_finding SET finding = $finding
            WHERE goal = $goal AND identity_key = $key AND retired_by_attempt IS NULL
            """, ("$goal", source.Goal), ("$key", storageKey),
            ("$finding", JsonSerializer.Serialize(stored with { CarriedAttributionPair = destination })));
        update.Transaction = transaction;
        if (update.ExecuteNonQuery() != 1) return false;
        transaction.Commit();
        return true;
    }

    private static SoloRepairEscalatedLinkRetirement? RetireEscalatedLinkByOperator(SqliteConnection db,
        SqliteTransaction transaction, string goal, AttributionResolutionOperatorIntentPayload payload,
        string intentId, long now)
    {
        var findings = ReadEscalatedLinkFindings(db, transaction, goal);
        var target = findings.OrderBy(row => row.Links[0].EscalatedAt)
            .ThenBy(row => row.Links[0].GroupKey, StringComparer.Ordinal)
            .ThenBy(row => row.StorageKey, StringComparer.Ordinal).FirstOrDefault();
        if (target is null) return null;

        var audit = new SoloRepairEscalatedLinkRetirement(AttributionFindingKey(target.Finding), findings.Count - 1,
            new(payload.Resolution, payload.Explanation, payload.Evidence, intentId, now));
        if (!RetireEscalatedLinkFinding(db, transaction, goal, findings, target, $"operator-resolution:{intentId}",
                SoloRepairEscalatedReleaseReason.OperatorRetired, now, audit))
            throw new InvalidOperationException("attribution-resolution-write-conflict");
        return audit;
    }

    internal SoloRepairEscalatedLinkRetirement? ReadEscalatedLinkRetirement(string goal, string intentId)
    {
        using var db = Open();
        return ReadEscalatedLinkRetirement(db, null, goal, intentId);
    }

    private static SoloRepairEscalatedLinkRetirement? ReadEscalatedLinkRetirement(SqliteConnection db,
        SqliteTransaction? transaction, string goal, string intentId)
    {
        using var command = Command(db, """
            SELECT escalated_link_resolution FROM solo_repair_finding
            WHERE goal = $goal AND retired_by_attempt = $attempt AND escalated_link_resolution IS NOT NULL
            """, ("$goal", goal), ("$attempt", $"operator-resolution:{intentId}"));
        command.Transaction = transaction;
        return command.ExecuteScalar() is string json
            ? JsonSerializer.Deserialize<SoloRepairEscalatedLinkRetirement>(json) : null;
    }

    internal bool RetireEscalatedLinkFixedOnMain(string goal, SoloRepairFinding finding, string main, string receiptKey)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: false);
        var (key, stored) = ReadSelectionFinding(db, transaction, goal, finding);
        if (stored is not { Inherited: true } || !stored.HasSameSelection(finding) ||
            stored.Candidate != finding.Candidate || stored.Main != finding.Main || stored.Baseline != finding.Baseline ||
            stored.Attempt != finding.Attempt || main == stored.Baseline) return false;

        var findings = ReadEscalatedLinkFindings(db, transaction, goal);
        var target = findings.Find(row => row.StorageKey == key);
        if (target is null ||
            !RetireEscalatedLinkFinding(db, transaction, goal, findings, target, $"fixed-on-main:{main}:{receiptKey}",
                SoloRepairEscalatedReleaseReason.FixedOnMain, _clock.GetUtcNow().UtcTicks))
            return false;
        transaction.Commit();
        return true;
    }

    private sealed record EscalatedLink(string GroupKey, long EscalatedAt, long Generation);
    private sealed record EscalatedLinkFinding(string StorageKey, SoloRepairFinding Finding, List<EscalatedLink> Links);

    private static List<EscalatedLinkFinding> ReadEscalatedLinkFindings(SqliteConnection db, SqliteTransaction transaction,
        string goal)
    {
        var links = new List<EscalatedLink>();
        using (var command = Command(db, """
            SELECT group_key, COALESCE(disposition_at_utc_ticks, 0), COALESCE(generation, 0)
            FROM solo_repair_dependency WHERE goal = $goal AND state = 'Escalated'
            ORDER BY disposition_at_utc_ticks, group_key
            """, ("$goal", goal)))
        {
            command.Transaction = transaction;
            using var rows = command.ExecuteReader();
            while (rows.Read()) links.Add(new(rows.GetString(0), rows.GetInt64(1), rows.GetInt64(2)));
        }

        var results = new List<EscalatedLinkFinding>();
        if (links.Count == 0) return results;
        foreach (var (storageKey, finding) in ReadFindingRows(db, transaction, goal, "AND rank = 3"))
        {
            ReadTestGroups(db, transaction, finding, out var keys, out _);
            var matchingLinks = links.FindAll(link => keys.Contains(link.GroupKey));
            if (matchingLinks.Count > 0) results.Add(new(storageKey, finding, matchingLinks));
        }
        return results;
    }

    private static bool RetireEscalatedLinkFinding(SqliteConnection db, SqliteTransaction transaction, string goal,
        List<EscalatedLinkFinding> findings, EscalatedLinkFinding target, string attempt,
        SoloRepairEscalatedReleaseReason reason, long now, SoloRepairEscalatedLinkRetirement? audit = null)
    {
        if (!WriteFindingRetirement(db, transaction, goal, target.StorageKey, attempt, focused: false, audit))
            return false;
        var remainingGroups = findings.Where(row => row != target)
            .SelectMany(row => row.Links.Select(link => link.GroupKey)).ToHashSet(StringComparer.Ordinal);
        foreach (var link in target.Links.Where(link => !remainingGroups.Contains(link.GroupKey)))
        {
            var outcome = SoloBaselineRepairTransitions.Apply(transaction,
                new SoloRepairBindingEvent.ReleaseEscalated(link.GroupKey, goal, reason, attempt, link.Generation), now);
            if (outcome.Kind != SoloRepairCheckTransitionKind.Applied)
                throw new InvalidOperationException($"Escalated repair link {link.GroupKey} for {goal} could not be released: {outcome.Rejection}.");
        }
        return true;
    }

    private static (string Key, SoloRepairFinding? Finding) ReadResolvableFinding(SqliteConnection db,
        SqliteTransaction transaction, SoloRepairAttributionPair pair)
    {
        using var command = Command(db, """
            SELECT identity_key, finding FROM solo_repair_finding
            WHERE goal = $goal AND retired_by_attempt IS NULL ORDER BY identity_key
            """, ("$goal", pair.Goal));
        command.Transaction = transaction;
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            var finding = JsonSerializer.Deserialize<SoloRepairFinding>(rows.GetString(1))!;
            if (AttributionFindingKey(finding) == pair.FindingKey) return (rows.GetString(0), finding);
        }
        return ("", null);
    }

    internal bool HasConflictingProofs(string goal, SoloRepairFinding finding)
    {
        using var db = Open();
        return ReadSelectionFinding(db, null, goal, finding).Finding?.HasConflictingProofs == true;
    }

    private static (string Key, SoloRepairFinding? Finding) ReadSelectionFinding(
        SqliteConnection db, SqliteTransaction? transaction, string goal, SoloRepairFinding finding)
    {
        var prior = ReadFinding(db, transaction, goal, finding.Key);
        if (prior is null || prior.HasSameSelection(finding) ||
            (prior.Request is null || finding.Request is null) &&
            (prior.Project == finding.Project || prior.Project is null || finding.Project is null))
            return (finding.Key, prior);
        // Focused attribution can move an older finding onto a pair that already
        // has a finding for the same test label in a different selection.
        var key = Key(finding.Key, finding.Project, finding.RequestIdentity, finding.BaselineCheck);
        return (key, ReadFinding(db, transaction, goal, key));
    }

    private static SoloRepairFinding? ReadFinding(SqliteConnection db, SqliteTransaction? transaction, string goal, string key)
    {
        using var command = Command(db, "SELECT finding FROM solo_repair_finding WHERE goal = $goal AND identity_key = $key",
            ("$goal", goal), ("$key", key));
        command.Transaction = transaction;
        return command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<SoloRepairFinding>(json) : null;
    }

    private static void RecordConflictingProof(SqliteConnection db, SqliteTransaction transaction, string goal,
        string key, SoloRepairFinding finding)
    {
        using var command = Command(db, "INSERT OR IGNORE INTO solo_repair_conflicting_proof VALUES ($goal, $key, $proof)",
            ("$goal", goal), ("$key", key), ("$proof", JsonSerializer.Serialize(finding)));
        command.Transaction = transaction;
        command.ExecuteNonQuery();
    }

    private static void RemoveConflictingDependency(SqliteConnection db, SqliteTransaction transaction, string goal,
        SoloRepairFinding finding, long now)
    {
        var stillNeeded = new HashSet<string>(StringComparer.Ordinal);
        using (var remaining = Command(db, "SELECT finding FROM solo_repair_finding WHERE goal = $goal AND rank = 3",
                   ("$goal", goal)))
        {
            remaining.Transaction = transaction;
            using var rows = remaining.ExecuteReader();
            while (rows.Read())
            {
                if (JsonSerializer.Deserialize<SoloRepairFinding>(rows.GetString(0)) is not { } other ||
                    other.Project != finding.Project) continue;
                if (other.Identity == finding.Identity) return;
                if (finding.FailureSignature is not null && other.FailureSignature == finding.FailureSignature &&
                    other.Main == finding.Main)
                    stillNeeded.Add(other.SiblingGroupKey ?? other.GroupKey);
            }
        }
        var keys = ReadRepairGroups(db, transaction, finding, out _).Select(group => group.Key)
            .Concat([finding.GroupKey, finding.LegacyGroupKey, finding.SiblingGroupKey ?? finding.GroupKey])
            .Except(stillNeeded, StringComparer.Ordinal);
        foreach (var key in keys)
            SoloBaselineRepairTransitions.Apply(transaction,
                new SoloRepairBindingEvent.Withdraw(key, goal, SoloRepairWithdrawalReason.ConflictingProof,
                    SoloBaselineRepairTransitions.ReadLinkGeneration(transaction, key, goal)), now);
    }

    internal IReadOnlyList<SoloRepairFinding> ReadFindings(string goal, bool introduced = false)
    {
        using var db = Open();
        return ReadFindings(db, null, goal, introduced);
    }

    private static IReadOnlyList<SoloRepairFinding> ReadFindings(SqliteConnection db, SqliteTransaction? transaction,
        string goal, bool introduced = false) =>
        ReadFindingRows(db, transaction, goal, introduced ? "AND rank = 2" : "AND rank <> 2")
            .Select(row => row.Finding).ToArray();

    private static IEnumerable<(string StorageKey, SoloRepairFinding Finding)> ReadFindingRows(
        SqliteConnection db, SqliteTransaction? transaction, string goal, string rankFilter)
    {
        using var command = Command(db, $"""
            SELECT identity_key, finding FROM solo_repair_finding WHERE goal = $goal AND retired_by_attempt IS NULL
            {rankFilter} ORDER BY identity_key
            """, ("$goal", goal));
        command.Transaction = transaction;
        using var rows = command.ExecuteReader();
        var results = new List<(string, SoloRepairFinding)>();
        while (rows.Read()) results.Add((rows.GetString(0), JsonSerializer.Deserialize<SoloRepairFinding>(rows.GetString(1))!));
        return results;
    }

    internal bool Retire(string goal, SoloRepairFinding finding, string supersedingAttempt,
        Func<IReadOnlyList<SoloRepairFinding>, bool>? stillEligible = null, bool focusedCheck = false,
        (SoloRepairAttributionEvent.Accepted Event, long NowTicks)? retirement = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(supersedingAttempt);
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: false);
        if (!Retire(db, transaction, goal, finding, supersedingAttempt, stillEligible, focusedCheck, retirement))
            return false;
        transaction.Commit();
        return true;
    }

    internal bool RetireUnmovedPassGroup(string goal,
        IReadOnlyList<(SoloRepairFinding Finding, SoloRepairAttributionEvent.UnmovedPairPassed Evidence)> passes,
        Func<IReadOnlyList<SoloRepairFinding>, bool> stillEligible, long nowTicks)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: false);
        if (passes.Count == 0 || !stillEligible(ReadFindings(db, transaction, goal))) return false;
        foreach (var (finding, evidence) in passes)
        {
            var acceptance = new SoloRepairAttributionEvent.Accepted(evidence.Pair, evidence.Tick,
                SoloRepairAttributionAcceptance.UnmovedPairRetirement, evidence.Request, evidence.Receipt);
            if (!Retire(db, transaction, goal, finding, evidence.Request.Key, null, true, (acceptance, nowTicks)))
                return false;
        }
        transaction.Commit();
        return true;
    }

    private bool Retire(SqliteConnection db, SqliteTransaction transaction, string goal, SoloRepairFinding finding,
        string supersedingAttempt, Func<IReadOnlyList<SoloRepairFinding>, bool>? stillEligible, bool focusedCheck,
        (SoloRepairAttributionEvent.Accepted Event, long NowTicks)? retirement)
    {
        var (key, stored) = ReadSelectionFinding(db, transaction, goal, finding);
        if (stored is null || !stored.HasSameSelection(finding) || stored.Candidate != finding.Candidate ||
            stored.Main != finding.Main || stored.Attempt != finding.Attempt ||
            focusedCheck && (stored.Inherited || stored.Reason is null ||
                stored.HasConflictingProofs && !finding.HasConflictingProofs) ||
            stillEligible?.Invoke(ReadFindings(db, transaction, goal)) == false) return false;

        if (retirement is { } acceptance)
        {
            var pair = new SoloRepairAttributionPair(goal, AttributionFindingKey(stored), stored.Candidate, stored.Main);
            if (!focusedCheck || stored.HasConflictingProofs || acceptance.Event.Pair != pair ||
                acceptance.Event.Reason != SoloRepairAttributionAcceptance.UnmovedPairRetirement ||
                acceptance.Event.Request?.Key != supersedingAttempt ||
                SoloBaselineRepairTransitions.ApplyAttribution(this, transaction, acceptance.Event,
                    acceptance.NowTicks, usePairWait: false).State is not
                    (SoloRepairAttributionState.AttributionAccepted or SoloRepairAttributionState.Absent))
                return false;
        }
        return WriteFindingRetirement(db, transaction, goal, key, supersedingAttempt, focusedCheck);
    }

    private static bool WriteFindingRetirement(SqliteConnection db, SqliteTransaction transaction, string goal,
        string key, string attempt, bool focused, SoloRepairEscalatedLinkRetirement? audit = null)
    {
        using var command = Command(db, """
            UPDATE solo_repair_finding SET retired_by_attempt = $attempt, focused_retirement = $focused,
                escalated_link_resolution = $audit
            WHERE goal = $goal AND identity_key = $key AND retired_by_attempt IS NULL
            """, ("$goal", goal), ("$key", key), ("$attempt", attempt), ("$focused", focused),
            ("$audit", audit is null ? (object)DBNull.Value : JsonSerializer.Serialize(audit)));
        command.Transaction = transaction;
        return command.ExecuteNonQuery() == 1;
    }

    internal bool ReactivateFocusedRetirement(string goal, SoloRepairFindingRetirement retirement)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: false);
        var (key, stored) = ReadSelectionFinding(db, transaction, goal, retirement.Finding);
        if (stored is null || !stored.HasSameSelection(retirement.Finding)) return false;

        using var command = Command(db, """
            UPDATE solo_repair_finding SET retired_by_attempt = NULL, focused_retirement = 0
            WHERE goal = $goal AND identity_key = $key AND retired_by_attempt = $attempt AND focused_retirement = 1
            """, ("$goal", goal), ("$key", key), ("$attempt", retirement.SupersedingAttempt));
        command.Transaction = transaction;
        var changed = command.ExecuteNonQuery() != 0;
        transaction.Commit();
        return changed;
    }

    internal (IReadOnlyList<SoloRepairFinding> Active, IReadOnlyList<SoloRepairFindingRetirement> FocusedRetired)
        ReadRepairCandidates(string goal)
    {
        using var db = Open();
        using var command = Command(db, """
            SELECT finding, retired_by_attempt FROM solo_repair_finding
            WHERE goal = $goal AND rank <> 2 AND (retired_by_attempt IS NULL OR focused_retirement = 1)
            ORDER BY identity_key
            """, ("$goal", goal));
        using var rows = command.ExecuteReader();
        var active = new List<SoloRepairFinding>();
        var retired = new List<SoloRepairFindingRetirement>();
        while (rows.Read())
        {
            var finding = JsonSerializer.Deserialize<SoloRepairFinding>(rows.GetString(0))!;
            if (rows.IsDBNull(1)) active.Add(finding);
            else retired.Add(new(finding, rows.GetString(1)));
        }
        return (active, retired);
    }

    internal IReadOnlyList<SoloRepairFindingRetirement> ReadRetiredFindings(string goal)
    {
        using var db = Open();
        using var command = Command(db, """
            SELECT finding, retired_by_attempt FROM solo_repair_finding
            WHERE goal = $goal AND retired_by_attempt IS NOT NULL ORDER BY identity_key
            """, ("$goal", goal));
        using var rows = command.ExecuteReader();
        var results = new List<SoloRepairFindingRetirement>();
        while (rows.Read()) results.Add(new(JsonSerializer.Deserialize<SoloRepairFinding>(rows.GetString(0))!, rows.GetString(1)));
        return results;
    }

    internal SoloRepairGroup? ReadGroup(string key)
    {
        using var db = Open();
        return ReadGroup(db, null, key);
    }

    private static SoloRepairGroup? ReadGroup(SqliteConnection db, SqliteTransaction? transaction, string key)
    {
        using var command = Command(db, """
            SELECT intake_payload, repair_goal, state, COALESCE(intake_identity, group_key), retired_goal,
                bound_at_utc_ticks, validated_at_utc_ticks
            FROM solo_repair_group WHERE group_key = $key
            """, ("$key", key));
        command.Transaction = transaction;
        using var row = command.ExecuteReader();
        if (!row.Read()) return null;
        var goal = row.IsDBNull(1) ? null : row.GetString(1);
        return new(key, row.GetString(0), goal, SoloRepairGroup.ReadState(row.IsDBNull(2) ? null : row.GetString(2), goal),
            row.GetString(3), row.IsDBNull(4) ? null : row.GetString(4),
            row.IsDBNull(5) ? null : row.GetInt64(5), row.IsDBNull(6) ? null : row.GetInt64(6));
    }

    internal IReadOnlyList<SoloRepairGroup> ReadTestGroups(SoloRepairFinding finding) =>
        ReadTestGroups(finding, out _);

    internal IReadOnlyList<SoloRepairGroup> ReadTestGroups(SoloRepairFinding finding, out HashSet<string> keys) =>
        ReadTestGroups(finding, out keys, out _);

    internal IReadOnlyList<SoloRepairGroup> ReadTestGroups(SoloRepairFinding finding, out HashSet<string> keys,
        out string reservationKey)
    {
        using var db = Open();
        return ReadTestGroups(db, null, finding, out keys, out reservationKey);
    }

    private static IReadOnlyList<SoloRepairGroup> ReadTestGroups(SqliteConnection db, SqliteTransaction? transaction,
        SoloRepairFinding finding, out HashSet<string> keys, out string reservationKey)
    {
        keys = new(StringComparer.Ordinal) { finding.GroupKey, finding.LegacyGroupKey };
        return ReadRepairGroups(db, transaction, finding, out reservationKey, keys);
    }

    internal static SoloRepairGroup? PreferredGroup(IReadOnlyList<SoloRepairGroup> groups) =>
        groups.FirstOrDefault(group => group.State is SoloRepairGroupState.Bound or SoloRepairGroupState.Reserved) ??
        groups.FirstOrDefault();

    internal IReadOnlyDictionary<string, SoloRepairDependency> ReadDependencies(string goal)
    {
        using var db = Open();
        using var command = Command(db, """
            SELECT group_key, COALESCE(state, 'Linked'), linked_at_utc_ticks, satisfied_at_utc_ticks, COALESCE(generation, 0)
            FROM solo_repair_dependency WHERE goal = $goal
            """, ("$goal", goal));
        using var rows = command.ExecuteReader();
        var links = new Dictionary<string, SoloRepairDependency>(StringComparer.Ordinal);
        while (rows.Read())
        {
            var state = Enum.Parse<SoloRepairLinkState>(rows.GetString(1));
            links.Add(rows.GetString(0), new(state, rows.IsDBNull(2) ? null : rows.GetInt64(2),
                rows.IsDBNull(3) ? null : rows.GetInt64(3), state == SoloRepairLinkState.Linked ? rows.GetInt64(4) : null));
        }
        return links;
    }

    private static IReadOnlyList<SoloRepairGroup> ReadRepairGroups(SqliteConnection db, SqliteTransaction? transaction,
        SoloRepairFinding finding, out string reservationKey, HashSet<string>? keys = null)
    {
        var matches = ReadClassMatches(db, transaction, finding);
        // The first retained row anchors the key before intake, even if another row reaches intake first.
        var first = matches.FirstOrDefault();
        reservationKey = first?.SiblingGroupKey ?? first?.GroupKey ?? finding.GroupKey;
        return ReadTestGroups(db, transaction, finding, matches, keys).ToArray();
    }

    private static IEnumerable<SoloRepairGroup> ReadTestGroups(SqliteConnection db, SqliteTransaction? transaction,
        SoloRepairFinding finding, IReadOnlyList<SoloRepairFinding> classMatches, HashSet<string>? keys)
    {
        var legacyKey = finding.LegacyGroupKey;
        var legacy = ReadGroup(db, transaction, legacyKey);
        if (legacy is { RepairGoal: not null }) yield return legacy;
        if (ReadGroup(db, transaction, finding.GroupKey) is { } current) yield return current;

        // Legacy rows keep their original keys. Retained findings identify sibling keys for this test.
        var siblingKeys = new SortedSet<string>(StringComparer.Ordinal);
        using (var command = Command(db, """
            SELECT finding FROM solo_repair_finding WHERE rank = 3
                AND json_extract(finding, '$.Project') IS $project
                AND json_extract(finding, '$.Identity') = $identity
            """, ("$project", (object?)finding.Project ?? DBNull.Value), ("$identity", finding.Identity)))
        {
            command.Transaction = transaction;
            using var rows = command.ExecuteReader();
            while (rows.Read())
                siblingKeys.Add(JsonSerializer.Deserialize<SoloRepairFinding>(rows.GetString(0))!.LegacyGroupKey);
        }
        keys?.UnionWith(siblingKeys);
        siblingKeys.Remove(legacyKey);
        var reserved = new List<SoloRepairGroup>();
        if (legacy is { RepairGoal: null }) reserved.Add(legacy);
        foreach (var key in siblingKeys)
        {
            if (ReadGroup(db, transaction, key) is not { } sibling) continue;
            if (sibling.RepairGoal is not null) yield return sibling;
            else reserved.Add(sibling);
        }
        foreach (var group in reserved) yield return group;

        var classSiblingKeys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var sibling in classMatches)
        {
            if (sibling.SiblingGroupKey is { } sharedKey) classSiblingKeys.Add(sharedKey);
            if (sibling.Identity != finding.Identity)
            {
                classSiblingKeys.Add(sibling.GroupKey);
                classSiblingKeys.Add(sibling.LegacyGroupKey);
            }
        }
        classSiblingKeys.Remove(finding.GroupKey);
        classSiblingKeys.Remove(legacyKey);
        classSiblingKeys.ExceptWith(siblingKeys);
        keys?.UnionWith(classSiblingKeys);
        reserved.Clear();
        foreach (var key in classSiblingKeys)
        {
            if (ReadGroup(db, transaction, key) is not { } sibling) continue;
            if (sibling.RepairGoal is not null) yield return sibling;
            else reserved.Add(sibling);
        }
        foreach (var group in reserved) yield return group;
    }

    private static List<SoloRepairFinding> ReadClassMatches(SqliteConnection db, SqliteTransaction? transaction,
        SoloRepairFinding finding)
    {
        if (finding.FailureSignature is not { } signature) return [];

        using var command = Command(db, """
            SELECT finding FROM solo_repair_finding WHERE rank = 3
                AND json_extract(finding, '$.Project') IS $project
                AND json_extract(finding, '$.Main') = $main
                AND json_extract(finding, '$.FailureSignature.ClassName') = $class
                AND json_extract(finding, '$.FailureSignature.Assertion') = $assertion
            ORDER BY rowid
            """, ("$project", (object?)finding.Project ?? DBNull.Value), ("$main", finding.Main),
            ("$class", signature.ClassName), ("$assertion", signature.Assertion));
        command.Transaction = transaction;
        using var rows = command.ExecuteReader();
        var matches = new List<SoloRepairFinding>();
        while (rows.Read())
            matches.Add(JsonSerializer.Deserialize<SoloRepairFinding>(rows.GetString(0))!);
        return matches;
    }

    internal bool IsCanonicalRepair(string goal)
    {
        using var db = Open();
        using var command = Command(db, "SELECT 1 FROM solo_repair_group WHERE repair_goal = $goal LIMIT 1", ("$goal", goal));
        return command.ExecuteScalar() is not null;
    }

    internal SoloRepairGroup ReserveGroup(string key, string intakePayload, Guid? tick = null)
    {
        SoloBaselineRepairTransitions.Apply(this, new SoloRepairBindingEvent.Reserve(key, intakePayload, tick), TimeProvider.System);
        return ReadGroup(key)!;
    }

    internal SoloRepairBindingTransitionOutcome AcknowledgeRepair(string key, string goal, Guid? tick = null)
    {
        var outcome = SoloBaselineRepairTransitions.Apply(this, new SoloRepairBindingEvent.Acknowledge(key, goal, tick),
            TimeProvider.System);
        if (outcome.Rejection == SoloRepairBindingRejection.ConflictingBinding)
            throw new InvalidOperationException($"Conflicting repair goal for {key}.");
        return outcome;
    }

    internal void RemoveSelfDependency(string group, string goal) =>
        SoloBaselineRepairTransitions.Apply(this,
            new SoloRepairBindingEvent.Withdraw(group, goal, SoloRepairWithdrawalReason.SelfBinding), TimeProvider.System);

    internal SoloRepairCheckReceipt? ReadCheckExecution(string key)
    {
        using var db = Open();
        using var command = Command(db, "SELECT result FROM solo_repair_check_execution WHERE request_key = $key", ("$key", key));
        return command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<SoloRepairCheckReceipt>(json) : null;
    }

    internal SoloRepairCheckReceipt? ReadCheck(string key)
    {
        using var db = Open();
        using var command = Command(db, "SELECT result FROM solo_repair_check WHERE request_key = $key", ("$key", key));
        return command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<SoloRepairCheckReceipt>(json) : null;
    }

    internal static string NormalGateKey(string goal, string candidate, string main) => Key("normal-gate", goal, candidate, main);
    // Different recorded findings can reuse a focused request without sharing its attribution disposition.
    internal static string AttributionFindingKey(SoloRepairFinding finding) =>
        Key("attribution-finding", finding.Key, finding.Project, finding.RequestIdentity, finding.BaselineCheck);

    internal static string AttributionKey(string goal, SoloRepairFinding finding, string candidate, string main) =>
        Key("attribution-selection", goal, finding.Check, finding.Identity, candidate, main,
            finding.Project, finding.RequestIdentity, finding.BaselineCheck);

    internal static string PreviousAttributionKey(string goal, SoloRepairFinding finding, string candidate, string main) =>
        Key("attribution", goal, finding.Check, finding.Identity, candidate, main);

    internal static (string Key, bool AllowCandidatePass)[] AttributionRequests(
        string goal, SoloRepairFinding finding, string candidate, string main) =>
        [(AttributionKey(goal, finding, candidate, main), true),
         (Key("attribution-current-pair", goal, finding.Check, finding.Identity, candidate, main), true),
         (PreviousAttributionKey(goal, finding, candidate, main), false)];

    internal (string Key, bool AllowCandidatePass) ResolveAttributionRequest(
        string goal, SoloRepairFinding finding, string candidate, string main)
    {
        var requests = AttributionRequests(goal, finding, candidate, main);
        var current = requests[0];
        using var db = Open();
        using var command = Command(db, """
            SELECT claimed.request_key, COALESCE(claimed.result, executed.result)
            FROM solo_repair_check AS claimed
            LEFT JOIN solo_repair_check_execution AS executed ON executed.request_key = claimed.request_key
            WHERE claimed.request_key IN ($current, $pair, $previous)
            """, ("$current", current.Key), ("$pair", requests[1].Key), ("$previous", requests[2].Key));
        using var rows = command.ExecuteReader();
        var claims = new Dictionary<string, SoloRepairCheckReceipt?>(StringComparer.Ordinal);
        while (rows.Read())
            claims.Add(rows.GetString(0), rows.IsDBNull(1) ? null : JsonSerializer.Deserialize<SoloRepairCheckReceipt>(rows.GetString(1)));
        if (claims.ContainsKey(current.Key)) return current;
        (string Key, bool AllowCandidatePass)? recordedUnbound = null;
        (string Key, bool AllowCandidatePass)? unbound = null;
        foreach (var legacy in requests.Skip(1))
        {
            if (!claims.TryGetValue(legacy.Key, out var recorded)) continue;
            var root = ResultDirectory(legacy.Key);
            var path = Path.Combine(root, "focused-result.json");
            var identity = FocusedProofIdentity(legacy.Key, finding, candidate, main, true, legacy.AllowCandidatePass);
            if (recorded?.Proof is { } proof && proof.Path == path &&
                ReadRecordedAttributionResult(path, proof.Sha256) is { } result)
            {
                if (SelectionIdentity(result.Identity) != SelectionIdentity(identity)) continue;
                // The old unresolved envelope lacks the evidence required to promote it to a verified pass.
                if (!legacy.AllowCandidatePass && result.Receipt.Outcome == "unresolved" &&
                    result.Receipt.Detail == CandidateDidNotConfirm(candidate, ExactIdentityPassed))
                    return current;
                return legacy;
            }
            if (recorded is null && (File.Exists(path) || File.Exists(path + ".tmp")))
            {
                var retained = File.Exists(path) ? path : path + ".tmp";
                if (MatchesAttributionProof(retained, root, identity)) return legacy;
                continue;
            }
            if (recorded is not null)
                recordedUnbound ??= legacy;
            else
                unbound ??= legacy;
        }
        // Without its selection binding, a recorded execution may belong to any matching selection.
        // Reuse it to preserve the budget. ReadVerifiedCheck still requires exact evidence to route.
        if (recordedUnbound is { } spent) return spent;

        // Older keys omit selection scope. A charge without a readable binding can be reused
        // when the retained findings identify a single selection for that check and test.
        if (unbound is { } charge && ReadFindings(goal).All(other =>
            other.Check != finding.Check || other.Identity != finding.Identity ||
            other.Request is null || other.HasSameSelection(finding)))
            return charge;
        return current;
    }

    private static SoloRepairVerifierResult? ReadRecordedAttributionResult(string path, string digest)
    {
        try
        {
            // The authenticated envelope binds the charge even if its execution artifacts are gone.
            return ReadVerifierEnvelope(path, digest).Result;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static bool MatchesAttributionProof(string path, string root, string identity)
    {
        try
        {
            ReadVerifierResult(path, root, identity);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return false;
        }
    }
    internal static string ValidationKey(SoloRepairFinding finding, string main) => Key("validation", finding.GroupKey, main);

    internal SoloRepairCheckReceipt? ReadRepairValidation(SoloRepairFinding finding, string main) =>
        ReadRepairValidation(finding, main, out _);

    internal SoloRepairCheckReceipt? ReadRepairValidation(SoloRepairFinding finding, string main, out string receiptKey)
    {
        receiptKey = ValidationKey(finding, main);
        if (ReadVerifiedCheck(receiptKey, FocusedProofIdentity(receiptKey, finding, main, main, false, false)) is { } current)
            return current;
        var legacyKey = Key("validation", finding.LegacyGroupKey, main);
        if (ReadVerifiedCheck(legacyKey, FocusedProofIdentity(legacyKey, finding, main, main, false, false))
            is not { Outcome: "passed" } legacy) return null;
        receiptKey = legacyKey;
        return legacy;
    }

    internal static bool HasExactReplacement(SoloRepairFinding finding, IReadOnlyList<SoloRepairFinding> findings,
        string candidate, string main) =>
        findings.Any(other => other.Check == finding.Check &&
            (finding.Identity.Length == 0 && other.Identity.Length > 0 &&
                other.Candidate == finding.Candidate && other.Main == finding.Main ||
             finding.Identity.Length > 0 && other.Key != finding.Key && other.Inherited &&
                other.HasSameSelection(finding) &&
                other.MatchesAttributionPair(candidate, main)));

    internal bool IsEvidenceCurrent(string goal, IReadOnlyList<SoloRepairFinding> findings, string? candidate, string? main)
    {
        // Currency also has callers that supply their own findings independently of the store.
        var findingSet = Digest(JsonSerializer.SerializeToUtf8Bytes(findings));
        lock (_currencyLock)
        {
            while (true)
            {
                var version = ReadChangeVersion();
                if (_currency.TryGetValue(goal, out var cached) && cached.Candidate == candidate &&
                    cached.Main == main && cached.FindingSet == findingSet && cached.Version == version &&
                    cached.Files?.CompareCurrent() == true && cached.IsUsableAt(_clock.GetUtcNow().UtcTicks) &&
                    ReadChangeVersion() == version)
                    return cached.Current;

                _currency.Remove(goal);
                var files = EvidenceFiles.Capture(EvidenceResultEnvelopes(goal, findings, candidate, main));
                var now = _clock.GetUtcNow().UtcTicks;
                var deadlines = new HashSet<long>();
                var current = ComputeEvidenceCurrency(goal, findings, candidate, main, now, deadlines);
                var unchanged = files?.CompareCurrent();
                var entry = new EvidenceCurrency(candidate, main, findingSet, version, files, now, deadlines, current);
                if (ReadChangeVersion() != version || unchanged == false || !entry.IsUsableAt(_clock.GetUtcNow().UtcTicks))
                    continue;

                if (unchanged == true) _currency[goal] = entry;
                return current;
            }
        }
    }

    private sealed record EvidenceCurrency(string? Candidate, string? Main, string FindingSet,
        (string Epoch, long Version) Version, EvidenceFiles? Files, long ComputedAt, HashSet<long> Deadlines, bool Current)
    {
        internal bool IsUsableAt(long now) => now >= ComputedAt && Deadlines.All(start =>
            SoloBaselineRepairTransitions.BindingDeadlineReached(start, now) ==
            SoloBaselineRepairTransitions.BindingDeadlineReached(start, ComputedAt));
    }

    private IEnumerable<string> EvidenceResultEnvelopes(string goal, IReadOnlyList<SoloRepairFinding> findings,
        string? candidate, string? main)
    {
        if (candidate is null || main is null) yield break;
        foreach (var finding in findings)
        {
            if (finding.Inherited)
            {
                yield return Path.Combine(ResultDirectory(ValidationKey(finding, main)), "focused-result.json");
                yield return Path.Combine(ResultDirectory(Key("validation", finding.LegacyGroupKey, main)), "focused-result.json");
            }
            else if (finding.OperatorAttributionPair is null && (finding.Candidate != candidate || finding.Main != main))
            {
                foreach (var request in AttributionRequests(goal, finding, candidate, main))
                {
                    var envelope = Path.Combine(ResultDirectory(request.Key), "focused-result.json");
                    yield return envelope;
                    yield return envelope + ".tmp";
                }
            }
        }
    }

    private bool ComputeEvidenceCurrency(string goal, IReadOnlyList<SoloRepairFinding> findings,
        string? candidate, string? main, long now, HashSet<long> deadlines)
    {
        if (SoloBaselineRepairTransitions.ReadEscalatedAttribution(this, goal, candidate, main) is not null) return false;
        if (findings.Count == 0) return true;
        if (candidate is null || main is null) return false;
        var dependencies = new Lazy<IReadOnlyDictionary<string, SoloRepairDependency>>(() => ReadDependencies(goal));
        return findings.All(finding => finding.Inherited
            ? ReadRepairValidation(finding, main)?.Outcome == "passed" &&
                AllowsStoredRepairValidation(finding, goal, dependencies.Value, now, deadlines)
            : finding.OperatorAttributionPair is null && (HasExactReplacement(finding, findings, candidate, main) ||
                ((finding.Candidate != candidate || finding.Main != main) &&
                 IsVerifiedAttributionPass(goal, finding, candidate, main))));
    }

    private bool AllowsStoredRepairValidation(SoloRepairFinding finding, string goal,
        IReadOnlyDictionary<string, SoloRepairDependency> dependencies, long now, HashSet<long> deadlines)
    {
        var groups = ReadTestGroups(finding, out var keys);
        // Retain time inputs behind short-circuiting as well as the predicates exercised this time.
        foreach (var group in groups)
            if (group.BoundAt is { } boundAt) deadlines.Add(boundAt);
        foreach (var key in keys)
            if (dependencies.GetValueOrDefault(key).LinkedAt is { } linkedAt) deadlines.Add(linkedAt);
        return AllowsStoredRepairBinding(groups, now) &&
            groups.All(group => group.RepairGoal != goal) &&
            !keys.Any(key => dependencies.GetValueOrDefault(key).BlocksStoredValidation(now));
    }

    internal static bool AllowsStoredRepairBinding(IReadOnlyList<SoloRepairGroup> groups, long now) =>
        groups.Any(group => group.CanUseStoredValidation(now)) ||
        PreferredGroup(groups) is null or { State: SoloRepairGroupState.Reserved };

    private bool IsVerifiedAttributionPass(string goal, SoloRepairFinding finding, string candidate, string main)
    {
        var (key, allowCandidatePass) = ResolveAttributionRequest(goal, finding, candidate, main);
        return ReadVerifiedCheck(key, FocusedProofIdentity(key, finding, candidate, main,
            runBaseline: true, allowCandidatePass: allowCandidatePass))?.Outcome == "passed";
    }

    internal string ResultDirectory(string key) => Path.Combine(Path.GetDirectoryName(_path)!, "solo-repair-results", key);

    internal static string FocusedProofIdentity(string key, SoloRepairFinding finding, string checkout, string main,
        bool runBaseline, bool allowCandidatePass) => !runBaseline && key == ValidationKey(finding, main)
        ? Key("focused-repair-validation-v1", key, checkout, main, finding.Project, finding.Identity)
        : Key("focused-repair-result-v1", key, checkout, main,
            runBaseline.ToString(), allowCandidatePass.ToString(), finding.RequestIdentity, finding.Check, finding.Identity,
            finding.Project, finding.BaselineCheck) + (runBaseline ? GateOrigin(finding) : "");

    // The request carries the original proof binding independently of an unstaged envelope.
    // Keep the selection component compatible with receipts written before gate reuse.
    private static string GateOrigin(SoloRepairFinding finding) =>
        finding.Proof is { } proof && Path.GetFileName(proof.Path) == "proof.json"
            ? "." + Key("solo-gate-origin-v1", finding.Attempt, finding.Candidate, finding.Main, proof.Path, proof.Sha256)
            : "";

    private static string SelectionIdentity(string identity) => identity.Split('.', 2)[0];

    internal SoloRepairCheckReceipt? ReadVerifiedCheck(string key, string identity) =>
        VerifyCheckReceipt(key, identity, ReadCheck(key));

    internal SoloRepairCheckReceipt? VerifyCheckReceipt(string key, string identity, SoloRepairCheckReceipt? stored)
    {
        if (stored is null || stored.Outcome == "unresolved") return stored;
        var root = ResultDirectory(key);
        if (stored.Proof is { } proof && proof.Path == Path.Combine(root, "focused-result.json"))
        {
            try
            {
                var verified = ReadVerifierResult(proof.Path, root, identity, proof.Sha256);
                if (verified.Outcome == stored.Outcome && verified.Artifacts.Count > 0)
                    return verified;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                return new("unresolved", ex.Message, []);
            }
        }
        return new("unresolved", "The completed check is missing matching focused verifier evidence.", []);
    }

    internal static SoloRepairCheckReceipt ReadVerifierResult(string path, string root, string identity, string? expectedDigest = null)
    {
        var (result, digest) = ReadVerifierEnvelope(path, expectedDigest);
        var selection = SelectionIdentity(identity);
        if (SelectionIdentity(result.Identity) != selection)
            throw new InvalidDataException("The focused verifier result does not match its repair request.");
        var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var artifact in result.Receipt.Artifacts.Concat(result.Receipt.CandidateArtifacts ?? []))
        {
            if (artifact is null || !Path.GetFullPath(artifact.Path).StartsWith(prefix,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidDataException("solo-foreign-artifact");
            if (Digest(File.ReadAllBytes(artifact.Path)) != artifact.Sha256)
                throw new InvalidDataException("solo-artifact-digest-mismatch");
        }
        var receipt = result.ProjectBound || result.Receipt.Outcome == "unresolved"
            ? result.Receipt
            : new SoloRepairCheckReceipt("unresolved", "The retained focused result predates test-project binding.", []);
        if (receipt.Outcome != "unresolved" && !receipt.LaneEnvironmentVerified)
            receipt = new("unresolved", "The retained focused result predates lane environment verification.", []);
        if (result.LinkedBaseline is { } link)
        {
            var key = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)));
            var origin = identity[selection.Length..];
            if (link.GateReceipt is null || link.Finding is null ||
                (origin.Length == 0 ? expectedDigest is null : origin != GateOrigin(link.Finding)) ||
                !AttributionRequests(link.GateReceipt.GoalId, link.Finding, link.CheckoutSha, link.BaselineSha)
                    .Contains((key, link.AllowCandidatePass)) ||
                SelectionIdentity(FocusedProofIdentity(key, link.Finding, link.CheckoutSha, link.BaselineSha,
                    true, link.AllowCandidatePass)) != selection ||
                receipt.Outcome is not ("introduced" or "passed") || receipt.CandidateArtifacts is not { Count: > 0 } candidate ||
                receipt.Artifacts.Count != 0)
                throw InvalidGateLink();
            var baseline = ReadLinkedGateBaseline(link);
            var execution = ReadRepairExecutionHost(result.CandidateReceiptSource, candidate,
                link.Finding.Identity, receipt.Outcome == "introduced" ? "Failed" : "Passed");
            if (!SameExecutionHost(link.Host, baseline.Host) ||
                !SameExecutionHost(baseline.Host, execution.Host) ||
                !SameExecutionComputer(baseline.Computer, execution.Computer))
                throw InvalidGateLink();
            receipt = receipt with { Artifacts = baseline.Artifacts };
        }
        return receipt with { Proof = new(path, digest), Timing = result.Timing };
    }

    internal static (IReadOnlyList<SoloAcceptanceArtifact> Artifacts, string Host, string Computer) ReadLinkedGateBaseline(SoloRepairLinkedBaseline link)
    {
        var outer = link.GateReceipt;
        var finding = link.Finding;
        if (outer is not { ContractVersion: 1, CaptureError: null, Evidence: not null } || string.IsNullOrWhiteSpace(outer.GoalId) ||
            string.IsNullOrWhiteSpace(outer.AttemptId) || string.IsNullOrWhiteSpace(outer.CandidateTreeSha) ||
            outer.AttemptId != finding.Attempt || outer.CandidateSha != finding.Candidate ||
            outer.MainSha != finding.Main || outer.MainSha != link.BaselineSha || outer.BaselineSha != link.BaselineSha ||
            outer.BaselineSha != finding.Baseline || outer.Evidence != finding.Proof ||
            string.IsNullOrWhiteSpace(finding.Project) || string.IsNullOrWhiteSpace(finding.Identity))
            throw InvalidGateLink();

        var root = Path.GetFullPath(outer.ResultsRoot);
        var proofPath = Path.GetFullPath(outer.Evidence.Path);
        if (Path.GetFileName(Path.TrimEndingDirectorySeparator(root)) != "solo-failure" ||
            proofPath != Path.Combine(root, "proof.json") ||
            File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint) ||
            File.GetAttributes(proofPath).HasFlag(FileAttributes.ReparsePoint))
            throw InvalidGateLink();
        var bytes = File.ReadAllBytes(proofPath);
        if (Digest(bytes) != outer.Evidence.Sha256) throw InvalidGateLink();
        using var document = JsonDocument.Parse(bytes);
        var proof = document.RootElement;
        if (GateRecord<SoloAcceptanceFailureReceipt>(proof, "Identity") !=
                (outer with { Evidence = outer.Evidence with { Sha256 = "" } }))
            throw InvalidGateLink();

        var bindings = GateArray(proof, "Bindings").Where(binding =>
            GateText(binding, "CheckName") == finding.Check && GateText(binding, "TestIdentity") == finding.Identity).ToArray();
        if (bindings is not [var bind] || GateText(bind, "BaselineCheckName") != link.CheckName)
            throw InvalidGateLink();
        var arm = GateProperty(proof, "Baseline");
        if (GateRecord<FindingEvidenceArm>(arm, "Arm") != FindingEvidenceArm.Baseline ||
            GateText(arm, "Sha") != link.BaselineSha || !GateTrue(arm, "Accepted"))
            throw InvalidGateLink();
        var retained = GateArray(proof, "BaselineChecks");
        var checks = retained.Where(item => GateText(GateProperty(item, "Check"), "Name") == link.CheckName).ToArray();
        var armChecks = GateArray(arm, "Checks").Where(item => GateText(item, "Name") == link.CheckName).ToArray();
        if (checks is not [var evidence] || armChecks is not [var check] ||
            !JsonElement.DeepEquals(check, GateProperty(evidence, "Check")) ||
            !GateTrue(check, "Passed") || GateTrue(check, "Advisory") || GateTrue(check, "TestResultIsExplicitCrossAttemptReuse") ||
            GateInteger(check, "ExecutedTestCount") is not > 0 || GateInteger(check, "ExitCode") != 0 ||
            GateProperty(check, "LaneToolResolution").ValueKind != JsonValueKind.Object ||
            GateText(GateProperty(check, "LaneToolResolution"), "MissingTool") is not null ||
            GateText(check, "TestProjectPath")?.Replace('\\', '/') != finding.Project.Replace('\\', '/'))
            throw InvalidGateLink();

        var baselineRoot = Path.Combine(root, "baseline");
        if (File.GetAttributes(baselineRoot).HasFlag(FileAttributes.ReparsePoint)) throw InvalidGateLink();
        var artifacts = ReadGateArtifacts(evidence);
        foreach (var sibling in retained.SelectMany(ReadGateArtifacts).Except(artifacts))
            if (Digest(File.ReadAllBytes(sibling.Path)) != sibling.Sha256) throw InvalidGateLink();
        var runs = artifacts.Select(artifact => ReadLinkedTrx(artifact, finding.Identity, "Passed", requireAllPassed: true)).ToArray();
        var rowCount = runs.Sum(run => run.RowCount);
        var exact = runs.SelectMany(run => run.Computers).ToArray();
        if (rowCount != GateInteger(check, "ExecutedTestCount") ||
            (GateInteger(check, "DiscoveredTestCount") is { } discovered && rowCount != discovered) ||
            (GateProperty(check, "FailingTestIdentities") is { ValueKind: JsonValueKind.Array } failures && failures.GetArrayLength() != 0) ||
            exact is not [var computer] || string.IsNullOrWhiteSpace(computer))
            throw InvalidGateLink();
        var host = RemoteRepairHost(GateText(check, "ResultSummary")) ?? computer;
        return (artifacts, host, computer);

        SoloAcceptanceArtifact[] ReadGateArtifacts(JsonElement item)
        {
            var files = GateRecord<SoloAcceptanceArtifact[]>(item, "Artifacts") ?? throw InvalidGateLink();
            foreach (var artifact in files)
            {
                if (artifact is null || artifact.Sha256 is not { Length: 64 } || !artifact.Sha256.All(Uri.IsHexDigit) ||
                    Path.GetFullPath(artifact.Path) != Path.Combine(baselineRoot, artifact.Sha256 + ".trx") ||
                    File.GetAttributes(artifact.Path).HasFlag(FileAttributes.ReparsePoint))
                    throw InvalidGateLink();
            }
            return files;
        }
    }

    internal static (string? Host, string? Computer) ReadRepairExecutionHost(string? source, IReadOnlyList<SoloAcceptanceArtifact> artifacts,
        string identity, string outcome)
    {
        var rows = artifacts.SelectMany(artifact => ReadLinkedTrx(artifact, identity, outcome).Computers).ToArray();
        return rows is [var computer] ? (RemoteRepairHost(source) ?? computer, computer) : default;
    }

    internal static string? RemoteRepairHost(string? source) =>
        source?.StartsWith("remote-executor=", StringComparison.Ordinal) == true
            ? source.Split(" remote-red failing=", 2, StringSplitOptions.None)[0] : null;

    internal static bool SameExecutionHost(string expected, string? actual) =>
        !string.IsNullOrWhiteSpace(expected) && !string.IsNullOrWhiteSpace(actual) &&
        string.Equals(expected, actual, RemoteRepairHost(expected) is null ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal static bool SameExecutionComputer(string? expected, string? actual) =>
        !string.IsNullOrWhiteSpace(expected) && !string.IsNullOrWhiteSpace(actual) &&
        string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);

    private static (IReadOnlyList<string?> Computers, int RowCount) ReadLinkedTrx(
        SoloAcceptanceArtifact artifact, string identity, string outcome, bool requireAllPassed = false)
    {
        var bytes = File.ReadAllBytes(artifact.Path);
        if (Digest(bytes) != artifact.Sha256) throw InvalidGateLink();
        using var stream = new MemoryStream(bytes, writable: false);
        XDocument document;
        try { document = XDocument.Load(stream); }
        catch (XmlException ex) { throw new InvalidDataException("Invalid linked solo gate TRX.", ex); }
        if (document.Root?.Name.LocalName != "TestRun" || string.IsNullOrWhiteSpace((string?)document.Root.Attribute("id")))
            throw InvalidGateLink();
        var definitions = document.Descendants().Where(element => element.Name.LocalName == "UnitTest")
            .ToLookup(element => (string?)element.Attribute("id"), StringComparer.OrdinalIgnoreCase);
        var exact = new List<string?>();
        var rowCount = 0;
        foreach (var row in document.Descendants().Where(element => element.Name.LocalName == "UnitTestResult"))
        {
            rowCount++;
            var id = (string?)row.Attribute("testId");
            var matches = definitions[id].ToArray();
            var actual = (string?)row.Attribute("outcome");
            if (string.IsNullOrWhiteSpace(id) || matches is not [var definition] || (requireAllPassed && actual != "Passed"))
                throw InvalidGateLink();
            if (AcceptanceTrxTestIdentityResolver.Resolve(row, definition) != identity) continue;
            if (actual != outcome) throw InvalidGateLink();
            exact.Add((string?)row.Attribute("computerName"));
        }
        return (exact, rowCount);
    }

    private static JsonElement GateProperty(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static T? GateRecord<T>(JsonElement value, string name) =>
        GateProperty(value, name) is { ValueKind: not JsonValueKind.Undefined } property
            ? property.Deserialize<T>() : throw InvalidGateLink();

    private static JsonElement.ArrayEnumerator GateArray(JsonElement value, string name) =>
        GateProperty(value, name) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : throw InvalidGateLink();

    private static string? GateText(JsonElement value, string name) =>
        GateProperty(value, name) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    private static int? GateInteger(JsonElement value, string name) =>
        GateProperty(value, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var integer)
            ? integer : null;

    private static bool GateTrue(JsonElement value, string name) =>
        GateProperty(value, name).ValueKind == JsonValueKind.True;

    private static InvalidDataException InvalidGateLink() => new("The linked solo gate baseline could not be authenticated.");

    private static (SoloRepairVerifierResult Result, string Digest) ReadVerifierEnvelope(string path, string? expectedDigest)
    {
        var bytes = File.ReadAllBytes(path);
        var digest = Digest(bytes);
        var result = JsonSerializer.Deserialize<SoloRepairVerifierResult>(bytes);
        if (string.IsNullOrEmpty(result?.Identity) || result.Receipt?.Artifacts is null ||
            (expectedDigest is not null && expectedDigest != digest))
            throw new InvalidDataException("The focused verifier result does not match its repair request.");
        return (result, digest);
    }

    internal static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    // Proof envelopes can refer to any artifact beneath their root, including a candidate rerun
    // that is absent from the finding row. Observe those directories before trusting a proof result.
    internal sealed class EvidenceFiles
    {
        private readonly string[] _envelopes;
        private readonly SortedDictionary<string, string?> _files = new(StringComparer.Ordinal);
        private readonly bool _hasLinkedEvidence;

        private EvidenceFiles(string[] envelopes)
        {
            _envelopes = envelopes;
            var roots = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in envelopes)
            {
                FileAttributes attributes;
                try { attributes = File.GetAttributes(path); }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    _files[path] = ex.GetType().Name;
                    continue;
                }
                RequireOrdinaryPath(attributes);
                if (attributes.HasFlag(FileAttributes.Directory))
                    _files[path] = default;
                else
                {
                    roots.Add(Path.GetDirectoryName(path)!);
                    if (Path.GetFileName(path) is "focused-result.json" or "focused-result.json.tmp" &&
                        ReadVerifierEnvelope(path, null).Result.LinkedBaseline is not null)
                    {
                        // This snapshot owns repair directories. Linked evidence needs a fresh gate-proof read.
                        _hasLinkedEvidence = true;
                        return;
                    }
                }
            }

            foreach (var root in roots)
                ReadDirectory(root, File.GetAttributes(root));
        }

        internal static EvidenceFiles? Capture(IEnumerable<string> envelopes)
        {
            try
            {
                var files = new EvidenceFiles(envelopes.Select(Path.GetFullPath).Distinct(StringComparer.Ordinal).ToArray());
                return files._hasLinkedEvidence ? null : files;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                ArgumentException or NotSupportedException or JsonException)
            {
                return null;
            }
        }

        // Unknown file state permits an ordinary verification, but cannot authorize reuse.
        internal bool? CompareCurrent() => Capture(_envelopes) is { } current
            ? _files.SequenceEqual(current._files)
            : null;

        private void ReadDirectory(string path, FileAttributes attributes)
        {
            RequireOrdinaryPath(attributes);
            _files[path] = default;
            foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                if (entry.Attributes.HasFlag(FileAttributes.Directory)) ReadDirectory(entry.FullName, entry.Attributes);
                else _files[entry.FullName] = ReadFile(entry.FullName, entry.Attributes);
            }
        }

        private static string ReadFile(string path, FileAttributes attributes)
        {
            RequireOrdinaryPath(attributes);
            // Windows can report identical change timestamps after a same-length rewrite restores mtime.
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }

        private static void RequireOrdinaryPath(FileAttributes attributes)
        {
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("A solo repair evidence path is a reparse point.");
        }
    }

    internal SqliteConnection Open() => SqliteStoreConnectionPolicy.Open(_path, readOnly: false,
        SqliteStoreDurability.Strict, foreignKeys: false, operationTag: nameof(SoloBaselineRepairStore));

    internal static SqliteCommand Command(SqliteConnection db, string sql, params (string Name, object Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }
}
