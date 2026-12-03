using Mcg.AgentOrchestrator.App.Cli;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal sealed class OwnerConsoleRunEventLatestTickReader(
    string runEventStorePath, Func<string?> observe, Func<string, DateTimeOffset?>? query = null)
{
    private readonly object _sync = new();
    private readonly Func<string, DateTimeOffset?> _query = query ?? ConductorStatusSnapshotReader.ReadLatestTick;
    private string? _version;
    private DateTimeOffset? _tick;

    internal DateTimeOffset? Read()
    {
        lock (_sync)
        {
            var version = observe();
            if (version is null)
            {
                _version = null;
                return _query(runEventStorePath);
            }

            if (version == _version)
                return _tick;

            _tick = _query(runEventStorePath);
            _version = version;
            return _tick;
        }
    }
}
