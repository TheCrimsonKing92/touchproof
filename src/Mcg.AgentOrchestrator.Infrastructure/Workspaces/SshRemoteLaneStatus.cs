using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.Infrastructure;

// Executor-owned commitSha and treeSha are deliberately never synthesized from the request.
internal sealed record SshRemoteLaneStatus(JsonElement Fields)
{
    internal string String(string name) => Fields.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    internal TimeSpan? ReadExecutionDuration(string property)
    {
        try
        {
            if (Fields.ValueKind == JsonValueKind.Object && Fields.TryGetProperty(property, out var seconds) &&
                seconds.ValueKind == JsonValueKind.Number && seconds.TryGetDouble(out var value) &&
                value >= 0 && value < TimeSpan.MaxValue.TotalSeconds)
                return TimeSpan.FromSeconds(value);
        }
        catch (InvalidOperationException) { /* Timing evidence is optional. */ }
        catch (OverflowException) { /* Timing evidence is optional. */ }
        return null;
    }

    internal static SshRemoteLaneStatus? Read(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.ValueKind == JsonValueKind.Object ? new(document.RootElement.Clone()) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
    internal (int ExitCode, string[] Names) Completion()
    {
        if (!Fields.TryGetProperty("exitCode", out var exit) || exit.ValueKind != JsonValueKind.Number || !exit.TryGetInt32(out var code))
            throw new RemoteLaneTransportException("missing-or-invalid-exitCode");
        if (!Fields.TryGetProperty("trx", out var trx)) throw new RemoteLaneTransportException("missing-trx");
        var entries = TrxEntries(trx) ?? throw new RemoteLaneTransportException("invalid-trx-name: non-string");
        var names = new List<string>();
        foreach (var entry in entries)
        {
            if (entry.ValueKind != JsonValueKind.String)
                throw new RemoteLaneTransportException("invalid-trx-name: non-string");
            var name = entry.GetString()!;
            if (!IsValidTrxName(name))
                throw new RemoteLaneTransportException($"invalid-trx-name: {RemoteLaneStatusValueText.Sanitize(name)}");
            if (IsRunnerTrxName(name)) names.Add(name);
        }
        if (names.Count == 0 && code == 0)
            throw new RemoteLaneTransportException("no-trx-produced exitCode=0");
        return (code, names.ToArray());
    }

    internal string[] IgnoredTrx()
    {
        if (!Fields.TryGetProperty("trx", out var trx) || TrxEntries(trx) is not { } entries) return [];
        return entries.Where(entry => entry.ValueKind == JsonValueKind.String)
            .Select(entry => entry.GetString()!)
            .Where(name => IsValidTrxName(name) && !IsRunnerTrxName(name))
            .ToArray();
    }

    private static JsonElement[]? TrxEntries(JsonElement trx) => trx.ValueKind switch
    {
        JsonValueKind.String => [trx],
        JsonValueKind.Array => trx.EnumerateArray().ToArray(),
        _ => null
    };

    private static bool IsValidTrxName(string name) =>
        Regex.IsMatch(name, @"\A[A-Za-z0-9._-]+\.trx\z", RegexOptions.CultureInvariant);

    // MtpTestRunner joins the project, invocation, retry and filter, then sanitizes the stem.
    // The filter tail can start with a dash after sanitization and gains a hash when shortened.
    internal static bool IsRunnerTrxName(string name) =>
        Regex.IsMatch(name, @"\Asummary-[A-Za-z0-9_.-]+-[1-9][0-9]*-r[1-9][0-9]*(?:-[A-Za-z0-9_.-]*[A-Za-z0-9_])?\.trx\z",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal string[] SlotTimingNames()
    {
        if (!Fields.TryGetProperty("slotTiming", out var timing)) return [];
        if (timing.ValueKind != JsonValueKind.Array)
            throw new RemoteLaneTransportException("invalid-slot-timing-name: non-array");
        var suffix = Path.GetFileName(LaneSlotTimingReader.PathFor("lane.trx"))["lane".Length..];
        var pattern = "^[A-Za-z0-9._-]+" + Regex.Escape(suffix) + "\\z";
        var names = new List<string>();
        foreach (var entry in timing.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String)
                throw new RemoteLaneTransportException("invalid-slot-timing-name: non-string");
            var name = entry.GetString()!;
            if (!Regex.IsMatch(name, pattern, RegexOptions.CultureInvariant))
                throw new RemoteLaneTransportException($"invalid-slot-timing-name: {RemoteLaneStatusValueText.Sanitize(name)}");
            names.Add(name);
        }
        return names.ToArray();
    }
    internal (int ExitCode, string[] Names) BuildCheckCompletion()
    {
        if (!Fields.TryGetProperty("exitCode", out var exit) || exit.ValueKind != JsonValueKind.Number || !exit.TryGetInt32(out var code))
            throw new RemoteLaneTransportException("missing-or-invalid-exitCode");
        if (!Fields.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
            throw new RemoteLaneTransportException("missing-or-invalid-files");
        var names = new List<string>();
        foreach (var file in files.EnumerateArray())
        {
            if (file.ValueKind != JsonValueKind.String ||
                !Regex.IsMatch(file.GetString()!, "^[A-Za-z0-9._-]+\\.(txt|json)\\z", RegexOptions.CultureInvariant))
                throw new RemoteLaneTransportException("invalid-build-file-name");
            names.Add(file.GetString()!);
        }
        if (code == 0 && (!names.Contains("build-output.txt") || !names.Contains("worker-build-receipt.json")))
            throw new RemoteLaneTransportException("missing-build-check-files exitCode=0");
        return (code, names.ToArray());
    }
    internal RemoteLaneResult BuildCheckResult(int code, string[] paths) => Result(code, []) with
    {
        BuildOutputPath = paths.FirstOrDefault(path => Path.GetFileName(path) == "build-output.txt"),
        BuildReceiptPath = paths.FirstOrDefault(path => Path.GetFileName(path) == "worker-build-receipt.json")
    };
    internal RemoteLaneResult Result(int code, string[] paths) => new(String("executorId"), String("lane"),
        String("filterHash"), String("commitSha"), String("treeSha"), String("mainSha"), String("manifestIdentity"), code, paths,
        TestSettings: ReadTestSettings()) { LaneToolResolution = ReadToolResolution() };

    private AcceptanceLaneToolResolution? ReadToolResolution()
    {
        if (!Fields.TryGetProperty("toolResolution", out var resolution) || resolution.ValueKind != JsonValueKind.Object ||
            !TryReadPath("dotnet", out var dotnet) || !TryReadPath("git", out var git) || !TryReadPath("pwsh", out var pwsh))
            return null;

        var firstMissing = dotnet is null ? "dotnet" : git is null ? "git" : pwsh is null ? "pwsh" : null;
        if (resolution.TryGetProperty("missingTool", out var missingTool)
            ? firstMissing is null || missingTool.ValueKind != JsonValueKind.String || missingTool.GetString() != firstMissing
            : firstMissing is not null)
            return null;

        return new(firstMissing) { DotnetPath = dotnet, GitPath = git, PwshPath = pwsh };

        bool TryReadPath(string name, out string? path)
        {
            path = null;
            if (!resolution.TryGetProperty(name, out var value)) return false;
            if (value.ValueKind == JsonValueKind.Null) return true;
            if (value.ValueKind != JsonValueKind.String) return false;
            path = value.GetString();
            return !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) && !path.Any(char.IsControl);
        }
    }

    private IReadOnlyDictionary<string, string>? ReadTestSettings()
    {
        try { return AcceptanceDeclaredTestSettings.Read(Fields); }
        catch (InvalidDataException) { throw new RemoteLaneTransportException("invalid-testSettings"); }
    }
}
