using System.Collections;

internal static class InProcessGitConfigReadForms
{
    internal static bool Matches(IReadOnlyList<string> args) =>
        args is ["config", var key] &&
        (key.Equals("user.name", StringComparison.OrdinalIgnoreCase) ||
         key.Equals("user.email", StringComparison.OrdinalIgnoreCase));

    internal static bool TryRead(IReadOnlyList<string> args, IReadOnlyDictionary<string, string> config,
        IReadOnlyDictionary<string, string>? environment, out string output)
    {
        output = "";
        if (HasConfigOverrides(environment) || !config.TryGetValue(args[1], out var value)) return false;
        output = value + "\n";
        return true;
    }

    internal static bool HasConfigOverrides(IReadOnlyDictionary<string, string>? environment) =>
        environment?.Keys.Any(IsConfigOverride) == true ||
        HasAmbientConfigOverrides(Environment.GetEnvironmentVariables());

    internal static bool HasAmbientConfigOverrides(IDictionary environment)
    {
        var systemConfigDisabled = false;
        string? globalConfig = null;
        foreach (DictionaryEntry entry in environment)
        {
            var key = (string)entry.Key;
            if (!IsConfigOverride(key)) continue;

            if (key.Equals("GIT_CONFIG_NOSYSTEM", StringComparison.OrdinalIgnoreCase) && entry.Value is "1")
                systemConfigDisabled = true;
            else if (key.Equals("GIT_CONFIG_GLOBAL", StringComparison.OrdinalIgnoreCase) &&
                     entry.Value is string path && path.Length > 0)
                globalConfig = path;
            else
                return true;
        }

        if (!systemConfigDisabled && globalConfig is null) return false;
        return !systemConfigDisabled || globalConfig is null || !IsInertGlobalConfig(globalConfig);
    }

    private static bool IsInertGlobalConfig(string path)
    {
        if (OperatingSystem.IsWindows() ? path.Equals("NUL", StringComparison.OrdinalIgnoreCase) : path == "/dev/null")
            return true;

        if (!Path.IsPathFullyQualified(path) || Path.GetFileName(path) != "gate-gitconfig" || !File.Exists(path))
            return false;

        // The fixture GitCli fallback inherits the gate profile. Pin the bytes whose
        // settings cannot affect identity lookups or introduce an existing remote.
        ReadOnlySpan<byte> inertConfig = "[core]\n\tautocrlf = true\n\tsymlinks = false\n\tfscache = true\n[init]\n\tdefaultBranch = master\n"u8;
        using var config = File.OpenRead(path);
        if (config.Length != inertConfig.Length) return false;
        Span<byte> bytes = stackalloc byte[inertConfig.Length];
        config.ReadExactly(bytes);
        return bytes.SequenceEqual(inertConfig);
    }

    private static bool IsConfigOverride(string key) =>
        key.StartsWith("GIT_CONFIG", StringComparison.OrdinalIgnoreCase);
}
