namespace Mcg.AgentOrchestrator.Core;

public sealed record AttributionResolutionOperatorIntentPayload(
    string Resolution, string Explanation, IReadOnlyList<string> Evidence)
{
    public const string Inherited = "inherited";
    public const string Introduced = "introduced";
    public const string Retired = "retired";

    public static string? RejectionReason(string? resolution, string? explanation, IReadOnlyList<string>? evidence)
    {
        if (resolution is not (Inherited or Introduced or Retired)) return "resolution-unsupported";
        if (string.IsNullOrWhiteSpace(explanation)) return "explanation-empty";
        if (evidence is null or { Count: 0 }) return "evidence-missing";
        return evidence.Any(string.IsNullOrWhiteSpace) ? "evidence-reference-blank" : null;
    }
}
