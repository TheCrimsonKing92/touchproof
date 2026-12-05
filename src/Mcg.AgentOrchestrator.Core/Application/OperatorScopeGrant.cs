namespace Mcg.AgentOrchestrator.Core;

public sealed record OperatorScopeGrant(string Path, string Purpose, bool IsNew);

// A null result means the granted path is already declared in Scope.
public delegate string? OperatorScopeGrantBriefEdit(string briefText);
