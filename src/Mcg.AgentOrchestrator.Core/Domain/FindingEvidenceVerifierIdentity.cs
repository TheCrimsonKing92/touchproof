namespace Mcg.AgentOrchestrator.Core;

public sealed record FindingEvidenceVerifierIdentity(
    FindingEvidenceVerifierAssembly App,
    FindingEvidenceVerifierAssembly Infrastructure);

public sealed record FindingEvidenceVerifierAssembly(
    string InformationalVersion,
    string Sha256,
    string? InformationalVersionReason,
    string? Sha256Reason);
