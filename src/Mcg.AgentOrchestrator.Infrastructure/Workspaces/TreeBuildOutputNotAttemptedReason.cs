namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class TreeBuildOutputNotAttemptedReason
{
    private const string Prefix = "not-attempted:";

    internal const string LiveTreeMismatch = Prefix + "live-tree-mismatch";
    internal const string NoStore = Prefix + "no-store";
    internal const string IdentityIncomplete = Prefix + "identity-incomplete";
    internal const string IdentityUnresolved = Prefix + "identity-unresolved";
    internal const string IdentityBuildArgumentsShape = Prefix + "identity-build-arguments-shape";
    internal const string IdentityTargetMissing = Prefix + "identity-target-missing";
    internal const string IdentityEvaluationArguments = Prefix + "identity-evaluation-arguments";
    internal const string IdentityArtifactsPathSwitch = Prefix + "identity-artifacts-path-switch";
    internal const string IdentitySolutionListing = Prefix + "identity-solution-listing";
    internal const string IdentityProjectFile = Prefix + "identity-project-file";
    internal const string IdentityProbeNonzeroExit = Prefix + "identity-probe-nonzero-exit";
    internal const string IdentityProbeCaptureLimited = Prefix + "identity-probe-capture-limited";
    internal const string IdentityEvaluatedPropertiesBlank = Prefix + "identity-evaluated-properties-blank";
    internal const string IdentityEvaluatedPropertiesConflict = Prefix + "identity-evaluated-properties-conflict";
    internal const string IdentityNoProjectEvaluated = Prefix + "identity-no-project-evaluated";
    internal const string IdentityProbeTimeout = Prefix + "identity-probe-timeout";

    internal static string Detail(string reason) => reason[Prefix.Length..];
}
