using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Mcg.AgentOrchestrator.Core;

/// <summary>Preserves probe-completion deduplication when a receipt's text has been released.</summary>
internal sealed record ProviderHoldProbeCompletion(int ReceiptHash, string TextDigest)
{
    private static readonly ConditionalWeakTable<TaskVerificationRecord, ProviderHoldProbeCompletion> Retained = new();
    internal static IEqualityComparer<TaskVerificationRecord> Comparer { get; } = new CompletionComparer();

    internal static ProviderHoldProbeCompletion? GetRetained(TaskVerificationRecord verification) =>
        Retained.TryGetValue(verification, out var identity) ? identity : null;

    internal static void RegisterRetained(TaskVerificationRecord view, TaskVerificationRecord source) =>
        Retained.Add(view, GetRetained(source) ?? Read(source));

    private static ProviderHoldProbeCompletion Read(TaskVerificationRecord verification)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(verification.Command);
        Append(verification.WorkingDirectory);
        Append(verification.StandardOutput);
        Append(verification.StandardError);
        Append(verification.FullStandardOutput);
        Append(verification.FullStandardError);
        Append(verification.AuthoritativeStandardOutput);
        Append(verification.AuthoritativeStandardError);
        Append(verification.StandardOutputPath);
        Append(verification.StandardErrorPath);
        Append(verification.ModelFitNote);
        Append(verification.HumanInputQuestion);
        Append(verification.ReviewedCommit);
        Append(verification.OrchestratorFailureReason);
        Append(verification.ReviewFindingTouchProofDiagnostic);
        Append(verification.HumanInputQuestionFingerprint);
        Append(verification.HumanInputBlockerFingerprint);
        Append(verification.ReconciliationOriginRule);
        Append(verification.FullStandardOutputUnavailableReason);
        Append(verification.FullStandardErrorUnavailableReason);
        Append(verification.CompletionVerdictRule);
        Append(verification.HumanInputEvidenceOwner);
        Append(verification.AcceptanceCriteriaVersionHash);
        return new(verification.GetHashCode(), Convert.ToHexString(hash.GetHashAndReset()));

        void Append(string? value)
        {
            Span<int> length = [value?.Length ?? -1];
            hash.AppendData(MemoryMarshal.AsBytes(length));
            hash.AppendData(MemoryMarshal.AsBytes(value.AsSpan()));
        }
    }

    private sealed class CompletionComparer : IEqualityComparer<TaskVerificationRecord>
    {
        public bool Equals(TaskVerificationRecord? left, TaskVerificationRecord? right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left is null || right is null) return false;
            var leftIdentity = GetRetained(left);
            var rightIdentity = GetRetained(right);
            return leftIdentity is null && rightIdentity is null
                ? left == right : (leftIdentity ?? Read(left)) == (rightIdentity ?? Read(right));
        }

        public int GetHashCode(TaskVerificationRecord verification) =>
            GetRetained(verification)?.ReceiptHash ?? verification.GetHashCode();
    }
}
