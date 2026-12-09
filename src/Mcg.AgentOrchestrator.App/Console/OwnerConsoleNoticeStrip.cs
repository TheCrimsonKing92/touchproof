namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal enum OwnerConsoleNoticeSeverity { Success, Failure, Announcement }
internal enum OwnerConsoleNoticeSource { Refresh, Action, ProgramHealth, Announcement, RestartDrain }

internal sealed record OwnerConsoleNotice(string Text, DateTimeOffset RaisedAt,
    OwnerConsoleNoticeSeverity Severity, OwnerConsoleNoticeSource Source);

// The view owns this UI-thread state. Failures live until their source recovers.
internal sealed class OwnerConsoleNoticeStrip(TimeProvider clock)
{
    internal const int SuccessLifetimeSeconds = 5;
    internal static readonly TimeSpan SuccessLifetime = TimeSpan.FromSeconds(SuccessLifetimeSeconds);
    internal const int MaxEntries = 100;
    private readonly List<OwnerConsoleNotice> _entries = [];

    internal IReadOnlyList<OwnerConsoleNotice> Visible
    {
        get
        {
            var now = clock.GetUtcNow();
            _entries.RemoveAll(entry => entry.Severity == OwnerConsoleNoticeSeverity.Success &&
                now - entry.RaisedAt >= SuccessLifetime);
            return _entries.ToArray();
        }
    }

    internal void Raise(string text, OwnerConsoleNoticeSeverity severity, OwnerConsoleNoticeSource source)
    {
        _ = Visible;
        if (severity == OwnerConsoleNoticeSeverity.Announcement) DismissAnnouncement();
        if (severity == OwnerConsoleNoticeSeverity.Failure)
            _entries.RemoveAll(entry => entry.Severity == severity && entry.Source == source && entry.Text == text);
        _entries.Insert(0, new(text, clock.GetLocalNow(), severity, source));
        Trim();
    }

    internal void DismissAnnouncement() =>
        _entries.RemoveAll(entry => entry.Severity == OwnerConsoleNoticeSeverity.Announcement);

    private void Trim()
    {
        while (_entries.Count > MaxEntries)
            _entries.RemoveAt(_entries.FindLastIndex(entry => entry.Severity != OwnerConsoleNoticeSeverity.Announcement));
    }

    internal TimeSpan? UntilNextSuccessExpiry
    {
        get
        {
            var expiry = _entries.Where(entry => entry.Severity == OwnerConsoleNoticeSeverity.Success)
                .Select(entry => (DateTimeOffset?)(entry.RaisedAt + SuccessLifetime)).Min();
            if (expiry is null) return null;
            var remaining = expiry.Value - clock.GetUtcNow();
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    internal void RefreshSucceeded() => Recover(OwnerConsoleNoticeSource.Refresh);
    internal void ActionStarted() => Recover(OwnerConsoleNoticeSource.Action);

    internal void SetProgramHealth(string? text) => Replace(OwnerConsoleNoticeSource.ProgramHealth, text);

    internal void SetRestartDrain(OwnerRestartState? restart)
    {
        var text = restart?.OpenedAt is { } opened
            ? $"Restart drain since {TimeZoneInfo.ConvertTime(opened, clock.LocalTimeZone):HH:mm}: no new dispatch, Author or Steward rounds until the conductor restarts."
            : null;
        Replace(OwnerConsoleNoticeSource.RestartDrain, text);
    }

    private void Replace(OwnerConsoleNoticeSource source, string? text)
    {
        var current = _entries.Find(entry => entry.Source == source);
        if (current?.Text == text) return;
        _entries.RemoveAll(entry => entry.Source == source);
        if (text is not null)
            _entries.Insert(0, new(text, clock.GetLocalNow(), OwnerConsoleNoticeSeverity.Failure, source));
        Trim();
    }

    private void Recover(OwnerConsoleNoticeSource source) =>
        _entries.RemoveAll(entry => entry.Severity == OwnerConsoleNoticeSeverity.Failure && entry.Source == source);

    internal string Format(int width)
    {
        var text = string.Join(" | ", Visible.Select(entry => $"{entry.RaisedAt:HH:mm:ss} {entry.Text}"));
        return width > 0 ? OwnerConsoleLineFitter.Cut(text, width) : text;
    }
}
