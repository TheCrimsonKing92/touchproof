using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

internal static class MainSuspectReleaseSupport
{
    internal const string S = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    internal const string T = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    internal const string U = "cccccccccccccccccccccccccccccccccccccccc";
    internal static readonly string[] Tests = ["Fixture.Shared.FailsA", "Fixture.Shared.FailsB"];

    internal sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "main-suspect-release-tests", Guid.NewGuid().ToString("N"));
        internal Fixture(MainSuspectReleaseProbeOutcome outcome = MainSuspectReleaseProbeOutcome.Passed)
        {
            Directory.CreateDirectory(_root);
            var path = Path.Combine(_root, "events.db");
            Events = new(new SqliteRunEventStore(path), path);
            Circuit = new(Events);
            Probe = new(outcome);
            Release = new(Events, Circuit, Tip, Probe, Lines.Add);
        }
        internal PostLandingCanaryEventStore Events { get; }
        internal AcceptanceEngineCircuitBreaker Circuit { get; }
        internal TipReader Tip { get; } = new();
        internal ProbeStub Probe { get; }
        internal List<string> Lines { get; } = [];
        internal AcceptanceEngineMainSuspectRelease Release { get; }
        internal Task FailAsync(string sha = S, string reason = "main-suspect") => FailAsync(Tests, sha, reason);
        internal async Task FailAsync(IReadOnlyList<string>? tests, string sha = S, string reason = "main-suspect")
        {
            var now = DateTimeOffset.UtcNow;
            await Events.AppendOnceAsync(PostLandingCanaryEventKind.Failed,
                new(PostLandingCanaryEventPayload.CanaryTag, sha, [], reason, tests?.Count ?? 0,
                    "shared failures", null, now, SharedFailingTests: tests),
                $"failure:{Guid.NewGuid():N}", now);
        }
        public void Dispose()
        {
            PostLandingCanaryEmergencyCircuit.Clear(Events.Identity);
            Directory.Delete(_root, recursive: true);
        }
    }

    internal sealed class TipReader : IMainTipReader
    {
        internal string? Value { get; set; } = T;
        internal bool Throws { get; set; }
        public string? ReadMainTip() => Throws ? throw new IOException("controlled tip failure") : Value;
    }

    internal sealed class ProbeStub(MainSuspectReleaseProbeOutcome outcome) : IMainSuspectReleaseProbe
    {
        internal List<(string Tip, string[] Tests)> Calls { get; } = [];
        internal Func<string, IReadOnlyList<string>, CancellationToken, Task<MainSuspectReleaseProbeResult>>? Handler { get; set; }
        public Task<MainSuspectReleaseProbeResult> RunAsync(string tip, IReadOnlyList<string> tests, CancellationToken cancellationToken)
        {
            Calls.Add((tip, tests.ToArray()));
            return Handler?.Invoke(tip, tests, cancellationToken) ?? Task.FromResult(new MainSuspectReleaseProbeResult(outcome, "probe-receipt"));
        }
    }
}
