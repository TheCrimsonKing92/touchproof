using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record LandingApprovalEventFields(string HoldId, string GoalId, string Candidate,
    IReadOnlyList<LandingApprovalMatch> Matches, string Fingerprint,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ApproveCommand);

internal sealed record LandingApprovalMatch(string Rule, string Path);
internal sealed record LandingApprovalObservation(string GoalId, string Candidate, LandingDenylistOwnerGate.Result Result);

// Grouped admission and landing report authoritative denylist observations to the workspace log.
internal sealed class LandingApprovalHoldEvents(ConductEventLogWriter writer)
{
    internal const string HeldKind = "landing-approval-held";
    internal const string ReleasedKind = "landing-approval-released";
    internal const string HeldDetail = "LANDING_APPROVAL_HELD";
    internal const string ReleasedDetail = "LANDING_APPROVAL_RELEASED";

    private readonly Dictionary<string, Hold> _active = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _nextEpisode = new(StringComparer.Ordinal);
    private Transition? _pending;
    private bool _recordingFailureReported;

    internal static LandingApprovalHoldEvents ForLanding(OrchestratorWorkspace workspace)
    {
        var current = ConductorBatchLoop.CurrentConductEventLogWriter.Value;
        var path = workspace.ConductEventsLogPath;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return current is not null && Path.GetFullPath(current.CurrentPath).Equals(Path.GetFullPath(path), comparison)
            ? current.ApprovalHolds
            : new ConductEventLogWriter(path).ApprovalHolds;
    }

    internal void Observe(IEnumerable<LandingApprovalObservation> observations)
    {
        try
        {
            writer.WithLandingApprovalEventGate(() => ObserveUnderGate(observations));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportRecordingFailure(ex.Message);
        }
    }

    private void ObserveUnderGate(IEnumerable<LandingApprovalObservation> observations)
    {
        Refresh();
        if (!Flush()) return;

        foreach (var observation in observations)
        {
            var (goalId, candidate, result) = observation;
            _active.TryGetValue(goalId, out var active);
            if (result.Approved)
            {
                if (active is not null && !Release(active, result.Matches.Count == 0 ? "no-protected-paths" : "approved"))
                    return;
                continue;
            }

            // A failed evaluation can report an initial hold, but cannot clear a recorded one.
            if (active is not null && result.EvaluationFailed) continue;
            var fields = CreateFields(goalId, candidate, result);
            if (active?.Fields.HoldId == fields.HoldId) continue;
            if (active is not null && !Release(active, "superseded")) return;
            var hold = new Hold(fields, _nextEpisode.GetValueOrDefault(fields.HoldId));
            var paths = string.Concat(fields.Matches.Select(match => $" rule={match.Rule} path={match.Path}"));
            if (!Write(new Transition(hold, HeldKind,
                    $"{HeldDetail} goal={goalId[..8]} candidate={fields.Candidate}{paths} " +
                    $"fingerprint={fields.Fingerprint} holdId={fields.HoldId} approve: {fields.ApproveCommand}")))
                return;
        }
        _recordingFailureReported = false;
    }

    private static LandingApprovalEventFields CreateFields(string goalId, string candidate, LandingDenylistOwnerGate.Result result)
    {
        var matches = result.Matches.Select(match => new LandingApprovalMatch(match.RuleId, match.Path)).Distinct()
            .OrderBy(match => match.Rule, StringComparer.Ordinal).ThenBy(match => match.Path, StringComparer.Ordinal).ToArray();
        var fingerprint = result.Fingerprint == "unavailable" ? JsonSerializer.Serialize(matches) : result.Fingerprint;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{goalId}\n{candidate}\n{fingerprint}"));
        return new(Convert.ToHexString(hash)[..16].ToLowerInvariant(), goalId, candidate, matches, result.Fingerprint,
            LandingDenylistOwnerGate.ApproveCommand(goalId, candidate));
    }

    private bool Release(Hold hold, string reason)
    {
        var fields = hold.Fields;
        return Write(new Transition(hold, ReleasedKind,
            $"{ReleasedDetail} goal={fields.GoalId[..8]} candidate={fields.Candidate} " +
            $"fingerprint={fields.Fingerprint} holdId={fields.HoldId} reason={reason}"));
    }

    private bool Write(Transition transition)
    {
        _pending = transition;
        return Flush();
    }

    private bool Flush()
    {
        if (_pending is not { } transition) return true;
        var fields = transition.Hold.Fields;
        var active = _active.GetValueOrDefault(fields.GoalId);
        // A different writer may have completed or superseded this pending transition.
        var stillCurrent = transition.EventKind == HeldKind
            ? active is null && _nextEpisode.GetValueOrDefault(fields.HoldId) == transition.Hold.Episode
            : active is not null && active.Fields.HoldId == fields.HoldId && active.Episode == transition.Hold.Episode;
        if (!stillCurrent)
        {
            _pending = null;
            return true;
        }

        var eventId = EventIdPrefix(transition.EventKind, fields.HoldId) + transition.Hold.Episode.ToString(CultureInfo.InvariantCulture);
        var payload = transition.EventKind == HeldKind ? fields : fields with { ApproveCommand = null };
        if (!writer.AppendLandingApproval(transition.EventKind, fields.GoalId, transition.Detail, payload, eventId))
        {
            ReportRecordingFailure($"event_id={eventId}");
            return false;
        }
        Apply(transition.EventKind, transition.Hold);
        _pending = null;
        _recordingFailureReported = false;
        return true;
    }

    private void Refresh()
    {
        foreach (var record in writer.ReadLandingApprovalEvents())
        {
            if (record.EventKind is not (HeldKind or ReleasedKind) || record.LandingApproval is not { } fields)
                continue;
            var prefix = EventIdPrefix(record.EventKind, fields.HoldId);
            if (record.EventId is { } id && id.StartsWith(prefix, StringComparison.Ordinal)
                && int.TryParse(id.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var episode))
                Apply(record.EventKind, new Hold(fields, episode));
        }
    }

    private void Apply(string eventKind, Hold hold)
    {
        var fields = hold.Fields;
        if (eventKind == HeldKind)
        {
            // A rotation replay can include holds whose releases were already observed.
            if (hold.Episode >= _nextEpisode.GetValueOrDefault(fields.HoldId))
                _active[fields.GoalId] = hold;
            return;
        }
        if (_active.TryGetValue(fields.GoalId, out var active) && active.Fields.HoldId == fields.HoldId
            && active.Episode == hold.Episode)
            _active.Remove(fields.GoalId);
        _nextEpisode[fields.HoldId] = Math.Max(_nextEpisode.GetValueOrDefault(fields.HoldId), hold.Episode + 1);
    }

    private void ReportRecordingFailure(string detail)
    {
        if (_recordingFailureReported) return;
        Console.Error.WriteLine($"LANDING_APPROVAL_EVENT_RECORD_FAILED path={writer.CurrentPath} {detail.ReplaceLineEndings(" ")}");
        _recordingFailureReported = true;
    }

    private static string EventIdPrefix(string eventKind, string holdId) => $"{eventKind}:{holdId}:";

    private sealed record Hold(LandingApprovalEventFields Fields, int Episode);
    private sealed record Transition(Hold Hold, string EventKind, string Detail);
}
