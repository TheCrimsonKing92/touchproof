using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mcg.AgentOrchestrator.Infrastructure;

/// <summary>
/// Startup fails exactly when first_tick_ms exceeds the largest first_tick_ms
/// among recorded passing samples in the pre-launch window.
/// </summary>
internal sealed class ShadowStartBaseline(string directory, string repository)
{
    private const int Capacity = 32;
    private readonly string _path = Path.Combine(directory, "shadow-start", "baselines",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(repository))) + ".json");

    internal sealed record Sample(
        [property: JsonRequired, JsonPropertyName("first_tick_ms")] long FirstTickMs,
        [property: JsonRequired, JsonPropertyName("wall_ms")] long WallMs,
        [property: JsonRequired, JsonPropertyName("peak_working_set_bytes")] long PeakWorkingSetBytes,
        [property: JsonRequired, JsonPropertyName("busy_millicores")] ulong BusyMillicores);

    private sealed record Window(int Version, Sample[] Samples);
    internal sealed record Limits(long StartupMs, long TotalMs);

    internal sealed record Snapshot(long MaximumFirstTickMs)
    {
        internal bool Accepts(long firstTickMs) => firstTickMs <= MaximumFirstTickMs;

        internal Limits LaunchLimits()
        {
            checked
            {
                var headroom = Math.Max(1000, (MaximumFirstTickMs + 3) / 4);
                var startup = MaximumFirstTickMs + headroom;
                var total = startup + Math.Max(60000, headroom);
                _ = TimeSpan.FromTicks(total * TimeSpan.TicksPerMillisecond);
                return new(startup, total);
            }
        }
    }

    internal static ShadowStartBaseline ForWorktree(string worktree)
    {
        var root = Environment.GetEnvironmentVariable("MCG_ORCHESTRATOR_DATA")?.Trim();
        if (string.IsNullOrEmpty(root))
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            root = string.IsNullOrWhiteSpace(local)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".mcg-agent-orchestrator")
                : Path.Combine(local, "Mcg.AgentOrchestrator");
        }
        var host = Path.TrimEndingDirectorySeparator(AcceptancePartitionVerdictCache.ResolveHostStateRoot(worktree));
        return new(Path.GetFullPath(root), OperatingSystem.IsWindows() ? host.ToUpperInvariant() : host);
    }

    internal Snapshot? ReadSnapshot()
    {
        var samples = Read();
        return samples.Length == 0 ? null : new(samples.Max(s => s.FirstTickMs));
    }

    internal Sample[] Read()
    {
        try
        {
            using var stream = File.Open(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (JsonSerializer.Deserialize<Window>(stream) is not { Version: 1, Samples: { Length: > 0 and <= Capacity } samples }
                || samples.Any(s => s is null || s.FirstTickMs < 0 || s.WallMs < 0 || s.PeakWorkingSetBytes < 0))
                throw new InvalidDataException("Invalid shadow-start baseline.");
            return samples;
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
    }

    internal async Task RecordAsync(Sample sample, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sample.FirstTickMs);
        ArgumentOutOfRangeException.ThrowIfNegative(sample.WallMs);
        ArgumentOutOfRangeException.ThrowIfNegative(sample.PeakWorkingSetBytes);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        await using var lease = await AcquireAsync(token).ConfigureAwait(false);
        var window = new Window(1, Read().Append(sample).TakeLast(Capacity).ToArray());
        var temporary = _path + "." + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllBytesAsync(temporary, JsonSerializer.SerializeToUtf8Bytes(window), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, _path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private async Task<FileStream> AcquireAsync(CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return File.Open(_path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
            catch (IOException ex) when (attempt < 100 && (ex.HResult & 0xffff) is 32 or 33 or 11)
            {
                await Task.Delay(25, token).ConfigureAwait(false);
            }
        }
    }
}
