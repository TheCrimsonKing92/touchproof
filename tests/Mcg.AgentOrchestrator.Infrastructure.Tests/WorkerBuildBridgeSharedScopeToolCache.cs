using System.Text.Json;
using System.Text.RegularExpressions;

public sealed class WorkerBuildBridgeSharedScopeToolCache : IDisposable
{
    internal string Root { get; } = Directory.CreateTempSubdirectory("mcg-bridge-scope-").FullName;
    internal Lock RepairLock { get; } = new();

    internal IEnumerable<string> PublishedEntries() => Directory.EnumerateDirectories(Root)
        .Where(path => Regex.IsMatch(Path.GetFileName(path), @"\A[a-f0-9]{64}\z"));

    internal void VerifyRepair(string? publishedBefore, string scopeToolLine, string[] bootstrapLogs,
        WorkerBuildBridgeCandidateBindings bindings)
    {
        var published = Assert.Single(PublishedEntries());
        var digest = Path.GetFileName(published);
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(published, "manifest.json")));
        Assert.Equal(digest, manifest.RootElement.GetProperty("sourceDigest").GetString());
        var tool = Path.Combine(published, "WorkerBuildScopeTool.dll");
        Assert.Equal(manifest.RootElement.GetProperty("dllSha256").GetString(),
            WorkerBuildBridgeCandidateBindings.Hash(tool).ToLowerInvariant());

        if (publishedBefore is null)
        {
            Assert.Matches($@"\Ascope-tool: cache=miss digest={digest[..12]} build_ms=[0-9]+\z", scopeToolLine);
            Assert.Single(bootstrapLogs);
            return;
        }

        Assert.Equal(publishedBefore, published);
        Assert.Equal("scope-tool: cache=hit digest=" + digest[..12], scopeToolLine);
        Assert.Empty(bootstrapLogs);
        foreach (var binding in bindings.Bindings)
        {
            var dependency = Path.Combine(published, binding.Assembly.Name + ".dll");
            Assert.Equal(binding.Assembly, WorkerBuildBridgeCandidateBindings.ReadIdentity(dependency));
        }
    }

    public void Dispose() => ScriptSandboxCleanup.DeleteOrThrow([Root]);
}
