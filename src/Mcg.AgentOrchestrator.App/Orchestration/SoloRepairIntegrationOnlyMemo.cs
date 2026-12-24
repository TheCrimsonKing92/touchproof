using System.Collections.Concurrent;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class SoloRepairIntegrationOnlyMemo
{
    internal static SoloRepairIntegrationOnlyMemo Shared { get; } = new();

    internal enum Outcome { Unknown, NotIntegrationOnly, IntegrationOnly }

    internal readonly record struct Key(string Directory, string Source, string Candidate, string Main)
    {
        internal static Key Create(string directory, string source, string candidate, string main) =>
            new(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)), source, candidate, main);
    }

    private readonly ConcurrentDictionary<Key, bool> _completed = new(new KeyComparer());

    private SoloRepairIntegrationOnlyMemo() { }

    internal bool TryGet(Key key, out bool result) => _completed.TryGetValue(key, out result);

    internal void Publish(Key key, Outcome outcome)
    {
        if (outcome == Outcome.Unknown) return;
        _completed.TryAdd(key, outcome == Outcome.IntegrationOnly);
    }

    private sealed class KeyComparer : IEqualityComparer<Key>
    {
        private static readonly StringComparer Paths =
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        private static readonly StringComparer Commits = StringComparer.OrdinalIgnoreCase;

        public bool Equals(Key left, Key right) =>
            Paths.Equals(left.Directory, right.Directory) && Commits.Equals(left.Source, right.Source) &&
            Commits.Equals(left.Candidate, right.Candidate) && Commits.Equals(left.Main, right.Main);

        public int GetHashCode(Key key) => HashCode.Combine(Paths.GetHashCode(key.Directory),
            Commits.GetHashCode(key.Source), Commits.GetHashCode(key.Candidate), Commits.GetHashCode(key.Main));
    }
}
