namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record SoloRepairFailureSignature(string ClassName, string Assertion)
{
    internal static SoloRepairFailureSignature? From(string identity, string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;

        var assertion = message.Split(['\r', '\n'], 2)[0].Trim();
        var trxSuffix = assertion.LastIndexOf(" (trx: ", StringComparison.Ordinal);
        if (trxSuffix >= 0 && assertion.EndsWith(')'))
            assertion = assertion[..trxSuffix].TrimEnd();

        var selector = AcceptanceTrxTestIdentityResolver.NormalizeSelector(identity);
        var separator = selector.LastIndexOf('.');
        return separator > 0 && assertion.Length > 0 ? new(selector[..separator], assertion) : null;
    }
}
