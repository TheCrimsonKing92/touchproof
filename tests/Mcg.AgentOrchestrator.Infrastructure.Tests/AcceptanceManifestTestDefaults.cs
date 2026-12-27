using System.Text.Json.Nodes;

internal static class AcceptanceManifestTestDefaults
{
    public static string WithEngine(
        string manifest,
        [System.Runtime.CompilerServices.CallerFilePath] string sourceFilePath = "")
    {
        var candidate = JsonNode.Parse(manifest)?.AsObject()
            ?? throw new InvalidOperationException("Expected acceptance manifest JSON object.");
        if (candidate.ContainsKey("engine"))
        {
            return candidate.ToJsonString();
        }

        var hasVerifiedRoot = VerifiedRepositoryRoot.TryGetVerifiedRoot(out var verifiedRoot);
        var directory = hasVerifiedRoot
            ? new DirectoryInfo(verifiedRoot)
            : new DirectoryInfo(Path.GetDirectoryName(sourceFilePath)
                ?? throw new DirectoryNotFoundException(
                    $"Could not locate tracked acceptance manifest from source path '{sourceFilePath}'."));
        while (!hasVerifiedRoot && directory is not null &&
            !File.Exists(Path.Combine(directory.FullName, "config", "acceptance-manifest.json")))
        {
            directory = directory.Parent;
        }

        var trackedManifest = directory is not null
            ? Path.Combine(directory.FullName, "config", "acceptance-manifest.json")
            : throw new DirectoryNotFoundException(
                $"Could not locate tracked acceptance manifest from source path '{sourceFilePath}'.");
        var tracked = JsonNode.Parse(File.ReadAllText(trackedManifest))?.AsObject()
            ?? throw new InvalidOperationException("Expected tracked acceptance manifest JSON object.");
        var engine = tracked["engine"]?.DeepClone()?.AsObject()
            ?? throw new InvalidOperationException("Tracked acceptance manifest has no engine settings.");
        // Most fixtures exercise a single broad test runner, often without scanner sources.
        engine.Remove("balancedLanePool");
        engine["infrastructureTestLanes"] = new JsonArray(new JsonObject { ["name"] = "Remainder", ["filter"] = "Category!=HostIntegration" });
        engine["enforceStructuralCoverage"] = false;
        engine["timeouts"] = new JsonObject();
        candidate["engine"] = engine;
        return candidate.ToJsonString();
    }
}
