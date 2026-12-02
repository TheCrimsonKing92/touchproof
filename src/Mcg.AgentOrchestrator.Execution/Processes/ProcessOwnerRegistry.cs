using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Mcg.AgentOrchestrator.Infrastructure;

// The conductor installs one registry for its lifetime. Other processes already contribute to
// the outer job, so registering their nested jobs would count those processes twice.
internal sealed class ProcessOwnerRegistry : IDisposable
{
    private static ProcessOwnerRegistry? _current;
    private readonly object _gate = new();
    private readonly Dictionary<long, ProcessOwnerRegistration> _groups = [];
    private readonly Dictionary<string, long> _names = new(StringComparer.Ordinal);
    private readonly List<ProcessOwnerRegistration> _completed = [];
    private long _nextId;
    private bool _disposed;

    internal static ProcessOwnerRegistry? Current => Volatile.Read(ref _current);

    internal static string WorkerJobName(string heartbeatPath) =>
        "Local\\mcg-worker-owner-" + Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(Path.GetFullPath(heartbeatPath).ToUpperInvariant())));

    internal bool TryInstall() => Interlocked.CompareExchange(ref _current, this, null) is null;

    internal long Register(ProcessOwnerKind owner, SafeFileHandle duplicate, int dispatchPid = 0,
        string? heartbeatPath = null, string? name = null, bool existing = false)
    {
        lock (_gate)
        {
            if (_disposed || name is not null && _names.ContainsKey(name))
            {
                duplicate.Dispose();
                return 0;
            }

            var id = ++_nextId;
            _groups.Add(id, new(id, owner, duplicate, name, dispatchPid, heartbeatPath, existing));
            if (name is not null)
                _names.Add(name, id);
            return id;
        }
    }

    internal void RegisterNamed(ProcessOwnerKind owner, string name, bool existing,
        int dispatchPid = 0, string? heartbeatPath = null)
    {
        lock (_gate)
        {
            if (_disposed || _names.ContainsKey(name))
                return;

            var id = ++_nextId;
            _groups.Add(id, new(id, owner, null, name, dispatchPid, heartbeatPath, existing)
            {
                RetireWhenEmpty = owner == ProcessOwnerKind.Worker
            });
            _names.Add(name, id);
        }
    }

    internal void KeepUntilEmpty(long id)
    {
        lock (_gate)
            if (_groups.TryGetValue(id, out var entry))
                entry.RetireWhenEmpty = true;
    }

    internal bool ContainsName(string name)
    {
        lock (_gate)
            return _names.ContainsKey(name);
    }

    internal void CompleteNamed(string name, ProcessOwnerJobCounters? final)
    {
        lock (_gate)
        {
            if (!_names.TryGetValue(name, out var id))
                return;

            Drop(id, final);
        }
    }

    internal void Complete(long id)
    {
        lock (_gate)
        {
            if (_groups.TryGetValue(id, out var entry) && entry.Handle is { } handle)
                Drop(id, ProcessOwnerJobReader.Read(handle));
        }
    }

    internal void Drop(long id, ProcessOwnerJobCounters? final = null)
    {
        lock (_gate)
        {
            if (!_groups.Remove(id, out var entry))
                return;

            if (entry.JobName is { } name)
                _names.Remove(name);
            entry.Handle?.Dispose();
            if (final.HasValue)
            {
                entry.Final = final;
                _completed.Add(entry);
            }
        }
    }

    // Serialize reads with closing handles. A read cannot extend a kill-on-close job's lifetime.
    internal void Observe(Action<ProcessOwnerRegistration> read)
    {
        lock (_gate)
        {
            foreach (var entry in _groups.Values.ToArray())
                read(entry);
            foreach (var entry in _completed)
                read(entry);
            _completed.Clear();
        }
    }

    internal ProcessOwnerRegistration[] Snapshot()
    {
        lock (_gate)
            return _groups.Values.ToArray();
    }

    public void Dispose()
    {
        Interlocked.CompareExchange(ref _current, null, this);
        lock (_gate)
        {
            _disposed = true;
            foreach (var entry in _groups.Values)
                entry.Handle?.Dispose();
            _groups.Clear();
            _names.Clear();
            _completed.Clear();
        }
    }
}
