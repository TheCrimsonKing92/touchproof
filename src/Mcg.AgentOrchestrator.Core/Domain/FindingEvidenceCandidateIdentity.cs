namespace Mcg.AgentOrchestrator.Core;

public sealed record FindingEvidenceCandidateIdentity(
    string? SourceTreeId,
    string? SourceTreeIdReason,
    IReadOnlyList<FindingEvidenceCandidateTestProjectIdentity> TestProjects)
{
    public bool Equals(FindingEvidenceCandidateIdentity? other) =>
        ReferenceEquals(this, other) || other is not null &&
        SourceTreeId == other.SourceTreeId &&
        SourceTreeIdReason == other.SourceTreeIdReason &&
        TestProjects.SequenceEqual(other.TestProjects);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(SourceTreeId);
        hash.Add(SourceTreeIdReason);
        foreach (var project in TestProjects)
            hash.Add(project);
        return hash.ToHashCode();
    }
}

public sealed record FindingEvidenceCandidateTestProjectIdentity(
    string Project,
    string? DirectoryPath,
    string? TreeId,
    string? TreeIdReason);
