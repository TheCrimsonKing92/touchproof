using System.Reflection;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: reflects over compiled store metadata only.
public sealed class CohortAcceptanceStoreLandingSurfaceTests
{
    [Fact]
    public void LandingLifecycleMethods_AreAbsentFromCohortStore()
    {
        string[] landingMethods = ["PrepareLanding", "RecoverPreparedLandings", "FinalizeLanding", "CompleteLandingEffects"];
        string[] cohortHelpers = ["TryPrepareLanding", "CheckLandingDeadline", "RequireLandingPreparation"];
        Assert.Empty(ExposedMethods(typeof(CohortAcceptanceStore)).Intersect(landingMethods.Concat(cohortHelpers)));
        Assert.Null(typeof(CohortAcceptanceStore).Assembly.GetType(
            "Mcg.AgentOrchestrator.Infrastructure.AcceptanceCohortLandingRecovery", throwOnError: false));

        var mergeTrainMethods = ExposedMethods(typeof(MergeTrainAcceptanceStore)).ToHashSet(StringComparer.Ordinal);
        Assert.All(landingMethods, method => Assert.Contains(method, mergeTrainMethods));
    }

    private static IEnumerable<string> ExposedMethods(Type store) =>
        store.GetMethods(BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public |
                BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            .Where(method => method.IsPublic || method.IsAssembly || method.IsFamilyOrAssembly || method.IsFamilyAndAssembly)
            .Select(method => method.Name);
}
