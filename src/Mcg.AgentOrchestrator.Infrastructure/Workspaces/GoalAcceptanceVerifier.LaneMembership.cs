namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed partial class GoalAcceptanceVerifier
{
    internal sealed partial class AcceptanceManifestCheck
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsResolvedInfrastructureLane { get; init; }

        [System.Text.Json.Serialization.JsonIgnore]
        public bool RequiresBuildSystemChange { get; init; }

        [System.Text.Json.Serialization.JsonIgnore]
        public bool AllowsEmptySelection { get; init; }

        [System.Text.Json.Serialization.JsonIgnore]
        internal AcceptanceSelectedLaneCosts? SelectedCosts { get; init; }

        [System.Text.Json.Serialization.JsonIgnore]
        internal double? PackerWallSeconds { get; init; }
    }

    internal static AcceptanceManifestCheck BuildInfrastructureShardCheck(
        AcceptanceManifestCheck check,
        AcceptanceTestLane lane) =>
        AcceptanceLaneMembership.BuildInfrastructureShardCheck(check, lane);

    private static IEnumerable<string> TranslateCheckMtpFilter(
        AcceptanceManifestCheck check, string filter) =>
        check.IsResolvedInfrastructureLane
            ? AcceptanceCheckCommandBuilder.TranslateResolvedLaneFilter(filter)
            : TranslateMtpFilter(filter);
}
