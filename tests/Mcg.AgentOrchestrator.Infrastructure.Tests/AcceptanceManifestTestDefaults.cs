using System.Text.Json.Nodes;

internal static class AcceptanceManifestTestDefaults
{
    public static string WithEngine(string manifest)
    {
        var candidate = JsonNode.Parse(manifest)?.AsObject()
            ?? throw new InvalidOperationException("Expected acceptance manifest JSON object.");
        if (candidate.ContainsKey("engine"))
        {
            return candidate.ToJsonString();
        }

        var trackedManifest = Path.Combine(VerifiedRepositoryRoot.Find(), "config", "acceptance-manifest.json");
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
