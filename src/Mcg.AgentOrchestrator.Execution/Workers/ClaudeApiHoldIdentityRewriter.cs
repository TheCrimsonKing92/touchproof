using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class ClaudeApiHoldIdentityRewriter
{
    internal static TaskDispatchRecord Rewrite(
        TaskDispatchRecord dispatch, string? apiKey, ClaudeApiHoldFingerprint fingerprint)
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        ArgumentNullException.ThrowIfNull(fingerprint);

        var storedIdentity = dispatch.ClaudeApiHoldIdentity;
        if (string.IsNullOrWhiteSpace(apiKey) ||
            !fingerprint.IsCurrentKeyIdentity(storedIdentity, apiKey, StringComparison.Ordinal))
        {
            return dispatch;
        }

        // With ordinal verification, a verified short identity already equals the keyed value.
        var keyedIdentity = fingerprint.Compute(apiKey);
        if (string.Equals(storedIdentity, keyedIdentity, StringComparison.Ordinal))
            return dispatch;

        return dispatch with { ClaudeApiHoldIdentity = keyedIdentity };
    }
}
