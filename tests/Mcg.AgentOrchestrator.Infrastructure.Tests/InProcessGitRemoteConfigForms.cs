using System.Text;
using System.Text.RegularExpressions;

internal static class InProcessGitRemoteConfigForms
{
    internal static bool Matches(IReadOnlyList<string> args) =>
        args is ["remote", "add", var name, var url] && Regex.IsMatch(name, @"\A[A-Za-z0-9][A-Za-z0-9_-]*\z") &&
        url.Length > 0 && !url.StartsWith('-') && url == url.Trim() &&
        url.All(c => c is >= ' ' and <= '~' and not ('"' or '#' or ';'));

    internal static bool TryPlan(FixtureRepositoryWriter writer, IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string>? environment, out Action? action)
    {
        action = null;
        var name = args[2];
        if (InProcessGitConfigReadForms.HasConfigOverrides(environment) ||
            Path.Exists(Path.Combine(writer.CommonDirectory, "packed-refs")) ||
            Path.Exists(Path.Combine(writer.CommonDirectory, "packed-refs.lock")) ||
            Path.Exists(Path.Combine(writer.CommonDirectory, "refs/remotes", name)) ||
            Path.Exists(Path.Combine(writer.CommonDirectory, "remotes", name)) ||
            Path.Exists(Path.Combine(writer.CommonDirectory, "branches", name))) return false;
        var config = Path.Combine(writer.CommonDirectory, "config");
        var before = File.ReadAllBytes(config);
        // The safe-repository parse precedes this read. Refuse remote sections
        // here as well, and compare these bytes again while holding config.lock.
        if (before.Length == 0 || before[^1] != '\n' ||
            before.Any(c => c != '\r' && c != '\n' && c != '\t' && (c < 32 || c > 126)) ||
            Regex.IsMatch(Encoding.ASCII.GetString(before), @"^\s*\[\s*remote\b", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            return false;

        var url = args[3].Replace("\\", "\\\\");
        var section = $"[remote \"{name}\"]\n\turl = {url}\n\tfetch = +refs/heads/*:refs/remotes/{name}/*\n";
        action = () => writer.AppendConfig(before, Encoding.ASCII.GetBytes(section));
        return true;
    }
}
