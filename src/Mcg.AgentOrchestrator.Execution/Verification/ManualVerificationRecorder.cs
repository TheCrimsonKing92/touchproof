using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

public static class ManualVerificationRecorder
{
    private const string PassedCommand = "manual-verification passed";
    private const string FailedCommand = "manual-verification failed";

    public static bool IsPassedManualRecord(TaskVerificationRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return record.Command == PassedCommand;
    }

    public static bool IsFailedManualRecord(TaskVerificationRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return record.Command == FailedCommand;
    }

    public static TaskVerificationRecord Create(
        bool passed,
        string note,
        string workingDirectory,
        DateTimeOffset completedAt,
        bool preserveNote = false)
    {
        if (string.IsNullOrWhiteSpace(note))
        {
            throw new ArgumentException("Manual verification note cannot be empty.", nameof(note));
        }

        var resolvedNote = preserveNote ? note : note.Trim();
        var standardOutput = passed ? resolvedNote : string.Empty;
        var standardError = passed ? string.Empty : resolvedNote;
        return new TaskVerificationRecord(
            passed ? PassedCommand : FailedCommand,
            workingDirectory,
            passed ? 0 : 1,
            standardOutput,
            standardError,
            completedAt,
            FullStandardOutput: standardOutput,
            FullStandardError: standardError);
    }
}
