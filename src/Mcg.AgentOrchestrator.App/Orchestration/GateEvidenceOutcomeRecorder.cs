using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class GateEvidenceOutcomeRecorder(string portfolioPath, string orchestratorDirectory,
    string? repositoryDirectory, Action<string> progress)
{
    private static readonly EpicOutcomeAttribution Conductor =
        new("conductor", OperatorActorKind.Agent, "conductor-gate-evidence", AuthorizationTier.Mutate);

    internal Task RecordCompletionAsync(MainFullVerificationRecord active, DateTimeOffset completedAt)
    {
        if (!File.Exists(portfolioPath)) return Task.CompletedTask;
        var start = active.StartedAt ?? active.AdmittedAt;
        var matches = GateLaunchSummaryTotals.SummaryRoots(orchestratorDirectory, repositoryDirectory)
            .SelectMany(root => GateLaunchSummaryTotals.ReadOperatorArtifacts(Path.Combine(root, "operator")))
            .Where(attempt => attempt.StartedAt >= start && attempt.StartedAt <= completedAt).Take(2).ToArray();
        if (matches.Length != 1 || matches[0].MissingSummary)
            throw new InvalidDataException("Expected one complete operator attempt for the verification window.");
        return RecordAsync(matches[0].Id, matches[0].Summaries, completedAt, active.Commit, active.AdmissionMode);
    }

    internal async Task RecordAsync(string attemptId, IReadOnlyList<string> summaries, DateTimeOffset observedAt,
        string? commit = null, string? admissionMode = null)
    {
        if (!Regex.IsMatch(attemptId, @"\Aoperator-gate-[0-9]{17}-[0-9a-fA-F]{32}\z", RegexOptions.CultureInvariant))
            throw new ArgumentException("Invalid operator attempt identifier.", nameof(attemptId));
        if (!File.Exists(portfolioPath)) return;

        // Replay needs only the stored observation, even after the summaries rotate away.
        var launches = new Lazy<decimal>(() => GitLaunches(attemptId, summaries));
        var portfolio = PortfolioStore.OpenReadOnly(portfolioPath);
        var plans = new EpicPlanStore(portfolioPath);
        foreach (var epic in await portfolio.ListEpicsAsync().ConfigureAwait(false))
        {
            var history = (await plans.LoadAsync(epic.Id).ConfigureAwait(false)).Outcome;
            if (history?.Current is not { } current) continue;
            foreach (var requirement in current.Requirements)
            {
                if (requirement.GateEvidence is not { MetricName: EpicOutcomeContract.FullRunGitLaunchesMetric } gate) continue;
                try
                {
                    var key = HashIdentity(new[] { epic.Id, requirement.Id });
                    await RecordRequirementAsync(plans, epic.Id, requirement, history, $"gate-{attemptId}-{key[..40]}",
                        $"attempt={attemptId}", launches, observedAt, (value, met) =>
                            WriteReceipt(attemptId, key, requirement, value, met, observedAt, commit, admissionMode))
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    var detail = OneLineText.Flatten(ex.Message,
                        new OneLineTextOptions(CollapseCrLf: false, ReplaceTab: false, ReplaceNel: false));
                    progress($"GATE_EVIDENCE_OUTCOME result=failed epic={epic.Id} requirement={requirement.Id} attempt={attemptId} maximum={gate.Maximum} detail={detail}");
                }
            }
        }
    }

    private static string HashIdentity<T>(T identity) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(identity)));

    private sealed record PendingWindow(string Epic, EpicOutcomeHistory History, EpicOutcomeRequirement Requirement,
        DateTimeOffset? Since, string? LastId);

    internal async Task RecordRoutineWindowsAsync(DateTimeOffset observedAt)
    {
        if (!File.Exists(portfolioPath)) return;

        var portfolio = PortfolioStore.OpenReadOnly(portfolioPath);
        var plans = new EpicPlanStore(portfolioPath);
        var pending = new List<PendingWindow>();
        foreach (var epic in await portfolio.ListEpicsAsync().ConfigureAwait(false))
        {
            var history = (await plans.LoadAsync(epic.Id).ConfigureAwait(false)).Outcome;
            if (history?.Current is not { } current) continue;
            foreach (var requirement in current.Requirements)
            {
                if (requirement.GateEvidence?.MetricName != EpicOutcomeContract.RoutineGateGitLaunchesMetric) continue;
                try
                {
                    var last = history.Observations.Where(item => item.BarVersion == history.Version &&
                        item.RequirementId == requirement.Id && item.Actor == Conductor.Actor &&
                        item.Channel == Conductor.Channel)
                        .MaxBy(item => item.Sequence);
                    DateTimeOffset? since = null;
                    string? lastId = null;
                    if (last is not null)
                    {
                        using var snapshot = JsonDocument.Parse(Convert.FromBase64String(last.SnapshotBase64));
                        var receipt = snapshot.RootElement;
                        since = receipt.GetProperty("window").GetProperty("lastStartedAt").GetDateTimeOffset();
                        lastId = receipt.GetProperty("sourceAttemptIds").EnumerateArray().Last().GetString();
                    }
                    pending.Add(new(epic.Id, history, requirement, since, lastId));
                }
                catch (Exception ex)
                {
                    RoutineFailure(epic.Id, requirement.Id, ex);
                }
            }
        }
        if (pending.Count == 0) return;

        string? warning = null;
        void Warn(string source, string issue) => warning ??= $"{source}: {issue}";
        var earliest = pending.Any(item => item.Since is null) ? null : pending.Min(item => item.Since);
        var roots = GateLaunchSummaryTotals.SummaryRoots(orchestratorDirectory, repositoryDirectory);
        var candidates = RoutineGateLaunchWindow.ReadCandidates(orchestratorDirectory, roots, earliest, Warn)
            .OrderByDescending(gate => gate.StartedAt).ThenByDescending(gate => gate.Identity, StringComparer.Ordinal)
            .ToArray();
        var counts = new Dictionary<string, decimal?>(StringComparer.Ordinal);
        decimal? GitCount(RoutineGateLaunchWindow.Candidate candidate)
        {
            if (!counts.TryGetValue(candidate.Identity, out var count))
            {
                count = RoutineGateLaunchWindow.ReadGate(candidate, Warn).Launches.Git;
                counts.Add(candidate.Identity, count);
            }
            return count;
        }

        foreach (var (epic, history, requirement, since, lastId) in pending)
        {
            try
            {
                var size = requirement.GateEvidence!.WindowSize!.Value;
                // Compare the entire trend ordering key so equal timestamps cannot reuse an older gate.
                var available = candidates.TakeWhile(gate => since is null || gate.StartedAt > since ||
                    gate.StartedAt == since && string.CompareOrdinal(gate.Identity, lastId) > 0);
                if (available.Take(size).Count() < size) continue;

                var selected = available.Where(candidate => GitCount(candidate).HasValue)
                    .Take(size).Reverse().ToArray();
                if (selected.Length < size) continue;

                var sourceAttemptIds = selected.Select(gate => gate.Identity).ToArray();
                var hash = HashIdentity(sourceAttemptIds);
                var key = HashIdentity(new { epic, requirement.Id, history.Version });
                var requestId = $"gate-routine-{hash[..32]}-{key[..40]}";
                var window = new
                {
                    kind = "routine-gates", count = size,
                    firstStartedAt = selected[0].StartedAt, lastStartedAt = selected[^1].StartedAt
                };
                var median = new Lazy<decimal>(() => RoutineGateLaunchWindow.Median(
                    selected.Select(candidate => counts[candidate.Identity]!.Value).Order().ToArray())!.Value);
                await RecordRequirementAsync(plans, epic, requirement, history, requestId, $"window={hash[..32]}",
                    median, observedAt, (value, met) =>
                    {
                        var gate = requirement.GateEvidence!;
                        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
                        {
                            schemaVersion = 1, metric = gate.MetricName, value, maximum = gate.Maximum, met,
                            window, sourceAttemptIds, observedAt, baseline = gate.Baseline
                        }, EpicOutcomeContract.JsonOptions);
                        return PersistReceipt($"{gate.MetricName}-{hash[..32]}-{key[..16]}.json", requirement, bytes);
                    }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                RoutineFailure(epic, requirement.Id, ex);
            }
        }
        if (warning is not null)
            progress($"GATE_EVIDENCE_OUTCOME result=partial path=routine detail={OneLineText.Flatten(warning)}");
    }

    private void RoutineFailure(string epic, string requirement, Exception error) =>
        progress($"GATE_EVIDENCE_OUTCOME result=failed path=routine epic={epic} requirement={requirement} detail={OneLineText.Flatten(error.Message)}");

    private static decimal GitLaunches(string attemptId, IReadOnlyList<string> summaries)
    {
        var counts = GateLaunchSummaryTotals.ReadLaunches(summaries.Select(Path.GetFullPath), attemptId,
            (source, issue) => throw new InvalidDataException($"{source}: {issue}"));
        return counts.Git ?? throw new InvalidDataException("Git launch count unavailable.");
    }

    private async Task RecordRequirementAsync(EpicPlanStore plans, string epicId, EpicOutcomeRequirement requirement,
        EpicOutcomeHistory history, string requestId, string origin, Lazy<decimal> launches,
        DateTimeOffset observedAt, Func<decimal, bool, EpicOutcomeSource> writeReceipt)
    {
        var maximum = requirement.GateEvidence!.Maximum;
        var context = $"epic={epicId} requirement={requirement.Id} {origin}";
        EpicOutcomeSource? source = null;
        for (var retry = 0; ; retry++)
        {
            var recorded = history.Observations.SingleOrDefault(item => item.ReceiptId == requestId);
            if (recorded is not null)
            {
                EpicOutcomeReceipts.Read(recorded.Source);
                progress($"GATE_EVIDENCE_OUTCOME result=replayed {context}");
                return;
            }

            var previous = history.Observations.Where(item => item.BarVersion == history.Version &&
                item.RequirementId == requirement.Id).ToArray();
            var superseded = previous.SelectMany(item => item.SupersedesReceiptIds).ToHashSet(StringComparer.Ordinal);
            var active = previous.Where(item => !superseded.Contains(item.ReceiptId)).ToArray();
            if (active.Length > 1) throw new InvalidOperationException("ambiguous-active-receipts");
            var value = launches.Value;
            var met = value <= maximum;
            source ??= writeReceipt(value, met);
            var evidence = new EpicOutcomeEvidence(1, history.Version, requirement.Id,
                previous.Select(item => item.Sequence).DefaultIfEmpty().Max(), met, observedAt, source,
                active.Select(item => item.ReceiptId).ToArray());
            try
            {
                var replay = await plans.RecordOutcomeAsync(epicId, evidence, requestId, Conductor).ConfigureAwait(false);
                var result = replay ? "replayed" : "recorded";
                progress($"GATE_EVIDENCE_OUTCOME result={result} {context} value={value} maximum={maximum} met={met}");
                return;
            }
            catch (InvalidOperationException ex) when (retry < 2 && ex.Message is
                "outcome-stale-observation-sequence" or "outcome-request-payload-mismatch")
            {
                var fresh = (await plans.LoadAsync(epicId).ConfigureAwait(false)).Outcome;
                if (fresh?.Version != history.Version) throw;
                history = fresh;
            }
        }
    }

    private EpicOutcomeSource WriteReceipt(string attemptId, string key, EpicOutcomeRequirement requirement,
        decimal value, bool met, DateTimeOffset observedAt, string? commit, string? admissionMode)
    {
        var gate = requirement.GateEvidence!;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1, metric = gate.MetricName, value, maximum = gate.Maximum, met,
            window = new { kind = "full-verification", count = 1, commit, admissionMode },
            sourceAttemptIds = new[] { attemptId }, observedAt
        });
        return PersistReceipt($"full-run-git-launches-{attemptId}-{key[..16]}.json", requirement, bytes);
    }

    private EpicOutcomeSource PersistReceipt(string fileName, EpicOutcomeRequirement requirement, byte[] bytes)
    {
        if (bytes.Length > EpicOutcomeContract.MaximumReceiptBytes)
            throw new InvalidDataException("Gate evidence receipt exceeds the size limit.");
        var folder = Path.GetFullPath(Path.Combine(orchestratorDirectory, "operator-evidence", "efficiency-outcomes"));
        Directory.CreateDirectory(folder);
        var path = Path.GetFullPath(Path.Combine(folder, fileName));
        var source = new EpicOutcomeSource(EpicOutcomeContract.FileSourceKind, path, requirement.Authority,
            Convert.ToHexString(SHA256.HashData(bytes)));
        var temporary = Path.Combine(folder, $"{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path);
        }
        catch (IOException) when (File.Exists(path))
        {
            EpicOutcomeReceipts.Read(source);
        }
        finally
        {
            File.Delete(temporary);
        }
        return source;
    }
}
