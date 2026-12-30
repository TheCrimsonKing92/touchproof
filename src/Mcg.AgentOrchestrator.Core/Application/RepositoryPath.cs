namespace Mcg.AgentOrchestrator.Core;

public static class RepositoryPath
{
    public static string Normalize(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        var remaining = path.Replace('\\', '/').Trim().AsSpan().TrimStart('/');
        while (remaining.StartsWith("./", StringComparison.Ordinal))
        {
            remaining = remaining[2..].TrimStart('/');
        }

        return remaining.ToString();
    }
}
