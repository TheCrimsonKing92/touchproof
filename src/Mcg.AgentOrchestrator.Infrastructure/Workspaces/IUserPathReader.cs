namespace Mcg.AgentOrchestrator.Infrastructure;

internal interface IUserPathReader
{
    UserPathReading Read();
}

internal sealed record UserPathReading(string? Value, string? UnavailableReason)
{
    internal UserPathValueKind? ValueKind { get; init; }
    internal bool IsAvailable => Value is not null && UnavailableReason is null;
    internal static UserPathReading Available(string value) => new(value, null);
    internal static UserPathReading Available(string value, UserPathValueKind kind) =>
        new(value, null) { ValueKind = kind };
    internal static UserPathReading Unavailable(string reason) => new(null, reason);
}
