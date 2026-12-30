namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class MergeTrainGitObjectReader(string commonDirectory)
{
    private readonly GitObjectStoreReader _reader = new(commonDirectory);

    internal byte[] Read(string id, string type) => _reader.Read(id, type);
}
