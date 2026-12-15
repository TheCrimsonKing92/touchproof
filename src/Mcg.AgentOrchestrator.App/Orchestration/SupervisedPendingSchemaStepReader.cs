using System.Reflection;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class SupervisedPendingSchemaStepReader
{
    private const string RegistrySource = "src/Mcg.AgentOrchestrator.Execution/Persistence/StoreSchemaRegistry.cs";
    private const string StateMigrationSource = "src/Mcg.AgentOrchestrator.Execution/Persistence/StateDbMigrations.cs";
    private readonly Lazy<HashSet<string>> _declaringSources;
    private readonly QuiescenceRequiredCommitRecord? _quiescenceRequiredCommits;
    private readonly Func<string?>? _resolveSuccessorCommit;

    internal SupervisedPendingSchemaStepReader(
        Func<IEnumerable<string>>? declaringSources = null,
        QuiescenceRequiredCommitRecord? quiescenceRequiredCommits = null,
        Func<string?>? resolveSuccessorCommit = null)
    {
        _declaringSources = new(() => (declaringSources ?? EnumerateDeclaringSources)()
            .Select(path => NormalizePath(path) ?? throw new InvalidOperationException($"Invalid store schema source path '{path}'."))
            .ToHashSet(StringComparer.OrdinalIgnoreCase));
        _quiescenceRequiredCommits = quiescenceRequiredCommits;
        _resolveSuccessorCommit = resolveSuccessorCommit;
    }

    internal static SupervisedPendingSchemaStepReader ForWorkspace(OrchestratorWorkspace workspace)
    {
        var home = OrchestratorHome.ResolveForProcess();
        return new(
            quiescenceRequiredCommits: QuiescenceRequiredCommitRecord.ForOrchestratorDirectory(workspace.OrchestratorDirectory),
            resolveSuccessorCommit: () =>
            {
                if (!home.IsHome(workspace))
                    return null;

                // Home staging builds from this checkout. Read its candidate as the drain is scheduled.
                var head = GitCli.Run(workspace.ExecutionDirectory, 5_000, "rev-parse", "HEAD");
                return head.Succeeded ? head.Output.Trim() : null;
            });
    }

    internal IReadOnlyList<StateSchemaCompatibilityKind?>? Read(ConductorSelfRelaunchRequest request)
    {
        if (request.ChangedFiles is not { } changedFiles)
            return null;

        try
        {
            var declaringSources = _declaringSources.Value;
            var touchesDeclaringSource = false;
            foreach (var path in changedFiles)
            {
                var normalized = NormalizePath(path);
                if (normalized is null)
                    return null;
                touchesDeclaringSource |= declaringSources.Contains(normalized);
            }

            if (!touchesDeclaringSource)
                return [];

            var commit = _resolveSuccessorCommit?.Invoke();
            return commit is not null && _quiescenceRequiredCommits?.Contains(commit) == false ? [] : null;
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException or StackOverflowException))
        {
            return null;
        }
    }

    internal static bool RequiresUpgradeDrain(
        Func<ConductorSelfRelaunchRequest, IReadOnlyList<StateSchemaCompatibilityKind?>?>? reader,
        ConductorSelfRelaunchRequest request)
    {
        if (reader is null)
            return false;

        try
        {
            return StateSchemaCompatibility.RequiresQuiescence(reader(request));
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException or StackOverflowException))
        {
            return true;
        }
    }

    internal static string? TryGetDeclaringSource(string storeName) =>
        storeName == StateDbMigrations.StoreName
            ? StateMigrationSource
            : StoreSchemaRegistry.Inventory.FirstOrDefault(entry => entry.StoreName == storeName)?.SourceFile;

    private static IEnumerable<string> EnumerateDeclaringSources()
    {
        yield return RegistrySource;
        foreach (var store in StoreSchemaRegistry.Inventory)
            yield return store.SourceFile;

        // The plan uses registered stores and adds state migrations separately.
        foreach (var storeName in StoreSetupRunner.RegisteredStoreNames.Append(StateDbMigrations.StoreName))
            yield return TryGetDeclaringSource(storeName)
                ?? throw new InvalidOperationException($"No schema source declared for store '{storeName}'.");

        Assembly[] assemblies =
        [
            typeof(StoreSchemaRegistry).Assembly,
            typeof(MultiRepositoryLandingRecordStore).Assembly,
            typeof(SupervisedPendingSchemaStepReader).Assembly
        ];
        foreach (var assembly in assemblies)
        foreach (var type in assembly.GetTypes())
        foreach (var method in type.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic |
                                               BindingFlags.Static | BindingFlags.Instance))
        {
            if (method.GetCustomAttribute<StoreSchemaSourceAttribute>(inherit: false) is { } source)
                yield return source.SourceFile;
        }
    }

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var normalized = path.Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..];

        if (Path.IsPathRooted(normalized) || normalized.Contains(':') ||
            normalized.IndexOfAny(Path.GetInvalidPathChars()) >= 0 ||
            normalized.Split('/').Any(segment => segment.Length == 0 || segment.EndsWith('.') || segment.EndsWith(' ')))
            return null;

        return normalized;
    }
}
