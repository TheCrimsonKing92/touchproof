using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Mcg.AgentOrchestrator.Infrastructure;

// Accounting for launcher paths that already manage child lifetime themselves.
internal static class ProcessOwnerAccountingJob
{
    internal static HandleListLaunchedProcess StartSuppressed(ProcessStartInfo info, ProcessOwnerKind owner, string identity)
    {
        var registry = ProcessOwnerRegistry.Current;
        if (registry is null || !OperatingSystem.IsWindows())
            return HandleListProcessLauncher.StartSuppressed(info);

        var name = JobName(owner, identity);
        using var job = TryCreate(name);
        if (job is null)
            return HandleListProcessLauncher.StartSuppressed(info);

        var id = Register(registry, job, owner, name);
        try
        {
            var child = HandleListProcessLauncher.StartSuppressed(info, job: job);
            registry.KeepUntilEmpty(id);
            return child;
        }
        catch
        {
            registry.Drop(id);
            throw;
        }
    }

    internal static void ObserveExisting(ProcessOwnerKind owner, string identity, int pid)
    {
        if (ProcessOwnerRegistry.Current is not { } registry || !OperatingSystem.IsWindows())
            return;

        var heartbeatPath = owner == ProcessOwnerKind.Worker ? identity : null;
        var name = heartbeatPath is null ? JobName(owner, identity) : ProcessOwnerRegistry.WorkerJobName(heartbeatPath);
        if (registry.ContainsName(name))
            return;

        var handle = ProcessOwnerJobReader.Open(name);
        if (handle.IsInvalid || !ProcessOwnerJobReader.Contains(handle, pid))
        {
            handle.Dispose();
            return;
        }
        var id = registry.Register(owner, handle, pid, heartbeatPath, name, existing: true);
        registry.KeepUntilEmpty(id);
    }

    internal static long Register(ProcessOwnerRegistry registry, SafeFileHandle job, ProcessOwnerKind owner, string? name = null) =>
        OwnedProcessGroup.WindowsJob.TryDuplicateCurrentProcessHandle(job, out var duplicate)
            ? registry.Register(owner, duplicate, name: name)
            : 0;

    private static string JobName(ProcessOwnerKind owner, string identity) =>
        "Local\\mcg-process-owner-" + Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes($"{owner}:{identity.ToUpperInvariant()}")));

    private static SafeFileHandle? TryCreate(string name)
    {
        try { return OwnedProcessGroup.WindowsJob.CreateAccountingJob(name); }
        catch (Win32Exception) { return null; }
    }
}
