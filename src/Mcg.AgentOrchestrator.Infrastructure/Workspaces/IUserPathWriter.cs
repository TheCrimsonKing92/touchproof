namespace Mcg.AgentOrchestrator.Infrastructure;

internal interface IUserPathWriter
{
    UserPathWriteResult Write(string value, UserPathValueKind kind);
}

internal enum UserPathValueKind
{
    String,
    ExpandString
}

internal sealed record UserPathWriteResult(bool Succeeded, string? FailureReason);
