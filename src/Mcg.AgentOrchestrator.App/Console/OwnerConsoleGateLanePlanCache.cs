using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal sealed class OwnerConsoleGateLanePlanCache(Func<string, string, AcceptanceGateLanePlan?>? read = null)
{
    private readonly Func<string, string, AcceptanceGateLanePlan?> _read = read ?? new OwnerConsoleGateLanePlanReader().Read;
    private readonly object _gate = new();
    private readonly Dictionary<(string Path, string Attempt), OwnerConsoleStampedFileCache<AcceptanceGateLanePlan?>> _entries = [];

    internal LoadScope BeginLoad() => new(this);

    private AcceptanceGateLanePlan? Read((string Path, string Attempt) key)
    {
        lock (_gate)
        {
            var entry = _entries.GetValueOrDefault(key) ??
                new OwnerConsoleStampedFileCache<AcceptanceGateLanePlan?>(key.Path, path => _read(path, key.Attempt));
            try
            {
                var plan = entry.Get();
                _entries[key] = entry;
                return plan;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                NotSupportedException or System.Security.SecurityException)
            {
                // Stamp capture can reject a path before the reader handles it.
                _entries.Remove(key);
                return _read(key.Path, key.Attempt);
            }
        }
    }

    private void Prune(HashSet<(string Path, string Attempt)> requested)
    {
        lock (_gate)
        {
            foreach (var key in _entries.Keys.Where(key => !requested.Contains(key)).ToArray())
                _entries.Remove(key);
        }
    }

    internal sealed class LoadScope(OwnerConsoleGateLanePlanCache cache)
    {
        private readonly HashSet<(string Path, string Attempt)> _requested = [];

        internal AcceptanceGateLanePlan? Read(string path, string attempt)
        {
            var key = (path, attempt);
            _requested.Add(key);
            return cache.Read(key);
        }

        internal void Complete() => cache.Prune(_requested);
    }
}
