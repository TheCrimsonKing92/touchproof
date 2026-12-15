using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

// Census history is limited to recorded gate attempts. Merge-train and reclaimed completions
// outside these artifacts can affect recurrence in the live census.
internal static class CliGateStatsFlakeLandingReplayCommand
{
    internal const string Form = "flake-landing-replay";
    private const string AttemptSuffix = ".attempt.json";
    private const string ResultSuffix = ".result.json";
    private const string WouldLand = "would-land";
    private const string Refused = "refused";
    private const string Skipped = "skipped";
    private const string Cancelled = "cancelled";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly OneLineTextOptions TextFieldOptions = new(CollapseCrLf: false, ReplaceNel: false);

    internal static void Execute(IReadOnlyList<string> args, string orchestratorDirectory, string repositoryDirectory,
        string receiptPath, DateTimeOffset now, TextWriter output)
    {
        var (days, json) = ParseArguments(args);
        var since = days > (now.UtcDateTime - DateTime.MinValue).TotalDays
            ? DateTimeOffset.MinValue : now.AddDays(-days);
        var attempts = Discover(Path.Combine(orchestratorDirectory, AcceptanceGateOutcomeLedger.AttemptRoot), now)
            .OrderBy(attempt => attempt.Completion).ThenBy(attempt => attempt.Goal, StringComparer.Ordinal)
            .ThenBy(attempt => attempt.Id, StringComparer.Ordinal).ToArray();
        var placements = ReadPlacements(receiptPath, attempts.Where(attempt => attempt.Start >= since)
            .Select(attempt => (attempt.Goal, attempt.Id)).ToHashSet());
        var temp = Directory.CreateDirectory(Path.Combine(
            OrchestratorTempRoot.GetPurposeDirectory("gate-flake-landing-replay"), Guid.NewGuid().ToString("N")));
        try
        {
            var index = new AcceptanceFailingTestIndex(Path.Combine(temp.FullName, AcceptanceFailingTestIndex.FileName));
            var snapshots = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var rows = new List<Row>();
            var completionsNeeded = 0;
            var unknownCompletionOrder = false;
            foreach (var attempt in attempts)
            {
                var report = attempt.Start is null || attempt.Start >= since;
                var row = new Row(attempt.Id, attempt.Goal,
                    placements.GetValueOrDefault((attempt.Goal, attempt.Id), "unrecorded"), attempt.Start, []);
                var (result, resultMissing) = ReadResult(attempt.Prefix + ResultSuffix);
                var verdict = result?.Acceptance;
                if (IsCancelled(attempt.Metadata, result, resultMissing))
                {
                    if (report)
                        rows.Add(row with { Outcome = Skipped, Reason = Cancelled });
                    continue;
                }

                var reason = ValidateAttempt(attempt, result, verdict);
                if (reason is not null)
                {
                    if (attempt.Start is null)
                        unknownCompletionOrder = true;
                    else if (verdict is not null || attempt.Metadata?.CompletedAt is not null &&
                        result is null or { Kind: "accepted" })
                        completionsNeeded = AcceptanceFlakeLandingPolicy.RecurrenceWindowGateCompletions;
                    if (report)
                        rows.Add(row with { Outcome = Skipped, Reason = reason });
                    continue;
                }

                var acceptance = verdict!;
                var checks = acceptance.RequiredUnmetCriteria;
                row = row with { FailingTests = checks.SelectMany(check => check.FailingTestIdentities ?? [])
                    .Where(identity => !string.IsNullOrWhiteSpace(identity)).Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal).ToArray() };

                var historyAvailable = !unknownCompletionOrder && completionsNeeded == 0;
                var scope = attempt.Metadata!.ScopePaths ?? [];
                var paths = scope.Where(path => !string.IsNullOrWhiteSpace(path)).ToArray();
                var forDecision = report && !acceptance.Passed;
                string? sourceRoot = null;
                if (forDecision)
                {
                    if (paths.Length == 0 || paths.Length != scope.Count)
                        reason = "changed-paths-unrecorded";
                    else if (row.FailingTests.Count > 0)
                    {
                        var sha = acceptance.BranchHeadSha!;
                        if (!snapshots.TryGetValue(sha, out sourceRoot))
                        {
                            sourceRoot = MaterializeSource(repositoryDirectory, temp.FullName, sha);
                            snapshots.Add(sha, sourceRoot);
                        }
                        if (sourceRoot is null)
                            reason = "candidate-source-unavailable";
                    }
                }

                // The recorded summary is authoritative for census rerun evidence. Use the same
                // production completion path for passing attempts and for attempts outside the window.
                var goal = new Goal(new GoalId(attempt.Goal), "Flake landing replay",
                    [new TaskSpec(TaskId.New(), "Replay recorded acceptance", AgentRole.Developer)]);
                using var receipts = new ReceiptReads();
                if (forDecision && reason is null && !receipts.TryRead(checks, attempt.Goal, acceptance))
                    reason = "test-result-receipt-unavailable";
                var source = new AcceptanceTestSourceResolver.Request(sourceRoot, read: File.ReadAllText);
                var gate = new ApparatusRedGate(index, _ => sourceRoot, utcNow: () => attempt.Completion!.Value,
                    createSourceRequest: _ => source);
                ApparatusRedGateReading? reading = null;
                try
                {
                    reading = gate.RecordGateCompletion(goal, acceptance, new(() => paths));
                    if (forDecision && reason is null && (reading is null && checks.Count > 0 ||
                        reading is { FailingTests.Count: > 0 } && !HasReadableSource(reading, source)))
                        reason = "candidate-source-unavailable";
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                {
                    reason ??= "completion-evidence-unavailable";
                }
                var census = index.Read();
                if (!census.Any(record => record.Kind == AcceptanceFailingTestIndexKinds.GateCompleted &&
                    record.GoalId == attempt.Goal && record.GateAttemptId == attempt.Id))
                {
                    completionsNeeded = AcceptanceFlakeLandingPolicy.RecurrenceWindowGateCompletions;
                    reason ??= "completion-evidence-unavailable";
                }
                else
                    completionsNeeded = Math.Max(0, completionsNeeded - 1);

                if (!forDecision)
                    continue;
                if (!historyAvailable)
                    reason ??= "historical-census-unavailable";

                rows.Add(reason is not null
                    ? row with { Outcome = Skipped, Reason = reason }
                    : AcceptanceFlakeLandingPolicy.Evaluate(attempt.Goal, acceptance, reading, census) switch
                    {
                        AcceptanceFlakeLandingDecision.Land land =>
                            row with { Outcome = WouldLand, FailingTests = land.TestIdentities },
                        AcceptanceFlakeLandingDecision.Refuse refuse =>
                            row with { Outcome = Refused, Reason = refuse.Reason,
                                StabilizationCandidates = refuse.StabilizationCandidates },
                        _ => throw new InvalidOperationException("Unexpected flake landing decision.")
                    });
            }
            WriteReport(output, json, days, since, now, rows);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static (int Days, bool Json) ParseArguments(IReadOnlyList<string> args)
    {
        int? days = null;
        var json = false;
        for (var i = 2; i < args.Count; i++)
        {
            if (args[i] == "--json" && !json)
                json = true;
            else if (args[i] == "--days" && days is null && ++i < args.Count &&
                int.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count > 0)
                days = count;
            else
                throw new ArgumentException(CliCommandHelp.GateStatsUsage);
        }
        return (days ?? 7, json);
    }

    private static IEnumerable<Attempt> Discover(string root, DateTimeOffset now)
    {
        string[] goalDirectories;
        try { goalDirectories = Directory.GetDirectories(root); }
        catch (DirectoryNotFoundException) { goalDirectories = []; }
        foreach (var directory in goalDirectories)
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*" + AttemptSuffix))
            {
                var (metadata, _) = ReadArtifact(path,
                    reader => JsonSerializer.Deserialize<AttemptMetadata>(reader.ReadToEnd(), Json));
                if (metadata?.Kind is not (null or AcceptanceAttemptResultRecord.GateDispatchKind) ||
                    metadata?.StartedAt > now || metadata?.CompletedAt > now)
                    continue;
                var prefix = path[..^AttemptSuffix.Length];
                yield return new(Path.GetFileName(directory), Path.GetFileName(prefix), prefix, metadata);
            }
        }
    }

    private static (ConductorParallelAcceptanceRunArtifact? Result, bool Missing) ReadResult(string path) =>
        ReadArtifact(path, reader =>
        {
            using var document = JsonDocument.Parse(reader.ReadToEnd());
            var acceptance = Field(document.RootElement, "acceptance");
            if (acceptance.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                return document.RootElement.ValueKind == JsonValueKind.Object
                    ? document.RootElement.Deserialize<ConductorParallelAcceptanceRunArtifact>(Json) : null;
            return Field(acceptance, "passed").ValueKind is JsonValueKind.True or JsonValueKind.False
                ? document.RootElement.Deserialize<ConductorParallelAcceptanceRunArtifact>(Json) : null;
        });

    private static bool IsCancelled(AttemptMetadata? metadata, ConductorParallelAcceptanceRunArtifact? result,
        bool resultMissing)
    {
        if (metadata is null || metadata.Outcome is ConductorParallelAcceptanceAttemptOutcome.Passed
            or ConductorParallelAcceptanceAttemptOutcome.Failed || result?.Acceptance is not null)
            return false;

        return resultMissing || result is not null &&
            (metadata.Detail?.StartsWith("operator-cancelled", StringComparison.Ordinal) == true ||
                string.Equals(metadata.Detail, "holder-tree-settled:Cancelled", StringComparison.Ordinal));
    }

    private static string? ValidateAttempt(Attempt attempt, ConductorParallelAcceptanceRunArtifact? result,
        AcceptanceVerificationSummary? verdict)
    {
        if (attempt.Start is null || attempt.Completion < attempt.Start)
            return "attempt-metadata-unreadable";
        if (result is not { Kind: "accepted", DispatchKind: AcceptanceAttemptResultRecord.GateDispatchKind } ||
            verdict?.UnmetCriteria is null || verdict.UnmetCriteria.Any(check => check is null ||
                string.IsNullOrWhiteSpace(check.Name) ||
                check.FailingTestAttributions?.Any(test => test is null || string.IsNullOrWhiteSpace(test.TestIdentity)) == true) ||
            verdict.CheckAttributions?.Any(attribution => attribution is null) == true)
            return "result-unreadable";
        if (verdict.AttemptId != attempt.Id ||
            attempt.Metadata!.AttemptId is { } id && id != attempt.Id ||
            attempt.Metadata.GoalId is { } goal && goal != attempt.Goal)
            return "attempt-identity-mismatch";
        if (string.IsNullOrWhiteSpace(verdict.BranchHeadSha))
            return verdict.Passed ? null : "candidate-unrecorded";
        if (new[] { attempt.Metadata.BranchHeadSha, result.BranchHeadSha }.Any(sha => sha is not null &&
            !sha.Equals(verdict.BranchHeadSha, StringComparison.OrdinalIgnoreCase)) ||
            new[] { attempt.Metadata.MainHeadSha, result.MainHeadSha }.Any(sha => sha is not null &&
                !sha.Equals(verdict.MainHeadSha, StringComparison.OrdinalIgnoreCase)))
            return "attempt-identity-mismatch";
        return null;
    }

    private static string? MaterializeSource(string repository, string temp, string sha)
    {
        if (sha.Length is not (40 or 64) || !sha.All(char.IsAsciiHexDigit))
            return null;
        var archivePath = Path.Combine(temp, sha + ".zip");
        try
        {
            var git = GitCli.Run(repository, GitCli.DefaultTimeoutMilliseconds,
                "archive", "--format=zip", "-o", archivePath, sha);
            if (!git.Succeeded || git.DrainTimedOut)
                return null;

            var root = Directory.CreateDirectory(Path.Combine(temp, "src-" + sha)).FullName;
            using var archive = ZipFile.OpenRead(archivePath);
            foreach (var entry in archive.Entries.Where(entry => entry.Name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
            {
                var destination = Path.GetFullPath(Path.Combine(root, entry.FullName));
                if (!AcceptanceTestSourceResolver.IsWithinDirectory(destination, root))
                    return null;
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                entry.ExtractToFile(destination);
            }
            return root;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return null;
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    private static bool HasReadableSource(ApparatusRedGateReading reading, AcceptanceTestSourceResolver.Request source) =>
        reading.FailingTests.All(test => test.ResolvedSourcePaths.Count > 0) &&
        reading.FailingTests.SelectMany(test => test.ResolvedSourcePaths)
            .Concat(reading.ChangedPaths.Where(path => path.StartsWith("src/", StringComparison.OrdinalIgnoreCase) &&
                path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .All(path => source.ReadSyntax(path) is { ContainsDiagnostics: false });

    // Hold read handles through the gate reading so validation and policy reconstruction see
    // the same receipts, even while a gate is publishing or reclaiming other attempts.
    private sealed class ReceiptReads : IDisposable
    {
        private readonly Dictionary<string, FileStream> _files = new(StringComparer.Ordinal);

        internal bool TryRead(IReadOnlyList<AcceptanceCheckResult> checks, string goal, AcceptanceVerificationSummary verdict)
        {
            try
            {
                foreach (var check in checks)
                {
                    var trx = check.TestResultPaths ?? [];
                    var normalized = check.NormalizedTestResultPaths ?? [];
                    var lane = check.LaneRerun;
                    var lanePaths = (lane?.FirstTestResultPaths ?? []).Concat(lane?.RerunTestResultPaths ?? []);
                    foreach (var path in trx.Concat(normalized).Concat(lanePaths))
                    {
                        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
                            return false;
                        if (!_files.ContainsKey(path))
                            _files.Add(path, File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read));
                    }
                    if (trx.Any(path => AcceptanceTrxFailureReader.Read(path).Status != AcceptanceTrxReadStatus.Readable) ||
                        normalized.Any(path => new NormalizedTestResultSource().Read(path).Status != TestResultReadStatus.Readable))
                        return false;
                    if (lane?.Attribution is { } proof)
                    {
                        var withoutProof = check with { LaneRerun = lane with { Attribution = null } };
                        var rebuilt = AcceptanceLaneRerunAttributionReader.Attach(withoutProof, goal, verdict.BranchHeadSha,
                            verdict.MainHeadSha).LaneRerun?.Attribution;
                        if (rebuilt is null || proof.FirstReceipts is null || proof.RerunReceipts is null ||
                            !rebuilt.FirstReceipts.SequenceEqual(proof.FirstReceipts) ||
                            !rebuilt.RerunReceipts.SequenceEqual(proof.RerunReceipts) ||
                            (rebuilt with { FirstReceipts = proof.FirstReceipts, RerunReceipts = proof.RerunReceipts }) != proof)
                            return false;
                    }
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }

        public void Dispose()
        {
            foreach (var stream in _files.Values)
                stream.Dispose();
        }
    }

    private static Dictionary<(string Goal, string Id), string> ReadPlacements(string path, HashSet<(string Goal, string Id)> attempts)
    {
        var placements = new Dictionary<(string Goal, string Id), SortedSet<string>>();
        if (attempts.Count == 0)
            return [];
        try
        {
            using var reader = OpenArtifact(path);
            while (reader.ReadLine() is { } line)
            {
                try
                {
                    using var document = JsonDocument.Parse(line);
                    var row = document.RootElement;
                    if (StringField(row, "goal_id") is not { } goal || StringField(row, "attempt_id") is not { } id ||
                        !attempts.Contains((goal, id)) || StringField(row, "placement") is not { } placement ||
                        string.IsNullOrWhiteSpace(placement))
                        continue;
                    if (!placements.TryGetValue((goal, id), out var executors))
                        placements.Add((goal, id), executors = new(StringComparer.Ordinal));
                    executors.Add(placement);
                }
                catch (JsonException) { /* An incomplete ledger line cannot establish placement. */ }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Executor placement is optional diagnostic evidence.
        }
        return placements.ToDictionary(pair => pair.Key, pair => string.Join("+", pair.Value));
    }

    private static (T? Artifact, bool Missing) ReadArtifact<T>(string path, Func<StreamReader, T?> read) where T : class
    {
        try
        {
            using var reader = OpenArtifact(path);
            return (read(reader), false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return (null, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return (null, false);
        }
    }

    private static StreamReader OpenArtifact(string path) =>
        new(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));

    private static JsonElement Field(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var value) ? value : default;

    private static string? StringField(JsonElement row, string name) =>
        Field(row, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static void WriteReport(TextWriter output, bool json, int days, DateTimeOffset since, DateTimeOffset now,
        IReadOnlyList<Row> rows)
    {
        var window = new { WindowDays = days, Since = since, Until = now };
        var totals = new
        {
            Examined = rows.Count, WouldLand = rows.Count(row => row.Outcome == WouldLand),
            Refused = rows.Count(row => row.Outcome == Refused), Skipped = rows.Count(row => row.Outcome == Skipped)
        };
        var refusalReasons = CountReasons(rows, Refused);
        var skipReasons = CountReasons(rows, Skipped);
        if (json)
        {
            output.WriteLine(JsonSerializer.Serialize(new { Form, Window = window, Rows = rows, Totals = totals,
                RefusalReasons = refusalReasons, SkipReasons = skipReasons }, Json));
            return;
        }

        WriteFields(output, window);
        foreach (var row in rows)
            WriteFields(output, row);
        WriteFields(output, totals);
        foreach (var reason in refusalReasons)
            WriteFields(output, new { RefusalReason = reason.Reason, reason.Count });
        foreach (var reason in skipReasons)
            WriteFields(output, new { SkipReason = reason.Reason, reason.Count });
    }

    private static ReasonCount[] CountReasons(IEnumerable<Row> rows, string outcome) =>
        rows.Where(row => row.Outcome == outcome).GroupBy(row => row.Reason!, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal).Select(group => new ReasonCount(group.Key, group.Count())).ToArray();

    private static void WriteFields<T>(TextWriter output, T row)
    {
        var fields = JsonSerializer.SerializeToElement(row, Json).EnumerateObject().Select(property =>
        {
            var value = property.Value.ValueKind == JsonValueKind.Null ? "n/a" : property.Value.ToString();
            return JsonNamingPolicy.SnakeCaseLower.ConvertName(property.Name) + "=" + OneLineText.Flatten(value, TextFieldOptions);
        });
        output.WriteLine($"form={Form}\t{string.Join('\t', fields)}");
    }

    private sealed record Attempt(string Goal, string Id, string Prefix, AttemptMetadata? Metadata)
    {
        internal DateTimeOffset? Start => Metadata?.StartedAt;
        internal DateTimeOffset? Completion => Metadata?.CompletedAt ?? Start;
    }

    private sealed record AttemptMetadata(DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt, string? Kind,
        string? GoalId, string? AttemptId, string? BranchHeadSha, string? MainHeadSha, IReadOnlyList<string>? ScopePaths,
        ConductorParallelAcceptanceAttemptOutcome? Outcome, string? Detail);

    private sealed record Row(string Attempt, string Goal, string Executor, DateTimeOffset? StartedAt,
        IReadOnlyList<string> FailingTests)
    {
        public string? Outcome { get; init; }
        public string? Reason { get; init; }
        public IReadOnlyList<string> StabilizationCandidates { get; init; } = [];
    }

    private sealed record ReasonCount(string Reason, int Count);
}
