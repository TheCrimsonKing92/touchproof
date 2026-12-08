using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record ProviderUnavailableHold(
    string Provider, string ProfileName, ProviderConnectionResult State, DateTimeOffset? ObservedAt, string Fix)
{
    internal const string ReasonCode = "provider-unavailable";

    internal string Details => $"provider={Provider}; profile={ProfileName}; state={State}; fix={Fix}";
    internal string EvidenceReceipt => $"provider-connection:{ProfileName}:{State}:{ObservedAt:O}";

    internal static string DescribeFix(string cli, ProviderKind kind, ProviderConnectionResult state)
    {
        var signIn = $"run '{cli} {string.Join(' ', ProviderSignInLauncher.SignInArguments(kind))}'";
        return state switch
        {
            ProviderConnectionResult.ToolMissing => $"install the {cli} CLI, then {signIn}",
            ProviderConnectionResult.SignedOut or ProviderConnectionResult.Expired => signIn,
            _ => $"check the {cli} CLI and its sign-in, then retry"
        };
    }
}
