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
                if (requirement.GateEvidence is not { } gate) continue;
                try
                {
                    await RecordRequirementAsync(plans, epic.Id, requirement, history, attemptId, launches,
                        observedAt, commit, admissionMode).ConfigureAwait(false);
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

    private static decimal GitLaunches(string attemptId, IReadOnlyList<string> summaries)
    {
        var counts = GateLaunchSummaryTotals.ReadLaunches(summaries.Select(Path.GetFullPath), attemptId,
            (source, issue) => throw new InvalidDataException($"{source}: {issue}"));
        return counts.Git ?? throw new InvalidDataException("Git launch count unavailable.");
    }

    private async Task RecordRequirementAsync(EpicPlanStore plans, string epicId, EpicOutcomeRequirement requirement,
        EpicOutcomeHistory history, string attemptId, Lazy<decimal> launches, DateTimeOffset observedAt,
        string? commit, string? admissionMode)
    {
        var key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { epicId, requirement.Id })));
        var requestId = $"gate-{attemptId}-{key[..40]}";
        var maximum = requirement.GateEvidence!.Maximum;
        var context = $"epic={epicId} requirement={requirement.Id} attempt={attemptId}";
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
            source ??= WriteReceipt(attemptId, key, requirement, value, met, observedAt, commit, admissionMode);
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
        if (bytes.Length > EpicOutcomeContract.MaximumReceiptBytes)
            throw new InvalidDataException("Gate evidence receipt exceeds the size limit.");
        var folder = Path.GetFullPath(Path.Combine(orchestratorDirectory, "operator-evidence", "efficiency-outcomes"));
        Directory.CreateDirectory(folder);
        var path = Path.GetFullPath(Path.Combine(folder, $"full-run-git-launches-{attemptId}-{key[..16]}.json"));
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
