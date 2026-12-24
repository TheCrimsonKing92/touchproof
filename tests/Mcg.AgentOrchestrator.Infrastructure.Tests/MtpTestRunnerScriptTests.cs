using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

[Xunit.Collection(TestCollections.ProcessSpawning)]
[Xunit.Trait("Isolation", "ProcessSpawningSerialized")]
public sealed class MtpTestRunnerScriptTests
{
    private const string SandboxProject = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj";
    private const string LinkedWorktreeProject = "tests/Fixture.B.Tests/Fixture.B.Tests.csproj";
    private const string RelativeWorktreeTarget = "fixture.sln";

    private static readonly AsyncLocal<InvocationCounterScope?> ActiveInvocationCounters = new();
    internal static int _discoveryInvocations => ActiveInvocationCounters.Value?.Discoveries ?? 0;
    internal static int _powerShellInvocations => ActiveInvocationCounters.Value?.PowerShellLaunches ?? 0;

    internal sealed class InvocationCounterScope : IDisposable
    {
        private readonly InvocationCounterScope? _previous;
        private int _discoveries;
        private int _powerShellLaunches;

        private InvocationCounterScope(InvocationCounterScope? previous) => _previous = previous;

        internal int Discoveries => Volatile.Read(ref _discoveries);
        internal int PowerShellLaunches => Volatile.Read(ref _powerShellLaunches);

        internal static InvocationCounterScope Begin()
        {
            var scope = new InvocationCounterScope(ActiveInvocationCounters.Value);
            ActiveInvocationCounters.Value = scope;
            return scope;
        }

        internal static void CountDiscovery() =>
            ActiveInvocationCounters.Value?.IncrementDiscovery();

        internal static void CountPowerShellLaunch() =>
            ActiveInvocationCounters.Value?.IncrementPowerShellLaunch();

        private void IncrementDiscovery() => Interlocked.Increment(ref _discoveries);
        private void IncrementPowerShellLaunch() => Interlocked.Increment(ref _powerShellLaunches);

        public void Dispose() => ActiveInvocationCounters.Value = _previous;
    }
    // The same unchanged case passed in 00:06:02.49 on 2026-08-21; this budget is a hang guard, not a performance assertion.
    internal static readonly TimeSpan NativeMtpRealProcessHangGuard = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ProcessControlReadinessHangGuard = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RealProcessControlShortHangGuard = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RealProcessControlCompletionDelay = TimeSpan.FromSeconds(3);

    [Xunit.Fact(DisplayName = "Repository_test_projects_opt_into_native_MTP_dotnet_test")]
    public void RepositoryTestProjectsOptIntoNativeMtpDotnetTest()
    {
        var root = RepositoryRoot();
        using var globalJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "global.json")));
        Xunit.Assert.Equal(
            "Microsoft.Testing.Platform",
            globalJson.RootElement.GetProperty("test").GetProperty("runner").GetString());

        var properties = XDocument.Load(Path.Combine(root, "Directory.Build.props"));
        Xunit.Assert.Empty(properties.Descendants("TestingPlatformDotnetTestSupport"));
        Xunit.Assert.Equal(
            "$(McgIsolatedArtifactsPath)\\bin\\$(MSBuildProjectName)\\",
            properties.Descendants("BaseOutputPath").Single().Value);
        Xunit.Assert.Equal(
            "$(McgIsolatedArtifactsPath)\\obj\\$(MSBuildProjectName)\\",
            properties.Descendants("BaseIntermediateOutputPath").Single().Value);
        Xunit.Assert.Equal("false", properties.Descendants("AppendTargetFrameworkToOutputPath").Single().Value);
        Xunit.Assert.Contains(
            "$(MSBuildProjectDirectory)\\obj\\**",
            properties.Descendants("DefaultItemExcludes").Last().Value,
            StringComparison.Ordinal);
        Xunit.Assert.Contains(
            "$(MSBuildProjectDirectory)\\bin\\**",
            properties.Descendants("DefaultItemExcludes").Last().Value,
            StringComparison.Ordinal);

        string[] testProjects =
        [
            "tests/Mcg.AgentOrchestrator.Core.Tests/Mcg.AgentOrchestrator.Core.Tests.csproj",
            "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj",
            "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ProviderEnvironment/Mcg.AgentOrchestrator.Infrastructure.ProviderEnvironment.Tests.csproj",
            "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Cli/Mcg.AgentOrchestrator.Infrastructure.Cli.Tests.csproj",
        ];
        foreach (var project in testProjects)
        {
            var document = XDocument.Load(Path.Combine(root, project));
            Xunit.Assert.Equal("true", document.Descendants("IsTestProject").Single().Value, ignoreCase: true);
            Xunit.Assert.Equal("Exe", document.Descendants("OutputType").Single().Value, ignoreCase: true);
            Xunit.Assert.Equal(
                "true",
                document.Descendants("UseMicrosoftTestingPlatformRunner").Single().Value,
                ignoreCase: true);
        }
    }

    private static readonly (string Project, string TestClass)[] RepositoryManagedProjectCases =
    [
        ("tests/Mcg.AgentOrchestrator.Core.Tests/Mcg.AgentOrchestrator.Core.Tests.csproj", "RepositoryChangeClassifierTests"),
        ("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj", "ProcessStartInfoSourceGuardTests"),
        ("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ProviderEnvironment/Mcg.AgentOrchestrator.Infrastructure.ProviderEnvironment.Tests.csproj", "ProviderDefaultTests"),
        ("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Cli/Mcg.AgentOrchestrator.Infrastructure.Cli.Tests.csproj", "CliArgumentNormalizationTests"),
    ];

    [Xunit.Fact]
    public void ManagedProjectTheoriesRetainAllRepositoryProjectCases()
    {
        var expected = RepositoryManagedProjectCases;
        var theoryMethods = new[]
        {
            typeof(MtpTestRunnerScriptTestsManagedProjectRebuild).GetMethod(nameof(MtpTestRunnerScriptTestsManagedProjectRebuild.ManagedMtpRunnerExecutesEveryRepositoryTestProjectAfterIsolatedBuild))!
        };
        var actual = theoryMethods
            .SelectMany(method => method.CustomAttributes)
            .Where(attribute => attribute.AttributeType == typeof(Xunit.InlineDataAttribute))
            .Select(InlineDataPair)
            .OrderBy(item => item.Project, StringComparer.Ordinal)
            .ToArray();

        Xunit.Assert.Equal(expected.OrderBy(item => item.Project, StringComparer.Ordinal), actual);
    }

    [Xunit.Fact]
    public void ManagedProjectGuardRejectsEachSingleMissingRepositoryProjectCase()
    {
        var expected = RepositoryManagedProjectCases;
        var actual = typeof(MtpTestRunnerScriptTestsManagedProjectRebuild)
            .GetMethod(nameof(MtpTestRunnerScriptTestsManagedProjectRebuild.ManagedMtpRunnerExecutesEveryRepositoryTestProjectAfterIsolatedBuild))!
            .CustomAttributes
            .Where(attribute => attribute.AttributeType == typeof(Xunit.InlineDataAttribute))
            .Select(InlineDataPair)
            .OrderBy(item => item.Project, StringComparer.Ordinal)
            .ToArray();
        Xunit.Assert.Equal(expected.OrderBy(item => item.Project, StringComparer.Ordinal), actual);

        var exercised = 0;
        foreach (var omitted in expected)
        {
            var missing = actual.Where(item => item != omitted).ToArray();
            Xunit.Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
                Xunit.Assert.Equal(expected.OrderBy(item => item.Project, StringComparer.Ordinal), missing));
            var duplicateReplacement = missing.Append(missing[0])
                .OrderBy(item => item.Project, StringComparer.Ordinal).ToArray();
            Xunit.Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
                Xunit.Assert.Equal(expected.OrderBy(item => item.Project, StringComparer.Ordinal), duplicateReplacement));
            exercised++;
        }
        Xunit.Assert.Equal(4, exercised);
    }

    [Xunit.Fact]
    public void ManagedProjectTheoriesPlaceOnlyCoreCaseInOrdinaryTheory()
    {
        static (string Project, string TestClass)[] Cases(Type type)
        {
            var method = type.GetMethod(nameof(MtpTestRunnerScriptTestsManagedProjectRebuild.ManagedMtpRunnerExecutesEveryRepositoryTestProjectAfterIsolatedBuild));
            if (method is null)
            {
                return [];
            }
            return method.CustomAttributes
                .Where(attribute => attribute.AttributeType == typeof(Xunit.InlineDataAttribute))
                .Select(InlineDataPair)
                .OrderBy(item => item.Project, StringComparer.Ordinal)
                .ToArray();
        }

        var ordinary = Cases(typeof(MtpTestRunnerScriptTests));
        var rebuild = Cases(typeof(MtpTestRunnerScriptTestsManagedProjectRebuild));
        (string Project, string TestClass)[] expectedOrdinary = [];
        Xunit.Assert.Equal(expectedOrdinary, ordinary);
        (string Project, string TestClass)[] expectedRebuild =
        [
            ("tests/Mcg.AgentOrchestrator.Core.Tests/Mcg.AgentOrchestrator.Core.Tests.csproj", "RepositoryChangeClassifierTests"),
            ("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj", "ProcessStartInfoSourceGuardTests"),
            ("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ProviderEnvironment/Mcg.AgentOrchestrator.Infrastructure.ProviderEnvironment.Tests.csproj", "ProviderDefaultTests"),
            ("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Cli/Mcg.AgentOrchestrator.Infrastructure.Cli.Tests.csproj", "CliArgumentNormalizationTests"),
        ];
        Xunit.Assert.Equal(expectedRebuild.OrderBy(item => item.Project, StringComparer.Ordinal), rebuild);
        Xunit.Assert.Equal(ordinary.Length + rebuild.Length,
            ordinary.Concat(rebuild).Select(item => item.Project).Distinct(StringComparer.Ordinal).Count());
    }

    [Xunit.Fact]
    public void ManagedProjectRebuildCasesRouteOnlyToBuildSystemChangeLane()
    {
        var root = RepositoryRoot();
        var lanes = AcceptanceInfrastructureLaneResolver.ResolveIdentity(AcceptanceGateEngineSettings.Load(root), root).Lanes;
        var rebuild = Assert.Single(AcceptanceLaneMembership.LanesIncluding(lanes,
            typeof(MtpTestRunnerScriptTestsManagedProjectRebuild).FullName!));
        Assert.Equal("MtpManagedProjectRebuild 1", rebuild.Name);
        Assert.True(rebuild.RequiresBuildSystemChange);
        var ordinary = Assert.Single(AcceptanceLaneMembership.LanesIncluding(lanes, typeof(MtpTestRunnerScriptTests).FullName!));
        Assert.Equal("ProcessSpawningSerialized 1", ordinary.Name);
        Assert.False(ordinary.RequiresBuildSystemChange);
    }

    private static (string Project, string TestClass) InlineDataPair(System.Reflection.CustomAttributeData attribute)
    {
        var arguments = (IReadOnlyList<System.Reflection.CustomAttributeTypedArgument>)attribute
            .ConstructorArguments
            .Single()
            .Value!;
        return ((string)arguments[0].Value!, (string)arguments[1].Value!);
    }

    [Xunit.Fact(DisplayName = "Real_process_guard_fires_when_child_outlives_injected_budget_and_passes_with_production_guard")]
    public void RealProcessGuardFiresWhenChildOutlivesInjectedBudgetAndPassesWithProductionGuard()
    {
        var root = Path.Combine(Path.GetTempPath(), "mcg-mtp-real-process-guard", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var shortReady = Path.Combine(root, "short.ready");
            var shortStartInfo = RealProcessControlStartInfo(
                root,
                shortReady,
                neverExits: false,
                completionDelay: RealProcessControlCompletionDelay);

            Xunit.Assert.True(
                RealProcessControlCompletionDelay > RealProcessControlShortHangGuard,
                "The real child delay must exceed the injected guard by construction.");

            var timeout = Xunit.Assert.Throws<RealProcessHangGuardException>(
                () => Run(shortStartInfo, RealProcessControlShortHangGuard, readinessPath: shortReady));

            Xunit.Assert.Contains(
                $"{RealProcessControlShortHangGuard.TotalSeconds:0} seconds",
                timeout.Message,
                StringComparison.Ordinal);
            Xunit.Assert.Contains("elapsed=", timeout.Message, StringComparison.Ordinal);
            Xunit.Assert.True(timeout.RootExited, "The short-guard process must be reaped.");

            var generousReady = Path.Combine(root, "generous.ready");
            var generousResult = Run(
                RealProcessControlStartInfo(
                    root,
                    generousReady,
                    neverExits: false,
                    completionDelay: RealProcessControlCompletionDelay),
                NativeMtpRealProcessHangGuard,
                readinessPath: generousReady);

            Xunit.Assert.Equal(0, generousResult.ExitCode);
            Xunit.Assert.True(File.Exists(generousReady), "The generous arm must execute the real child command.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact(DisplayName = "Real_process_guard_fails_and_reaps_when_dependency_never_exits")]
    public void RealProcessGuardFailsAndReapsWhenDependencyNeverExits()
    {
        var root = Path.Combine(Path.GetTempPath(), "mcg-mtp-real-process-never-exits", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var readyPath = Path.Combine(root, "never.ready");
            var descendantPidPath = Path.Combine(root, "descendant.pid");
            var guard = TimeSpan.FromSeconds(1);
            var startInfo = RealProcessControlStartInfo(
                root,
                readyPath,
                neverExits: true,
                descendantPidPath: descendantPidPath);

            var timeout = Xunit.Assert.Throws<RealProcessHangGuardException>(
                () => Run(startInfo, guard, readinessPath: readyPath, descendantPidPath: descendantPidPath));

            Xunit.Assert.Contains($"{guard.TotalSeconds:0} seconds", timeout.Message, StringComparison.Ordinal);
            Xunit.Assert.Contains("elapsed=", timeout.Message, StringComparison.Ordinal);
            Xunit.Assert.True(timeout.RootExited, "The guarded PowerShell root must be reaped.");
            Xunit.Assert.True(timeout.DescendantExited, "The never-exiting descendant must be reaped.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact(DisplayName = "MTP_script_filter_translation_and_filename_bounding_match_gate_conventions")]
    public void MtpScriptFilterTranslationAndFilenameBoundingMatchGateConventions()
    {
        var module = Path.Combine(RepositoryRoot(), "scripts", "MtpTestRunner.psm1");
        var command = $"Import-Module '{module.Replace("'", "''")}' -Force; " +
            "$result = [ordered]@{ args = @(ConvertTo-MtpFilterArguments 'FullyQualifiedName~GoalWorktreeTests&FullyQualifiedName!~Cleanup&Category!=HostIntegration'); name = Get-MtpBoundedFileName ('x' * 400) }; " +
            "$result | ConvertTo-Json -Compress";

        var result = RunPowerShellCommand(RepositoryRoot(), command);

        Xunit.Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        using var document = JsonDocument.Parse(result.Stdout.Trim());
        var arguments = document.RootElement.GetProperty("args").EnumerateArray().Select(value => value.GetString()).ToArray();
        Xunit.Assert.Equal(
            ["--filter-class", "*GoalWorktreeTests*", "--filter-not-class", "*Cleanup*", "--filter-not-trait", "Category=HostIntegration"],
            arguments);
        var fileName = document.RootElement.GetProperty("name").GetString();
        Xunit.Assert.NotNull(fileName);
        Xunit.Assert.True(fileName!.Length <= 200, fileName);
        Xunit.Assert.Matches(@"-[0-9a-f]{16}\.trx$", fileName);
    }

    [Xunit.Fact]
    public void BooleanGrammar_PreservesRepresentableOperatorsAndRejectsLoss()
    {
        using var invocationCounters = InvocationCounterScope.Begin();
        var launchesBefore = _powerShellInvocations;
        using var cases = TranslateMtpFilterCases(
        [
            "FullyQualifiedName~AlphaTests|FullyQualifiedName~BetaTests",
            "FullyQualifiedName~AlphaTests&Name~SelectsOne",
            "(FullyQualifiedName~AlphaTests|FullyQualifiedName~BetaTests)&Category!=HostIntegration",
            "FullyQualifiedName~AlphaTests|Name~SelectsOne",
            "FullyQualifiedName~AlphaTests&FullyQualifiedName~BetaTests",
            "DisplayName~Selects one test",
            "(FullyQualifiedName~MtpTestRunnerScriptTests&FullyQualifiedName!~MtpTestRunnerScriptTestsManagedProjectRebuild)|FullyQualifiedName~MtpTestRunnerScriptTestsManagedProjectRebuild",
            "(Name~Alpha&Name!~Beta)|Name~Gamma"
        ]);
        Assert.Equal(8, cases.RootElement.GetArrayLength());
        JsonElement Find(string filter) => cases.RootElement.EnumerateArray()
            .Single(item => item.GetProperty("filter").GetString() == filter);
        string[] Translated(string filter)
        {
            var item = Find(filter);
            Assert.True(item.GetProperty("ok").GetBoolean(), item.GetProperty("message").GetString());
            return item.GetProperty("args").EnumerateArray().Select(value => value.GetString()!).ToArray();
        }
        string Rejected(string filter)
        {
            var item = Find(filter);
            Assert.False(item.GetProperty("ok").GetBoolean());
            return item.GetProperty("message").GetString()!;
        }
        Assert.Equal(
            ["--filter-class", "*AlphaTests*", "--filter-class", "*BetaTests*"],
            Translated("FullyQualifiedName~AlphaTests|FullyQualifiedName~BetaTests"));
        Assert.Equal(
            ["--filter-class", "*AlphaTests*", "--filter-method", "*SelectsOne*"],
            Translated("FullyQualifiedName~AlphaTests&Name~SelectsOne"));
        Assert.Equal(
            ["--filter-class", "*AlphaTests*", "--filter-class", "*BetaTests*", "--filter-not-trait", "Category=HostIntegration"],
            Translated("(FullyQualifiedName~AlphaTests|FullyQualifiedName~BetaTests)&Category!=HostIntegration"));

        var crossKind = Rejected("FullyQualifiedName~AlphaTests|Name~SelectsOne");
        Assert.Contains("joins different predicate kinds", crossKind, StringComparison.Ordinal);
        Assert.Contains("FullyQualifiedName~AlphaTests|Name~SelectsOne", crossKind, StringComparison.Ordinal);
        Assert.Contains("Supported syntax:", crossKind, StringComparison.Ordinal);

        var sameKindAnd = Rejected("FullyQualifiedName~AlphaTests&FullyQualifiedName~BetaTests");
        Assert.Contains("joins two positive class predicates", sameKindAnd, StringComparison.Ordinal);
        Assert.Contains("repeated positive arguments of one kind are ORed", sameKindAnd, StringComparison.Ordinal);

        var displayName = Rejected("DisplayName~Selects one test");
        Assert.Contains("filters method symbols", displayName, StringComparison.Ordinal);
        Assert.Contains("use Name~Method", displayName, StringComparison.Ordinal);

        var unsafeHoist = Rejected(
            "(FullyQualifiedName~MtpTestRunnerScriptTests&FullyQualifiedName!~MtpTestRunnerScriptTestsManagedProjectRebuild)|FullyQualifiedName~MtpTestRunnerScriptTestsManagedProjectRebuild");
        Assert.Contains("alternative-local exclusion", unsafeHoist, StringComparison.Ordinal);
        Assert.Contains("would become global", unsafeHoist, StringComparison.Ordinal);
        Assert.Contains("silently narrowing the requested union", unsafeHoist, StringComparison.Ordinal);

        var unsupportedAlternative = Rejected("(Name~Alpha&Name!~Beta)|Name~Gamma");
        Assert.Contains("each alternative must be one positive predicate", unsupportedAlternative, StringComparison.Ordinal);
        Assert.DoesNotContain("negative predicates may not be alternatives", unsupportedAlternative, StringComparison.Ordinal);
        Assert.Equal(1, _powerShellInvocations - launchesBefore);
    }

    [Xunit.Fact]
    public void UnsupportedFilter_FailsBeforeBuildOrResultCreation()
    {
        using var sandbox = ScriptSandbox.Create("success");
        var buildMarker = Path.Combine(sandbox.Root, "unsupported-filter-build.txt");
        var fakeDotnet = sandbox.CreateBuildStub(exitCode: 0, buildMarker);

        var result = sandbox.RunSummary(
            filter: "FullyQualifiedName~AlphaTests|Name~SelectsOne",
            noBuild: false,
            dotnetPath: fakeDotnet);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("FILTER FAILURE - managed build/test processes were not launched", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("joins different predicate kinds", result.Stdout, StringComparison.Ordinal);
        Assert.False(File.Exists(buildMarker));
        var terminal = TerminalSummary(result);
        Assert.True(string.IsNullOrWhiteSpace(terminal.GetProperty("resultsDirectory").GetString()));
        Assert.Empty(terminal.GetProperty("trxPaths").EnumerateArray());
    }

    [Xunit.Fact]
    public void InitializeResultsDirectory_WritesAtomicOwnershipSidecar()
    {
        var module = Path.Combine(RepositoryRoot(), "scripts", "MtpTestRunner.psm1").Replace("'", "''", StringComparison.Ordinal);
        var nonce = Guid.NewGuid().ToString("N");
        var command = $"Import-Module '{module}' -Force; " +
            $"$root = Join-Path (Get-DefaultMtpResultsRoot) 'sidecar-{nonce}'; " +
            "try { $env:MCG_ACCEPTANCE_GATE_ATTEMPT_ID = 'attempt-123'; " +
            "$dir = Initialize-MtpResultsDirectory -ResultsRoot $root -RunLabel 'ownership'; " +
            "Get-Content -Raw (Join-Path $dir '.mtp-run-ownership.json') } " +
            "finally { Remove-Item Env:MCG_ACCEPTANCE_GATE_ATTEMPT_ID -ErrorAction SilentlyContinue; Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue }";

        var result = RunPowerShellCommand(RepositoryRoot(), command);

        Xunit.Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        using var document = JsonDocument.Parse(result.Stdout.Trim());
        Xunit.Assert.Equal(1, document.RootElement.GetProperty("schemaVersion").GetInt32());
        Xunit.Assert.Equal("attempt-123", document.RootElement.GetProperty("attemptId").GetString());
        Xunit.Assert.Equal("ownership", document.RootElement.GetProperty("runLabel").GetString());
        Xunit.Assert.True(document.RootElement.GetProperty("ownerProcessId").GetInt32() > 0);
    }

    [Xunit.Fact(DisplayName = "MTP_results_directory_reports_removal_of_the_unowned_run_directory_when_the_sidecar_write_fails")]
    public void InitializeResultsDirectory_RemovesAndReportsRunDirectoryWhenOwnershipWriteFails()
    {
        var module = Path.Combine(RepositoryRoot(), "scripts", "MtpTestRunner.psm1").Replace("'", "''", StringComparison.Ordinal);
        var nonce = Guid.NewGuid().ToString("N");
        var command = $"$module = Import-Module '{module}' -Force -PassThru; " +
            "& $module { Set-Item -Path 'function:script:Write-MtpRunOwnershipSidecar' -Value { param([string]$ResultsDirectory, [string]$RunLabel, [string]$AttemptId) return $false } }; " +
            $"$root = Join-Path (Get-DefaultMtpResultsRoot) 'sidecar-reject-{nonce}'; " +
            "try { $message = ''; " +
            "try { [void](Initialize-MtpResultsDirectory -ResultsRoot $root -RunLabel 'ownership') } catch { $message = $_.Exception.Message } " +
            "$leftovers = @(if (Test-Path -LiteralPath $root) { Get-ChildItem -LiteralPath $root -Force | ForEach-Object { $_.Name } }); " +
            "[ordered]@{ message = $message; leftovers = $leftovers } | ConvertTo-Json -Compress } " +
            "finally { Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue }";

        var result = RunPowerShellCommand(RepositoryRoot(), command);

        Xunit.Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        using var document = JsonDocument.Parse(result.Stdout.Trim());
        var message = document.RootElement.GetProperty("message").GetString();
        Xunit.Assert.Contains("undecidable to retention sweeps, so no run was started", message, StringComparison.Ordinal);
        // The removal outcome is stated, never assumed: a swallowed failure here would claim the
        // orphan was cleaned up while leaving a directory every retention sweep must call undecidable.
        Xunit.Assert.Contains("No unowned run directory was left behind.", message, StringComparison.Ordinal);
        Xunit.Assert.Empty(document.RootElement.GetProperty("leftovers").EnumerateArray());
    }

    [Xunit.Fact(DisplayName = "MTP_results_directory_names_the_surviving_unowned_orphan_when_its_removal_also_fails")]
    public void InitializeResultsDirectory_NamesOrphanWhenRemovalAlsoFails()
    {
        var module = Path.Combine(RepositoryRoot(), "scripts", "MtpTestRunner.psm1").Replace("'", "''", StringComparison.Ordinal);
        var nonce = Guid.NewGuid().ToString("N");
        // The sidecar writer leaves an exclusively opened file behind, so the orphan removal is forced
        // to fail. Silence here would report a clean failure while a sweep-undecidable directory lives on.
        var command = $"$module = Import-Module '{module}' -Force -PassThru; " +
            "$global:McgLockStream = $null; " +
            "& $module { Set-Item -Path 'function:script:Write-MtpRunOwnershipSidecar' -Value { " +
            "param([string]$ResultsDirectory, [string]$RunLabel, [string]$AttemptId) " +
            "$global:McgLockStream = [System.IO.File]::Open((Join-Path $ResultsDirectory 'locked.bin'), 'CreateNew', 'Write', 'None'); return $false } }; " +
            $"$root = Join-Path (Get-DefaultMtpResultsRoot) 'sidecar-locked-{nonce}'; " +
            "try { $message = ''; " +
            "try { [void](Initialize-MtpResultsDirectory -ResultsRoot $root -RunLabel 'ownership') } catch { $message = $_.Exception.Message } " +
            "[ordered]@{ message = $message } | ConvertTo-Json -Compress } " +
            "finally { if ($null -ne $global:McgLockStream) { $global:McgLockStream.Dispose() } " +
            "Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue }";

        var result = RunPowerShellCommand(RepositoryRoot(), command);

        Xunit.Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        using var document = JsonDocument.Parse(result.Stdout.Trim());
        var message = document.RootElement.GetProperty("message").GetString();
        Xunit.Assert.Contains("could also not be removed", message, StringComparison.Ordinal);
        Xunit.Assert.Contains("until it is deleted by hand", message, StringComparison.Ordinal);
        Xunit.Assert.DoesNotContain("No unowned run directory was left behind", message, StringComparison.Ordinal);
    }

    [Xunit.Fact(DisplayName = "MTP_partition_validation_comes_from_manifest_and_precedes_build")]
    public void MtpPartitionValidationComesFromManifestAndPrecedesBuild()
    {
        using var sandbox = ScriptSandbox.Create("success");
        var buildMarker = Path.Combine(sandbox.Root, "build-started.txt");
        var fakeDotnet = sandbox.CreateBuildStub(exitCode: 0, buildMarker);

        var result = sandbox.RunPartition("Typo", noBuild: false, dotnetPath: fakeDotnet);

        Xunit.Assert.Equal(21, result.ExitCode);
        Xunit.Assert.Contains("UNKNOWN PARTITION 'Typo'", result.Stdout, StringComparison.Ordinal);
        Xunit.Assert.Contains("GoalWorktree", result.Stdout, StringComparison.Ordinal);
        Xunit.Assert.False(File.Exists(buildMarker));
        var terminal = TerminalSummary(result);
        Xunit.Assert.Equal("failed", terminal.GetProperty("outcome").GetString());
        Xunit.Assert.Equal(21, terminal.GetProperty("exitCode").GetInt32());
    }

    [Xunit.Fact(DisplayName = "MTP_partition_runner_streams_output_and_passes_manifest_filter_arguments")]
    public void MtpPartitionRunnerStreamsOutputAndPassesManifestFilterArguments()
    {
        using var sandbox = ScriptSandbox.Create("success");

        var result = sandbox.RunPartition("GoalWorktree", testHostTimeoutSeconds: 17);

        Xunit.Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        Xunit.Assert.Contains("stub stdout", result.Stdout, StringComparison.Ordinal);
        Xunit.Assert.Contains("stub stderr", result.Stdout, StringComparison.Ordinal);
        Xunit.Assert.Contains("TRX:", result.Stdout, StringComparison.Ordinal);
        Xunit.Assert.Contains("PARTITION GREEN", result.Stdout, StringComparison.Ordinal);
        var arguments = File.ReadAllLines(sandbox.ArgumentLog);
        Xunit.Assert.Contains("--no-ansi", arguments);
        Xunit.Assert.Contains("--report-trx", arguments);
        Xunit.Assert.Contains("--timeout", arguments);
        Xunit.Assert.Contains("17s", arguments);
        Xunit.Assert.Contains("--filter-class", arguments);
        Xunit.Assert.Contains("*GoalWorktreeTests*", arguments);
        Xunit.Assert.DoesNotContain(arguments, argument => argument.Contains("testhost", StringComparison.OrdinalIgnoreCase));
        var trxPath = result.Stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Single(line => line.StartsWith("TRX: ", StringComparison.Ordinal))[5..];
        Xunit.Assert.True(trxPath.Length <= 240, trxPath);
        var terminal = TerminalSummary(result);
        Xunit.Assert.Equal("completed", terminal.GetProperty("outcome").GetString());
        Xunit.Assert.Equal(0, terminal.GetProperty("exitCode").GetInt32());
        Xunit.Assert.True(terminal.GetProperty("exitConfirmed").GetBoolean());
        Xunit.Assert.False(terminal.GetProperty("artifactsRetained").GetBoolean());
    }

    [Xunit.Fact(DisplayName = "MTP_summary_partition_defaults_to_the_infrastructure_test_project")]
    public void MtpSummaryPartitionDefaultsToTheInfrastructureTestProject()
    {
        using var sandbox = ScriptSandbox.Create("success");

        var result = sandbox.RunSummaryPartition("GoalWorktree");

        Xunit.Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        Xunit.Assert.Contains("stub stdout", result.Stdout, StringComparison.Ordinal);
        var arguments = File.ReadAllLines(sandbox.ArgumentLog);
        Xunit.Assert.Contains("*GoalWorktreeTests*", arguments);
    }

    [Xunit.Theory]
    [Xunit.InlineData("success")]
    [Xunit.InlineData("failed")]
    public void NestedDiagnostics_RunExit_PreservesFilesAcrossCleanup(string behavior)
    {
        using var sandbox = ScriptSandbox.Create(behavior);
        sandbox.AddNestedDiagnosticsToRunner();
        var result = sandbox.RunPartition("GoalWorktree");
        var terminal = TerminalSummary(result);
        Assert.Equal(behavior == "success" ? 0 : 3, result.ExitCode);
        var original = terminal.GetProperty("resultsDirectory").GetString()!;
        var retained = behavior == "success" ? terminal.GetProperty("retainedEvidenceDirectory").GetString()! : original;
        var diagnostics = Path.Combine(retained, "nested-managed-projects", "p-1234abcd");
        Assert.Equal("nested build sentinel", File.ReadAllText(Path.Combine(diagnostics, "build.binlog")));
        Assert.Equal("nested phase sentinel", File.ReadAllText(Path.Combine(diagnostics, "phases.jsonl")));
        Assert.Equal("nested custody sentinel", File.ReadAllText(Path.Combine(diagnostics, ".mtp-run-ownership.json")));
        Assert.True(File.Exists(Path.Combine(retained, ".mtp-run-ownership.json")));
        Assert.Equal(behavior != "success", Directory.Exists(original));
        if (behavior == "success")
        {
            Assert.Empty(GateAttemptFileKinds.Census(GateAttemptFileKinds.Catalog,
                Directory.EnumerateFiles(retained, "*", SearchOption.AllDirectories)));
            using var receipt = JsonDocument.Parse(File.ReadAllText(Path.Combine(retained, "run-identity.json")));
            var files = receipt.RootElement.GetProperty("nestedManagedProjects").EnumerateArray().ToArray();
            Assert.Equal(3, files.Length);
            foreach (var file in files)
            {
                var path = Path.Combine(retained, file.GetProperty("file").GetString()!);
                Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))),
                    file.GetProperty("sha256").GetString());
                Assert.Equal(new FileInfo(path).Length, file.GetProperty("bytes").GetInt64());
            }
        }
    }

    [Xunit.Fact]
    public void NestedDiagnostics_InvalidLayout_FailsRetentionWithoutRemovingOriginal()
    {
        using var sandbox = ScriptSandbox.Create("success");
        sandbox.AddNestedDiagnosticsToRunner(malformed: true);
        var result = sandbox.RunPartition("GoalWorktree");
        var terminal = TerminalSummary(result);
        Assert.Equal("failed", terminal.GetProperty("outcome").GetString());
        Assert.NotEqual(0, result.ExitCode);
        Assert.True(terminal.GetProperty("artifactsRetained").GetBoolean());
        Assert.Contains("EVIDENCE RETENTION FAILURE", result.Stdout, StringComparison.Ordinal);
        var original = terminal.GetProperty("resultsDirectory").GetString()!;
        Assert.Equal("nested build sentinel", File.ReadAllText(Path.Combine(original,
            "nested-managed-projects", "p-1234abcd", "build.binlog")));
    }

    [Xunit.Fact]
    public void NestedDiagnostics_MissingOrDuplicateResultsArgument_FailsLoudly()
    {
        Assert.Throws<InvalidOperationException>(() => MtpManagedProjectDiagnostics.ResolveResultsDirectory([]));
        Assert.Throws<InvalidOperationException>(() => MtpManagedProjectDiagnostics.ResolveResultsDirectory(["--results-directory"]));
        Assert.Throws<InvalidOperationException>(() => MtpManagedProjectDiagnostics.ResolveResultsDirectory(
            ["--results-directory", "first", "--results-directory", "second"]));
    }

    [Xunit.Fact]
    public void NestedDiagnostics_DirectMtpTelemetry_ProvidesValidatedCustody()
    {
        using var results = new NestedDiagnosticsResultsDirectory();
        var directory = results.Path;
        GoalAcceptanceVerifierTestTelemetry.PrepareTestTelemetryForRun(
            new GoalAcceptanceVerifier.DotnetTestTelemetry([Path.Combine(directory, "case.trx")], []));
        string diagnosticsPath;
        using (var diagnostics = new MtpManagedProjectDiagnostics(directory, "project.csproj", "SelectedTests"))
        {
            diagnosticsPath = diagnostics.DirectoryPath;
            diagnostics.Complete();
        }
        using var ownership = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, ".mtp-run-ownership.json")));
        Assert.Equal(Environment.ProcessId, ownership.RootElement.GetProperty("ownerProcessId").GetInt32());
        var records = File.ReadAllLines(Path.Combine(diagnosticsPath, "phases.jsonl"));
        Assert.Equal(2, records.Length);
        using var final = JsonDocument.Parse(records[1]);
        Assert.Equal("project-exit", final.RootElement.GetProperty("kind").GetString());
        Assert.Equal("passed", final.RootElement.GetProperty("outcome").GetString());
    }

    [Xunit.Fact]
    public void NestedDiagnostics_PhaseRecords_WriteIdentityOnceAndReferenceLastOutput()
    {
        using var results = new NestedDiagnosticsResultsDirectory();
        var directory = results.Path;
        GoalAcceptanceVerifierTestTelemetry.PrepareTestTelemetryForRun(
            new GoalAcceptanceVerifier.DotnetTestTelemetry([Path.Combine(directory, "case.trx")], []));
        string recordsPath;
        const string failureText = "Successful nested build did not retain its binlog.";
        using (var diagnostics = new MtpManagedProjectDiagnostics(directory, "project.csproj", "SelectedTests"))
        {
            recordsPath = Path.Combine(diagnostics.DirectoryPath, "phases.jsonl");
            Assert.Equal(3, diagnostics.RunPhase("test", Child("test", 3)).ExitCode);
            var failure = Assert.Throws<IOException>(() => diagnostics.RunPhase("build", Child("build", 0)));
            Assert.Equal(failureText, failure.Message);
        }

        var records = File.ReadLines(recordsPath).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        Assert.Equal(Enumerable.Range(1, records.Length), records.Select(record => record.GetProperty("seq").GetInt32()));
        AssertPhase("test", "phase-exit", 3);
        var failed = AssertPhase("build", "phase-failure", 0);
        Assert.Equal("exception", failed.GetProperty("outcome").GetString());
        Assert.Contains(failureText, failed.GetProperty("error").GetString(), StringComparison.Ordinal);

        ProcessStartInfo Child(string phase, int exitCode)
        {
            var path = recordsPath.Replace("'", "''", StringComparison.Ordinal);
            var start = PowerShellStartInfo(directory);
            start.ArgumentList.Add("-Command");
            // Wait until the observer has recorded the live child before allowing it to exit.
            start.ArgumentList.Add(
                "do { " +
                $"$file = [IO.File]::Open('{path}', 'Open', 'Read', 'ReadWrite'); " +
                "$reader = [IO.StreamReader]::new($file); try { $records = $reader.ReadToEnd() } finally { $reader.Dispose() }; " +
                $"}} until ($records -match '\"kind\":\"phase-start\"[^\r\n]*\"phase\":\"{phase}\"'); " +
                $"[Console]::Out.Write('{phase}-stdout-' + ('x' * 5000)); [Console]::Error.Write('{phase}-stderr'); exit {exitCode}");
            return start;
        }

        JsonElement AssertPhase(string phase, string terminalKind, int exitCode)
        {
            var phaseRecords = records.Where(record => record.TryGetProperty("phase", out var value) &&
                value.GetString() == phase).ToArray();
            var start = phaseRecords.First();
            Assert.Equal("phase-start", start.GetProperty("kind").GetString());
            Assert.Equal(JsonValueKind.Object, start.GetProperty("identity").ValueKind);
            Assert.Single(phaseRecords, record => record.TryGetProperty("identity", out _));
            var outputs = phaseRecords[1..^1];
            Assert.True(outputs.Length >= 3, $"Expected multiple chunks from both streams for {phase}.");
            Assert.All(outputs, record =>
            {
                Assert.Equal("output", record.GetProperty("kind").GetString());
                Assert.Equal(new[] { "kind", "output", "phase", "seq" },
                    record.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
            });
            string ReadOutput(string stream) => string.Concat(outputs.Select(record => record.GetProperty("output"))
                .Where(chunk => chunk.GetProperty("stream").GetString() == stream)
                .Select(chunk => chunk.GetProperty("text").GetString()));
            Assert.Equal(phase + "-stdout-" + new string('x', 5000), ReadOutput("stdout"));
            Assert.Equal(phase + "-stderr", ReadOutput("stderr"));
            var terminal = phaseRecords.Last();
            Assert.Equal(terminalKind, terminal.GetProperty("kind").GetString());
            Assert.Equal(exitCode, terminal.GetProperty("ExitCode").GetInt32());
            Assert.True(terminal.GetProperty("elapsedMs").GetDouble() >= 0);
            Assert.Equal(outputs[^1].GetProperty("seq").GetInt32(), terminal.GetProperty("lastOutputSeq").GetInt32());
            Assert.False(terminal.TryGetProperty("lastOutput", out _));
            Assert.False(terminal.TryGetProperty("output", out _));
            return terminal;
        }
    }

    private sealed class NestedDiagnosticsResultsDirectory : IDisposable
    {
        internal string Path { get; } = SharedTestSupport.CreateTempDirectory();

        public void Dispose() => SharedTestSupport.RemoveTempDirectory(Path);
    }

    [Xunit.Fact]
    public void NestedDiagnostics_ReusedOwnerPid_RejectsMismatchedStartTime()
    {
        using var sandbox = ScriptSandbox.Create("success");
        File.WriteAllText(Path.Combine(sandbox.ResultsRoot, ".mtp-run-ownership.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 1, machineName = Environment.MachineName, ownerProcessId = Environment.ProcessId,
            ownerProcessStartedAt = DateTimeOffset.UnixEpoch, runLabel = "stale"
        }));
        Assert.Throws<InvalidOperationException>(() =>
            new MtpManagedProjectDiagnostics(sandbox.ResultsRoot, "project.csproj", "SelectedTests"));
        Assert.False(Directory.Exists(Path.Combine(sandbox.ResultsRoot, "nested-managed-projects")));
    }

    [Xunit.Fact]
    public void NestedDiagnostics_UnavailableOwner_RejectsWithoutReplacement()
    {
        using var sandbox = ScriptSandbox.Create("success");
        var sidecar = Path.Combine(sandbox.ResultsRoot, ".mtp-run-ownership.json");
        var original = JsonSerializer.Serialize(new
        {
            schemaVersion = 1, machineName = Environment.MachineName, ownerProcessId = Environment.ProcessId,
            ownerProcessStartedAt = DateTimeOffset.UnixEpoch, runLabel = "unavailable-owner"
        });
        File.WriteAllText(sidecar, original);
        var unavailable = new ArgumentException("The recorded owner is not running.");
        var requestedOwner = 0;
        var failure = Assert.Throws<InvalidOperationException>(() =>
            new MtpManagedProjectDiagnostics(sandbox.ResultsRoot, "project.csproj", "SelectedTests",
                resolveOwner: ownerId =>
                {
                    requestedOwner = ownerId;
                    throw unavailable;
                }));
        Assert.Equal(Environment.ProcessId, requestedOwner);
        Assert.Equal("Managed-project diagnostics require a live matching MTP run owner.", failure.Message);
        Assert.Same(unavailable, failure.InnerException);
        Assert.Equal(original, File.ReadAllText(sidecar));
        Assert.False(Directory.Exists(Path.Combine(sandbox.ResultsRoot, "nested-managed-projects")));
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public void NestedDiagnostics_OldHostWithoutPublisher_RetainsProcessOwnedCustody(bool priorRunCustody)
    {
        using var sandbox = ScriptSandbox.Create("success");
        var directory = Path.Combine(sandbox.ResultsRoot, "old-host");
        Directory.CreateDirectory(directory);
        var sidecar = Path.Combine(directory, ".mtp-run-ownership.json");
        Assert.False(File.Exists(sidecar)); // No runner or telemetry publisher prepares this child.
        var original = JsonSerializer.Serialize(new
        {
            schemaVersion = 1, machineName = Environment.MachineName, ownerProcessId = Environment.ProcessId,
            ownerProcessStartedAt = DateTimeOffset.UnixEpoch, runLabel = "prior-run"
        });
        if (priorRunCustody) File.WriteAllText(sidecar, original);
        var assembly = typeof(MtpTestRunnerScriptTests).Assembly.Location;
        // MainModule can be unavailable immediately after spawn. Pin the executable we
        // launch and compare it with the image validated and published by the child.
        var childImage = Path.GetFullPath(ResolveDotnetHostPath());
        Assert.True(File.Exists(childImage));
        var start = new ProcessStartInfo(childImage)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        string[] allowedNames = ["COMSPEC", "DOTNET_ROOT", "DOTNET_ROOT_X64", "PATH", "PATHEXT",
            "PROGRAMDATA", "PROGRAMFILES", "PROGRAMFILES(X86)", "SYSTEMDRIVE", "SYSTEMROOT", "WINDIR"];
        var allowed = start.Environment.Where(item => allowedNames.Contains(item.Key, StringComparer.OrdinalIgnoreCase)).ToArray();
        start.Environment.Clear();
        foreach (var item in allowed) start.Environment[item.Key] = item.Value;
        foreach (var name in new[] { "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP" })
        {
            var path = Path.Combine(sandbox.Root, name);
            Directory.CreateDirectory(path);
            start.Environment[name] = path;
        }
        DotnetChildProfileEnvironment.Apply(start.Environment);
        start.Environment["MCG_ORCHESTRATOR_REPOSITORY_ROOT"] = RepositoryRoot();
        foreach (var argument in new[] { assembly, "--no-ansi", "--progress", "off",
            "--filter-class", nameof(MtpTestRunnerScriptTests), "--filter-method",
            $"{nameof(MtpTestRunnerScriptTests)}.{nameof(NestedDiagnostics_CurrentManagedRun_ProvidesCustody)}",
            "--minimum-expected-tests", "1", "--results-directory", directory,
            "--report-trx", "--report-trx-filename", "custody-compat.trx" })
            start.ArgumentList.Add(argument);
        var childId = 0;
        DateTime childStart = default;
        var result = Run(start, observeStarted: child =>
        {
            childId = child.Id;
            childStart = child.StartTime.ToUniversalTime();
        });
        Assert.True(result.ExitCode == 0,
            $"Managed custody probe exited {result.ExitCode}. stdout: {result.Stdout} stderr: {result.Stderr}");
        var trx = XDocument.Load(Path.Combine(directory, "custody-compat.trx"));
        var counters = Assert.Single(trx.Descendants().Where(element => element.Name.LocalName == "Counters"));
        Assert.Equal("1", counters.Attribute("total")?.Value);
        Assert.Equal("1", counters.Attribute("passed")?.Value);
        // A current process claims only its fresh row; it neither adopts nor replaces runner custody.
        if (priorRunCustody) Assert.Equal(original, File.ReadAllText(sidecar));
        else Assert.False(File.Exists(sidecar));
        var phases = Directory.GetFiles(Path.Combine(directory, "nested-managed-projects"), "phases.jsonl", SearchOption.AllDirectories);
        var phaseFile = Assert.Single(phases);
        var rowDirectory = Path.GetDirectoryName(phaseFile)!;
        using var receipt = JsonDocument.Parse(File.ReadAllText(Path.Combine(rowDirectory, ".mtp-run-ownership.json")));
        var ownership = receipt.RootElement;
        Assert.Equal("managed-test-process", ownership.GetProperty("runLabel").GetString());
        Assert.Equal(childId, ownership.GetProperty("ownerProcessId").GetInt32());
        Assert.NotEqual(Environment.ProcessId, childId);
        Assert.Equal(childStart, ownership.GetProperty("ownerProcessStartedAt").GetDateTimeOffset().UtcDateTime);
        Assert.Equal(childImage, ownership.GetProperty("ownerProcessImage").GetString());
        Assert.Equal(directory, ownership.GetProperty("resultsDirectory").GetString());
        Assert.Equal(rowDirectory, ownership.GetProperty("diagnosticsDirectory").GetString());
        Assert.Equal(assembly, ownership.GetProperty("managedAssembly").GetString());
        var records = File.ReadAllLines(phaseFile);
        using var final = JsonDocument.Parse(records[^1]);
        Assert.Equal("passed", final.RootElement.GetProperty("outcome").GetString());
        Assert.Contains("NESTED_MANAGED_PROJECT project-exit", result.Stdout, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void NestedDiagnostics_CurrentManagedRun_ProvidesCustody()
    {
        var directory = MtpManagedProjectDiagnostics.ResolveResultsDirectory(Environment.GetCommandLineArgs());
        using var diagnostics = MtpManagedProjectDiagnostics.ForCurrentManagedRun("custody-probe.csproj", "SelectedTests");
        using var receipt = JsonDocument.Parse(File.ReadAllText(Path.Combine(diagnostics.DirectoryPath, ".mtp-run-ownership.json")));
        Assert.Equal(Environment.ProcessId, receipt.RootElement.GetProperty("ownerProcessId").GetInt32());
        Assert.Equal(directory, receipt.RootElement.GetProperty("resultsDirectory").GetString());
        Assert.True(File.Exists(Path.Combine(diagnostics.DirectoryPath, "phases.jsonl")));
        diagnostics.Complete();
    }

    [Xunit.Fact]
    public void NestedDiagnostics_MissingCustodyForForeignDirectory_RejectsPublication()
    {
        using var sandbox = ScriptSandbox.Create("success");
        Assert.Throws<InvalidOperationException>(() =>
            new MtpManagedProjectDiagnostics(sandbox.ResultsRoot, "project.csproj", "SelectedTests"));
        Assert.False(File.Exists(Path.Combine(sandbox.ResultsRoot, ".mtp-run-ownership.json")));
        Assert.False(Directory.Exists(Path.Combine(sandbox.ResultsRoot, "nested-managed-projects")));
    }

    [Xunit.Fact]
    public void NestedDiagnostics_MalformedCustody_RejectsWithoutReplacement()
    {
        using var sandbox = ScriptSandbox.Create("success");
        var path = Path.Combine(sandbox.ResultsRoot, ".mtp-run-ownership.json");
        File.WriteAllText(path, "{malformed");
        Assert.ThrowsAny<JsonException>(() =>
            new MtpManagedProjectDiagnostics(sandbox.ResultsRoot, "project.csproj", "SelectedTests"));
        Assert.Equal("{malformed", File.ReadAllText(path));
        Assert.False(Directory.Exists(Path.Combine(sandbox.ResultsRoot, "nested-managed-projects")));
    }

    [Xunit.Fact]
    public void NestedDiagnostics_LiveForeignOwner_RejectsWithoutReplacement()
    {
        using var sandbox = ScriptSandbox.Create("success");
        var sidecar = Path.Combine(sandbox.ResultsRoot, ".mtp-run-ownership.json");
        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", "[void][Console]::In.ReadLine()" })
            start.ArgumentList.Add(argument);
        var checkedOwner = false;
        var result = Run(start, observeStarted: child =>
        {
            try
            {
                var original = JsonSerializer.Serialize(new
                {
                    schemaVersion = 1, machineName = Environment.MachineName, ownerProcessId = child.Id,
                    ownerProcessStartedAt = child.StartTime.ToUniversalTime().ToString("o"), runLabel = "foreign"
                });
                File.WriteAllText(sidecar, original);
                Assert.False(child.HasExited); // The owner is live with the correct start time, but is not our owner.
                Assert.Throws<InvalidOperationException>(() =>
                    new MtpManagedProjectDiagnostics(sandbox.ResultsRoot, "project.csproj", "SelectedTests"));
                Assert.Equal(original, File.ReadAllText(sidecar));
                Assert.False(Directory.Exists(Path.Combine(sandbox.ResultsRoot, "nested-managed-projects")));
                checkedOwner = true;
            }
            finally { child.StandardInput.Close(); }
        });
        Assert.Equal(0, result.ExitCode);
        Assert.True(checkedOwner);
    }

    [Xunit.Fact(DisplayName = "MTP_local_partitions_preserve_CLI_help_and_dashboard_rendering_coverage")]
    public void MtpLocalPartitionsPreserveCliHelpAndDashboardRenderingCoverage()
    {
        var root = RepositoryRoot();
        var module = Path.Combine(root, "scripts", "MtpTestRunner.psm1");
        var manifest = Path.Combine(root, "config", "acceptance-manifest.json");
        var command = $"Import-Module '{module.Replace("'", "''")}' -Force; " +
            $"$manifest = Read-MtpTestManifest '{manifest.Replace("'", "''")}'; $partitions = @(Get-MtpLocalPartitions $manifest); " +
            "$result = [ordered]@{ filters = @($partitions.Filters); names = @($partitions.Name) }; " +
            "$result | ConvertTo-Json -Compress";

        var result = RunPowerShellCommand(root, command);

        Xunit.Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        using var document = JsonDocument.Parse(result.Stdout.Trim());
        var partitionFilters = document.RootElement.GetProperty("filters").EnumerateArray()
            .Select(item => item.GetString()!).ToArray();
        var cliHelp = new ManagedTestDescriptor("", "", typeof(CliHelpTests).FullName!, "", []);
        Xunit.Assert.Single(partitionFilters, filter => ManagedFilterExpressionEvaluator.Evaluate(filter, cliHelp));
        var partitionNames = document.RootElement.GetProperty("names").EnumerateArray().Select(item => item.GetString()).ToArray();
        Xunit.Assert.DoesNotContain("Dashboard", partitionNames);
    }

    [Xunit.Fact]
    public void LocalPartitions_ConstraintPredicatesTranslateToManagedArguments()
    {
        var root = RepositoryRoot();
        var module = Path.Combine(root, "scripts", "MtpTestRunner.psm1").Replace("'", "''", StringComparison.Ordinal);
        var manifest = Path.Combine(root, "config", "acceptance-manifest.json");
        using var manifestDocument = JsonDocument.Parse(File.ReadAllText(manifest));
        var partitions = manifestDocument.RootElement.GetProperty("engine").GetProperty("localTestPartitions");
        var residual = FindLocalResidualPartition(partitions);
        var residualName = residual.GetProperty("name").GetString();
        var command = $"$ErrorActionPreference = 'Stop'; Import-Module '{module}' -Force; " +
            $"$partitions = @(Get-MtpLocalPartitions (Read-MtpTestManifest '{manifest.Replace("'", "''", StringComparison.Ordinal)}')); " +
            "$result = foreach ($partition in $partitions) { " +
            "foreach ($filter in $partition.Filters) { " +
            "@{ Name = $partition.Name; Args = @(ConvertTo-MtpFilterArguments $filter) } } }; " +
            "ConvertTo-Json -InputObject @($result) -Compress";
        var result = RunPowerShellCommand(root, command);
        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        using var document = JsonDocument.Parse(result.Stdout.Trim());
        var lanes = document.RootElement.EnumerateArray().ToArray();
        Assert.Contains(lanes, lane => lane.GetProperty("Name").GetString() == "WorkerDispatch" &&
            lane.GetProperty("Args").EnumerateArray().Select(item => item.GetString())
                .SequenceEqual(["--filter-trait", "Isolation=EnvMutation", "--filter-not-trait", "Category=HostIntegration"]));
        Assert.Contains(lanes, lane => lane.GetProperty("Name").GetString() == residualName &&
            lane.GetProperty("Args").EnumerateArray().Chunk(2).Any(pair =>
                pair[0].GetString() == "--filter-not-trait" && pair[1].GetString() == "Isolation=EnvMutation"));
    }

    [Xunit.Fact]
    public void LocalPartitions_MetadataOnly_ListsDeclarationsWithoutSourceAccess()
    {
        var root = RepositoryRoot();
        var module = Path.Combine(root, "scripts", "MtpTestRunner.psm1").Replace("'", "''", StringComparison.Ordinal);
        var command = $$"""
            $ErrorActionPreference = 'Stop'; Import-Module '{{module}}' -Force
            $manifest = @{
                engine = @{
                    infrastructureTestLanes = @(
                        @{ name = 'First owner'; ownedCollections = @('First') },
                        @{ name = 'Second owner'; ownedCollections = @('Second') },
                        @{ name = 'Literal'; filter = 'FullyQualifiedName=LiteralTests' }
                    )
                    localTestPartitions = @(@{ name = 'Fixture'; description = 'fixture';
                        laneNames = @('First owner', 'Second owner', 'Literal');
                        additionalFilters = @('FullyQualifiedName=CompatibilityTests') })
                }
            } | ConvertTo-Json -Depth 6 | ConvertFrom-Json
            # No source roots exist: metadata must remain available without resolving test classes.
            $partition = @(Get-MtpLocalPartitions $manifest -RepositoryRoot '' -MetadataOnly)[0]
            ConvertTo-Json -InputObject $partition -Depth 6 -Compress
            """;

        var result = RunPowerShellCommand(root, command);

        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        using var document = JsonDocument.Parse(result.Stdout.Trim());
        var partition = document.RootElement;
        Assert.Equal("Fixture", partition.GetProperty("Name").GetString());
        Assert.Equal(JsonValueKind.Null, partition.GetProperty("Filters").ValueKind);
        var lanes = partition.GetProperty("Lanes").EnumerateArray().ToArray();
        Assert.Equal(new[] { "First owner", "Second owner", "Literal" },
            lanes.Select(lane => lane.GetProperty("name").GetString()));
        Assert.Equal("First", Assert.Single(lanes[0].GetProperty("ownedCollections").EnumerateArray()).GetString());
        Assert.Equal("Second", Assert.Single(lanes[1].GetProperty("ownedCollections").EnumerateArray()).GetString());
        Assert.False(lanes[0].TryGetProperty("filter", out _));
        Assert.False(lanes[1].TryGetProperty("filter", out _));
        Assert.Equal("FullyQualifiedName=LiteralTests", lanes[2].GetProperty("filter").GetString());
        Assert.Equal("FullyQualifiedName=CompatibilityTests",
            Assert.Single(partition.GetProperty("AdditionalFilters").EnumerateArray()).GetString());
    }

    [Xunit.Fact]
    public void LocalPartitions_FilterlessOwner_ResolvesMembersOrReportsManifestError()
    {
        var root = SharedTestSupport.CreateTempDirectory();
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(root, "tests"));
            File.WriteAllText(Path.Combine(source.FullName, "PresentTests.cs"), """"
                namespace Synthetic;
                [Xunit.Collection("Owned")]
                public class PresentTests { [Xunit.Fact] public void Executes() { } }
                // [Xunit.Collection("Owned")] public class CommentDecoy { }
                /* [Xunit.Collection("Owned")] public class BlockDecoy { } */
                public class Fixture {
                    private const string Source = """
                        [Xunit.Collection("Owned")] public class StringDecoy { }
                        """;
                }
                """");
            foreach (var excluded in new[] { "bin", "obj" })
            {
                var generated = Directory.CreateDirectory(Path.Combine(source.FullName, excluded));
                File.WriteAllText(Path.Combine(generated.FullName, "GeneratedTests.cs"),
                    "[Xunit.Collection(\"Owned\")] public class GeneratedTests { [Xunit.Fact] public void Executes() { } }");
            }
            var module = Path.Combine(RepositoryRoot(), "scripts", "MtpTestRunner.psm1").Replace("'", "''", StringComparison.Ordinal);
            var command = $$"""
                $ErrorActionPreference = 'Stop'; Import-Module '{{module}}' -Force
                $results = @(foreach ($case in @('present', 'empty', 'invalid', 'missing-roots')) {
                    $lane = @{ name = 'Fixture owner'; ownedCollections = @('Owned') }
                    if ($case -eq 'empty') { $lane.ownedCollections = @('Absent') }
                    if ($case -eq 'invalid') { $lane.Remove('ownedCollections') }
                    $engine = @{ infrastructureTestLanes = @($lane); laneTestSourceRoots = @('tests');
                        localTestPartitions = @(@{ name = 'Fixture'; description = 'fixture'; laneNames = @('Fixture owner') }) }
                    if ($case -eq 'missing-roots') { $engine.Remove('laneTestSourceRoots') }
                    $manifest = @{ engine = $engine } | ConvertTo-Json -Depth 6 | ConvertFrom-Json
                    try {
                        $partition = @(Get-MtpLocalPartitions $manifest -RepositoryRoot '{{root.Replace("'", "''")}}')[0]
                        @{ name = $case; filters = @($partition.Filters); error = '' }
                    } catch { @{ name = $case; filters = @(); error = $_.Exception.Message } }
                })
                ConvertTo-Json -InputObject $results -Depth 5 -Compress
                """;
            var result = RunPowerShellCommand(root, command);
            Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
            using var document = JsonDocument.Parse(result.Stdout.Trim());
            var present = Assert.Single(document.RootElement.EnumerateArray(), item => item.GetProperty("name").GetString() == "present");
            Assert.Equal("", present.GetProperty("error").GetString());
            Assert.Equal("FullyQualifiedName=Synthetic.PresentTests", Assert.Single(present.GetProperty("filters").EnumerateArray()).GetString());
            foreach (var failure in document.RootElement.EnumerateArray().Where(item => item.GetProperty("name").GetString() != "present"))
            {
                Assert.Empty(failure.GetProperty("filters").EnumerateArray());
                Assert.Contains(failure.GetProperty("name").GetString() == "missing-roots" ? "laneTestSourceRoots" : "Fixture owner",
                    failure.GetProperty("error").GetString()!, StringComparison.Ordinal);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Xunit.Theory]
    [Xunit.InlineData("no-trx", 7, "COMPLETED WITH MISSING TRX", "exited 7 without producing TRX", "completed-with-missing-trx")]
    [Xunit.InlineData("zero", 27, "ZERO TESTS", "filter matched no tests", "failed")]
    [Xunit.InlineData("failed", 3, "TEST FAILURES", "TRX:", "failed")]
    public void MtpPartitionRunnerSelectsDistinctFailureDiagnosis(
        string behavior,
        int expectedExitCode,
        string expectedDiagnosis,
        string expectedDetail,
        string expectedOutcome)
    {
        using var sandbox = ScriptSandbox.Create(behavior);

        var result = sandbox.RunPartition("GoalWorktree");

        Assert.True(result.ExitCode == expectedExitCode, result.Stdout + result.Stderr);
        Assert.Contains(expectedDiagnosis, result.Stdout, StringComparison.Ordinal);
        Assert.Contains(expectedDetail, result.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("NO TRX", result.Stdout, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Retained diagnostic directory:", result.Stdout, StringComparison.Ordinal);
        var terminal = TerminalSummary(result);
        Assert.Equal(expectedOutcome, terminal.GetProperty("outcome").GetString());
        Assert.True(terminal.GetProperty("artifactsRetained").GetBoolean());
        Assert.True(terminal.GetProperty("exitConfirmed").GetBoolean());
        // A failing summary must still separate what coverage was requested from what actually ran;
        // otherwise a zero-test or failed partition reports neither, and the distinction only exists
        // on green runs where it is least needed.
        var requestedFilters = terminal.GetProperty("requestedFilters").EnumerateArray()
            .Select(filter => filter.GetString())
            .ToArray();
        Assert.Equal(["FullyQualifiedName~GoalWorktreeTests"], requestedFilters);
        var executedTestNames = terminal.GetProperty("executedTestNames").EnumerateArray()
            .Select(name => name.GetString())
            .ToArray();
        if (behavior == "failed")
        {
            Assert.Equal(["stub failure"], executedTestNames);
        }
        else
        {
            Assert.Empty(executedTestNames);
        }
    }

    [Xunit.Fact]
    public void MtpTimeoutTerminatesOwnedTreeAndPrintsTypedReceipt()
    {
        using var sandbox = ScriptSandbox.Create("hang");

        var result = sandbox.RunPartitionWithTimeoutSignal("GoalWorktree", skipGrace: true);

        Assert.True(result.ExitCode == 29, result.Stdout + result.Stderr);
        Assert.Contains("TEST HOST TIMEOUT - owned PID", result.Stdout, StringComparison.Ordinal);
        Assert.True(File.Exists(sandbox.ReadyPath), result.Stdout + result.Stderr);
        var terminal = TerminalSummary(result);
        Assert.Equal("timed-out", terminal.GetProperty("outcome").GetString());
        Assert.Equal(29, terminal.GetProperty("exitCode").GetInt32());
        Assert.True(terminal.GetProperty("ownedProcessId").GetInt32() > 0);
        Assert.True(terminal.GetProperty("exitConfirmed").GetBoolean());
        Assert.True(terminal.GetProperty("artifactsRetained").GetBoolean());
        Assert.Empty(terminal.GetProperty("trxPaths").EnumerateArray());
        Assert.Single(terminal.GetProperty("expectedTrxPaths").EnumerateArray());
        var runnerLog = Assert.Single(terminal.GetProperty("runnerLogPaths").EnumerateArray()).GetString();
        Assert.NotNull(runnerLog);
        Assert.True(File.Exists(runnerLog), runnerLog);
        Assert.Contains("hang descendant ready", File.ReadAllText(runnerLog!), StringComparison.Ordinal);
        using var lockProbe = new FileStream(sandbox.LockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Xunit.Fact]
    public void MtpTimeoutRetainsOwnershipAfterRootExitsDuringGrace()
    {
        using var sandbox = ScriptSandbox.Create("root-exits-descendant-locks");

        var result = sandbox.RunPartitionWithTimeoutSignal("GoalWorktree", skipGrace: false, releaseAfterTimeout: true);

        Assert.True(result.ExitCode == 29, result.Stdout + result.Stderr);
        Assert.True(File.Exists(sandbox.ReadyPath), result.Stdout + result.Stderr);
        Assert.True(File.Exists(sandbox.ReleasePath), result.Stdout + result.Stderr);
        Assert.Contains("root released after wrapper timeout", result.Stdout, StringComparison.Ordinal);
        var terminal = TerminalSummary(result);
        Assert.Equal("timed-out", terminal.GetProperty("outcome").GetString());
        Assert.True(terminal.GetProperty("exitConfirmed").GetBoolean());
        using var lockProbe = new FileStream(sandbox.LockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Xunit.Fact]
    public void MtpTimedOutUnconfirmedResultCarriesCleanupDiagnostic()
    {
        var module = Path.Combine(RepositoryRoot(), "scripts", "MtpTestRunner.psm1");
        var command = $"Import-Module '{module.Replace("'", "''")}' -Force; " +
            "$result = New-MtpTerminalResult -Outcome timed-out -ExitCode 29 -ExitConfirmed $false; " +
            "Write-MtpTerminalSummary -Result $result";

        var result = RunPowerShellCommand(RepositoryRoot(), command);

        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        var terminal = TerminalSummary(result);
        var diagnostic = Assert.Single(terminal.GetProperty("diagnostics").EnumerateArray()).GetString();
        Assert.Contains("CLEANUP FAILURE", diagnostic, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void MtpPublicWrappersPrintTerminalSummaryForUnknownPartition()
    {
        using var sandbox = ScriptSandbox.Create("success");

        var partitionResult = sandbox.RunPartition("Typo");
        var summaryResult = sandbox.RunSummary(partition: "Typo");

        Assert.Equal(21, partitionResult.ExitCode);
        Assert.Equal(21, summaryResult.ExitCode);
        Assert.Equal("failed", TerminalSummary(partitionResult).GetProperty("outcome").GetString());
        Assert.Equal("failed", TerminalSummary(summaryResult).GetProperty("outcome").GetString());
    }

    [Xunit.Fact]
    public void MtpSummaryPrintsTerminalSummaryForFilterPartitionConflict()
    {
        using var sandbox = ScriptSandbox.Create("success");

        var result = sandbox.RunSummary(partition: "GoalWorktree", filter: "DisplayName~conflict");

        Assert.Equal(21, result.ExitCode);
        Assert.Contains("FILTER FAILURE", result.Stdout, StringComparison.Ordinal);
        Assert.Equal("failed", TerminalSummary(result).GetProperty("outcome").GetString());
    }

    [Xunit.Fact]
    public void MtpPublicWrappersPrintTerminalSummaryForManifestFailure()
    {
        using var sandbox = ScriptSandbox.Create("success");
        sandbox.DeleteManifest();

        var partitionResult = sandbox.RunPartition("GoalWorktree");
        var summaryResult = sandbox.RunSummary(partition: "GoalWorktree");

        Assert.Equal(20, partitionResult.ExitCode);
        Assert.Equal(20, summaryResult.ExitCode);
        Assert.Equal("failed", TerminalSummary(partitionResult).GetProperty("outcome").GetString());
        Assert.Equal("failed", TerminalSummary(summaryResult).GetProperty("outcome").GetString());
    }

    [Xunit.Fact]
    public void MtpCmdRunnerPreservesMetacharactersAndPercentExpansionsInPathsAsArgumentData()
    {
        using var sandbox = ScriptSandbox.Create("success", rootNamePrefix: "meta%SystemRoot%&chars");

        var metacharacterResultsRoot = Path.Combine(
            sandbox.ResultsRoot,
            "%CD%&");
        var result = sandbox.RunPartition("GoalWorktree", resultsRoot: metacharacterResultsRoot);

        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        Assert.True(File.Exists(sandbox.ArgumentLog), result.Stdout + result.Stderr);
        Assert.Contains(File.ReadAllLines(sandbox.ArgumentLog), argument =>
            argument.Contains("%CD%&", StringComparison.Ordinal));
        Assert.Equal("completed", TerminalSummary(result).GetProperty("outcome").GetString());
    }

    [Xunit.Fact]
    public void MtpExitConfirmationWaitsForRedirectedOutputDrain()
    {
        using var sandbox = ScriptSandbox.Create("late-output");

        var result = sandbox.RunPartition("GoalWorktree");

        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        Assert.Contains("late descendant output", result.Stdout, StringComparison.Ordinal);
        Assert.True(TerminalSummary(result).GetProperty("exitConfirmed").GetBoolean());
    }

    [Xunit.Fact]
    public void CrossWorktreeInvocationResolvesTargetAndManifestFromCurrentWorktree()
    {
        WithLinkedWorktree((sandbox, linkedRoot) =>
        {
            var linkedMarker = Path.Combine(sandbox.Root, "linked-build.txt");
            var dotnet = sandbox.CreateBuildStub(exitCode: 1, linkedMarker);
            var linkedResult = sandbox.RunSummary(noBuild: false, dotnetPath: dotnet,
                workingDirectory: Path.Combine(linkedRoot, "tests"), target: RelativeWorktreeTarget);
            var linkedBuild = AssertWorktreeBuild(linkedResult, linkedMarker, Path.Combine(linkedRoot, LinkedWorktreeProject));
            Assert.DoesNotContain(sandbox.Root, linkedBuild, StringComparison.OrdinalIgnoreCase);

            var scriptMarker = Path.Combine(sandbox.Root, "script-build.txt");
            dotnet = sandbox.CreateBuildStub(exitCode: 1, scriptMarker);
            var scriptResult = sandbox.RunSummary(noBuild: false, dotnetPath: dotnet,
                workingDirectory: Path.Combine(sandbox.Root, "tests"), target: RelativeWorktreeTarget);
            var scriptBuild = AssertWorktreeBuild(scriptResult, scriptMarker, Path.Combine(sandbox.Root, SandboxProject));
            Assert.DoesNotContain(linkedRoot, scriptBuild, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Xunit.Fact]
    public void CrossWorktreeInvocationResolvesDefaultSolutionTargetFromCurrentWorktree()
    {
        WithLinkedWorktree((sandbox, linkedRoot) =>
        {
            var marker = Path.Combine(sandbox.Root, "default-build.txt");
            var dotnet = sandbox.CreateBuildStub(exitCode: 1, marker);
            var result = sandbox.RunSummary(noBuild: false, dotnetPath: dotnet,
                workingDirectory: linkedRoot, target: null);

            AssertWorktreeBuild(result, marker, Path.Combine(linkedRoot, LinkedWorktreeProject));
        });
    }

    [Xunit.Fact]
    public void CrossWorktreeInvocationWithoutManifestFailsBeforeBuildWithBothRoots()
    {
        WithLinkedWorktree((sandbox, linkedRoot) =>
        {
            var manifest = Path.Combine(linkedRoot, "config", "acceptance-manifest.json");
            File.Delete(manifest);
            var marker = Path.Combine(sandbox.Root, "unexpected-build.txt");
            var dotnet = sandbox.CreateBuildStub(exitCode: 1, marker);
            var result = sandbox.RunSummary(noBuild: false, dotnetPath: dotnet,
                workingDirectory: linkedRoot, target: RelativeWorktreeTarget);

            AssertCrossWorktreeTargetFailure(result, sandbox.Root, linkedRoot, marker, manifest);
        });
    }

    [Xunit.Fact]
    public void CrossWorktreeInvocationWithMissingRelativeTargetFailsBeforeBuildWithBothRoots()
    {
        WithLinkedWorktree((sandbox, linkedRoot) =>
        {
            var target = Path.Combine(linkedRoot, RelativeWorktreeTarget);
            File.Delete(target);
            var marker = Path.Combine(sandbox.Root, "unexpected-build.txt");
            var dotnet = sandbox.CreateBuildStub(exitCode: 1, marker);
            var result = sandbox.RunSummary(noBuild: false, dotnetPath: dotnet,
                workingDirectory: linkedRoot, target: RelativeWorktreeTarget);

            AssertCrossWorktreeTargetFailure(result, sandbox.Root, linkedRoot, marker, target);
        });
    }

    private static string AssertWorktreeBuild(ProcessResult result, string marker, string projectPath)
    {
        Assert.True(result.ExitCode == 23, result.Stdout + result.Stderr);
        var buildLine = Assert.Single(result.Stdout.Split('\n'), line => line.StartsWith("Building test target: ", StringComparison.Ordinal));
        Assert.StartsWith($"Building test target: {Path.GetFullPath(projectPath)} (", buildLine, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(marker), result.Stdout + result.Stderr);
        return buildLine;
    }

    private static void AssertCrossWorktreeTargetFailure(ProcessResult result, string scriptRoot, string linkedRoot, string marker, string missingPath)
    {
        Assert.True(result.ExitCode == 25, result.Stdout + result.Stderr);
        var failure = Assert.Single(result.Stdout.Split('\n'), line => line.StartsWith("TARGET FAILURE - ", StringComparison.Ordinal));
        Assert.Contains($"script root '{scriptRoot}'", failure, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"current worktree root '{linkedRoot}'", failure, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(missingPath, failure, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Building test target:", result.Stdout + result.Stderr, StringComparison.Ordinal);
        Assert.False(File.Exists(marker), result.Stdout + result.Stderr);
    }

    private static void WithLinkedWorktree(Action<ScriptSandbox, string> verify)
    {
        var parent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Temp", $"mtp-worktrees-{Guid.NewGuid():N}");
        try
        {
            using var sandbox = ScriptSandbox.Create("success", rootNamePrefix: "wta", checkoutParent: parent);
            var linkedRoot = Path.Combine(parent, "wtb");
            RunWorktreeFixtureGit(sandbox.Root, "init", "--template=");
            RunWorktreeFixtureGit(sandbox.Root, "-c", "user.name=fixture", "-c", "user.email=fixture@example.invalid",
                "-c", "commit.gpgsign=false", "commit", "--allow-empty", "-m", "Worktree fixture");
            RunWorktreeFixtureGit(sandbox.Root, "worktree", "add", "--detach", linkedRoot, "HEAD");
            Assert.True(File.Exists(Path.Combine(linkedRoot, ".git")), $"Missing linked worktree at '{linkedRoot}'.");

            var scriptProject = Path.Combine(sandbox.Root, SandboxProject);
            var linkedProject = Path.Combine(linkedRoot, LinkedWorktreeProject);
            Directory.CreateDirectory(Path.GetDirectoryName(linkedProject)!);
            File.Copy(scriptProject, linkedProject);
            File.WriteAllText(Path.Combine(sandbox.Root, RelativeWorktreeTarget), SandboxProject.Replace('/', '\\'));
            File.WriteAllText(Path.Combine(linkedRoot, RelativeWorktreeTarget), LinkedWorktreeProject.Replace('/', '\\'));
            File.Copy(Path.Combine(linkedRoot, RelativeWorktreeTarget), Path.Combine(linkedRoot, "Mcg.AgentOrchestrator.sln"));

            var config = Path.Combine(linkedRoot, "config");
            Directory.CreateDirectory(config);
            var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(sandbox.Root, "config", "acceptance-manifest.json")))!;
            var engine = manifest["engine"]!;
            engine["mtpInvocations"]![0]!["project"] = LinkedWorktreeProject;
            engine["infrastructureTestLanes"] = JsonNode.Parse("""[{"name":"Goal lane","ownedCollections":["Linked fixture"]}]""");
            engine["laneTestSourceRoots"] = new JsonArray("tests/Fixture.B.Tests");
            File.WriteAllText(Path.Combine(config, "acceptance-manifest.json"), manifest.ToJsonString());
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(linkedProject)!, "LinkedFixtureTests.cs"), """
                [Xunit.Collection("Linked fixture")]
                public sealed class LinkedFixtureTests { }
                """);

            verify(sandbox, linkedRoot);
        }
        finally
        {
            ScriptSandboxCleanup.DeleteOrThrow([parent]);
        }
    }

    private static void RunWorktreeFixtureGit(string root, params string[] arguments)
    {
        using var realGit = InProcessGitFunnel.Observe(realOnly: true);
        var result = InfrastructureTestSupport.RunGitProbe(root,
            ["-c", $"core.hooksPath={Path.Combine(root, "no-hooks")}", .. arguments]);
        Assert.True(result.Succeeded, result.ToString());
    }

    [Xunit.Fact(DisplayName = "MTP_partition_build_failure_is_loud_and_never_launches_stale_runner")]
    public void MtpPartitionBuildFailureIsLoudAndNeverLaunchesStaleRunner()
    {
        using var sandbox = ScriptSandbox.Create("success");
        var buildMarker = Path.Combine(sandbox.Root, "build-started.txt");
        var fakeDotnet = sandbox.CreateBuildStub(exitCode: 9, buildMarker);

        var result = sandbox.RunPartition("GoalWorktree", noBuild: false, dotnetPath: fakeDotnet);

        Xunit.Assert.Equal(23, result.ExitCode);
        Xunit.Assert.Contains("compiler diagnostic from stub", result.Stdout, StringComparison.Ordinal);
        Xunit.Assert.Contains("BUILD FAILURE", result.Stdout, StringComparison.Ordinal);
        Xunit.Assert.Contains("managed MTP runner was not launched", result.Stdout, StringComparison.Ordinal);
        Xunit.Assert.True(File.Exists(buildMarker));
        Xunit.Assert.False(File.Exists(sandbox.ArgumentLog));
        Xunit.Assert.DoesNotContain("NO TRX", result.Stdout, StringComparison.OrdinalIgnoreCase);
    }

    [Xunit.Fact(DisplayName = "MTP_partition_build_stderr_does_not_override_a_successful_exit_code")]
    public void MtpPartitionBuildStderrDoesNotOverrideSuccessfulExitCode()
    {
        using var sandbox = ScriptSandbox.Create("success");
        var buildMarker = Path.Combine(sandbox.Root, "build-started.txt");
        var fakeDotnet = sandbox.CreateBuildStub(exitCode: 0, buildMarker, diagnosticToStderr: true);

        var result = sandbox.RunPartition("GoalWorktree", noBuild: false, dotnetPath: fakeDotnet);

        Xunit.Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        Xunit.Assert.Contains("compiler diagnostic from stub", result.Stdout, StringComparison.Ordinal);
        Xunit.Assert.Contains("Build succeeded.", result.Stdout, StringComparison.Ordinal);
        Xunit.Assert.Contains("stub stdout", result.Stdout, StringComparison.Ordinal);
        Xunit.Assert.DoesNotContain("BUILD FAILURE", result.Stdout, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void MtpBuildLaunchUsesNoWindowProcessStartThroughCmdShim()
    {
        using var sandbox = ScriptSandbox.Create("success");
        var buildMarker = Path.Combine(sandbox.Root, "build-started.txt");
        var launchLog = Path.Combine(sandbox.Root, "build-launch.txt");
        var fakeDotnet = sandbox.CreateBuildStub(
            exitCode: 0,
            buildMarker,
            diagnosticToStderr: true,
            launchLogPath: launchLog);

        var result = sandbox.RunPartition("GoalWorktree", noBuild: false, dotnetPath: fakeDotnet);

        Xunit.Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        Xunit.Assert.True(File.Exists(buildMarker), result.Stdout + result.Stderr);
        Xunit.Assert.True(File.Exists(launchLog), result.Stdout + result.Stderr);
        var launchLines = File.ReadAllLines(launchLog);
        Xunit.Assert.Contains(launchLines, line =>
            line.StartsWith("CMDCMDLINE=", StringComparison.OrdinalIgnoreCase) &&
            line.Contains("/d /s /c", StringComparison.OrdinalIgnoreCase));
        var arguments = launchLines
            .Where(line => line.StartsWith("ARG=", StringComparison.OrdinalIgnoreCase))
            .Select(line => line["ARG=".Length..])
            .ToArray();
        var project = Path.Combine(
            sandbox.Root,
            "tests",
            "Mcg.AgentOrchestrator.Infrastructure.Tests",
            "Mcg.AgentOrchestrator.Infrastructure.Tests.csproj");
        Xunit.Assert.Equal("build", arguments[0]);
        Xunit.Assert.Equal(project, arguments[1], ignoreCase: true);
        Xunit.Assert.Equal(["--configuration", "Debug", "--output"], arguments[2..5]);
        Xunit.Assert.StartsWith(sandbox.ResultsRoot, arguments[5], StringComparison.OrdinalIgnoreCase);
        Xunit.Assert.Contains(
            Path.Combine(".c", ".b-"),
            arguments[5],
            StringComparison.OrdinalIgnoreCase);
        Xunit.Assert.Equal(["--nologo", "--verbosity", "minimal", "-clp:ErrorsOnly;Summary", "-fl"], arguments[6..11]);
        Xunit.Assert.StartsWith("-flp:LogFile=", arguments[11], StringComparison.OrdinalIgnoreCase);
        Xunit.Assert.EndsWith(";Verbosity=Normal", arguments[11], StringComparison.Ordinal);
        Xunit.Assert.Equal("-nodeReuse:false", arguments[12]);
        Xunit.Assert.True(
            arguments.Any(argument => argument.Equals(
                $"-p:McgBuildReceiptProject={project}",
                StringComparison.OrdinalIgnoreCase)),
            string.Join(Environment.NewLine, arguments));
        Xunit.Assert.Contains("compiler diagnostic from stub", result.Stdout, StringComparison.Ordinal);
        Xunit.Assert.Contains("Build succeeded.", result.Stdout, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void MtpBuildLaunchPreservesPercentAndMetacharactersInPaths()
    {
        using var sandbox = ScriptSandbox.Create("success", rootNamePrefix: "build-meta%SystemRoot%&chars");
        var buildMarker = Path.Combine(sandbox.Root, "build-started.txt");
        var launchLog = Path.Combine(sandbox.Root, "meta-build-launch.txt");
        var fakeDotnet = sandbox.CreateBuildStub(exitCode: 0, buildMarker, launchLogPath: launchLog);

        var result = sandbox.RunPartition("GoalWorktree", noBuild: false, dotnetPath: fakeDotnet);

        Xunit.Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        Xunit.Assert.True(File.Exists(buildMarker), result.Stdout + result.Stderr);
        Xunit.Assert.Contains("Build succeeded.", result.Stdout, StringComparison.Ordinal);
        Xunit.Assert.Contains("build-meta%SystemRoot%&chars", result.Stdout, StringComparison.Ordinal);
        var arguments = File.ReadAllLines(launchLog)
            .Where(line => line.StartsWith("ARG=", StringComparison.OrdinalIgnoreCase))
            .Select(line => line["ARG=".Length..])
            .ToArray();
        Xunit.Assert.Contains(arguments, argument => argument.Equals(
            Path.Combine(
                sandbox.Root,
                "tests",
                "Mcg.AgentOrchestrator.Infrastructure.Tests",
                "Mcg.AgentOrchestrator.Infrastructure.Tests.csproj"),
            StringComparison.OrdinalIgnoreCase));
        Xunit.Assert.Contains(arguments, argument =>
            argument.StartsWith("-flp:LogFile=", StringComparison.OrdinalIgnoreCase) &&
            argument.EndsWith(";Verbosity=Normal", StringComparison.Ordinal));
    }

    [Xunit.Fact]
    public void MtpBuildStartInfoSuppressesWindowsForExeAndCmdTargets()
    {
        var module = Path.Combine(RepositoryRoot(), "scripts", "MtpTestRunner.psm1").Replace("'", "''", StringComparison.Ordinal);
        var command =
            $"Import-Module '{module}' -Force; " +
            "$module = Get-Module MtpTestRunner; " +
            "$result = & $module { " +
            "$exe = New-MtpProcessStartInfo -Executable 'C:\\tools\\dotnet.exe' -Arguments @('C:\\tools\\dotnet.exe','build','-nodeReuse:false'); " +
            "$cmd = New-MtpProcessStartInfo -Executable 'C:\\tools\\dotnet.cmd' -Arguments @('C:\\tools\\dotnet.cmd','build','-nodeReuse:false'); " +
            "[ordered]@{ exeCreateNoWindow = $exe.CreateNoWindow; exeUseShellExecute = $exe.UseShellExecute; exeRedirectOut = $exe.RedirectStandardOutput; exeRedirectError = $exe.RedirectStandardError; exeFileName = $exe.FileName; cmdCreateNoWindow = $cmd.CreateNoWindow; cmdUseShellExecute = $cmd.UseShellExecute; cmdRedirectOut = $cmd.RedirectStandardOutput; cmdRedirectError = $cmd.RedirectStandardError; cmdArguments = $cmd.Arguments } }; " +
            "$result | ConvertTo-Json -Compress";

        var result = RunPowerShellCommand(RepositoryRoot(), command);

        Xunit.Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        using var document = JsonDocument.Parse(result.Stdout.Trim());
        var root = document.RootElement;
        Xunit.Assert.True(root.GetProperty("exeCreateNoWindow").GetBoolean());
        Xunit.Assert.False(root.GetProperty("exeUseShellExecute").GetBoolean());
        Xunit.Assert.True(root.GetProperty("exeRedirectOut").GetBoolean());
        Xunit.Assert.True(root.GetProperty("exeRedirectError").GetBoolean());
        Xunit.Assert.Equal("C:\\tools\\dotnet.exe", root.GetProperty("exeFileName").GetString(), ignoreCase: true);
        Xunit.Assert.True(root.GetProperty("cmdCreateNoWindow").GetBoolean());
        Xunit.Assert.False(root.GetProperty("cmdUseShellExecute").GetBoolean());
        Xunit.Assert.True(root.GetProperty("cmdRedirectOut").GetBoolean());
        Xunit.Assert.True(root.GetProperty("cmdRedirectError").GetBoolean());
        Xunit.Assert.StartsWith("/d /s /c", root.GetProperty("cmdArguments").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Xunit.Fact]
    public void MtpBuildStartFailureIsDistinctFromMonitoringFailure()
    {
        using var sandbox = ScriptSandbox.Create("success");
        var missingDotnet = Path.Combine(sandbox.Root, "missing-dotnet.exe");

        var result = sandbox.RunPartition("GoalWorktree", noBuild: false, dotnetPath: missingDotnet);

        Xunit.Assert.Equal(23, result.ExitCode);
        Xunit.Assert.Contains("BUILD FAILURE - could not start", result.Stdout, StringComparison.Ordinal);
        Xunit.Assert.DoesNotContain("BUILD MONITOR FAILURE", result.Stdout, StringComparison.Ordinal);
        Xunit.Assert.DoesNotContain("BUILD TIMEOUT", result.Stdout, StringComparison.Ordinal);
    }

    [Xunit.Fact(DisplayName = "MTP_closure_no_build_missing_managed_assembly_fails_before_launch")]
    public void MtpNoBuildMissingManagedAssemblyReportsPathAndBuildCommand()
    {
        using var sandbox = ScriptSandbox.Create("success");

        var result = sandbox.RunPartition(
            "GoalWorktree",
            dotnetPath: sandbox.RunnerPath,
            runnerOverride: false);

        Xunit.Assert.Equal(24, result.ExitCode);
        Xunit.Assert.Contains("NO-BUILD CLOSURE FAILURE", result.Stdout, StringComparison.Ordinal);
        Xunit.Assert.Contains("No verified no-build output exists", result.Stdout, StringComparison.OrdinalIgnoreCase);
        Xunit.Assert.Contains("Invoke-WorkerBuildCheck.ps1", result.Stdout, StringComparison.OrdinalIgnoreCase);
        Xunit.Assert.Contains("was not copied or executed", result.Stdout, StringComparison.OrdinalIgnoreCase);
        Xunit.Assert.DoesNotContain("NO TRX", result.Stdout, StringComparison.OrdinalIgnoreCase);
    }

    [Xunit.Fact(DisplayName = "MTP_closure_managed_runner_does_not_require_native_apphost")]
    public void MtpManagedRunnerDoesNotRequireNativeApphost()
    {
        using var sandbox = ScriptSandbox.Create("success");
        var managedAssembly = sandbox.CreateManagedAssemblyPlaceholder();

        var result = sandbox.RunPartition(
            "GoalWorktree",
            dotnetPath: sandbox.RunnerPath,
            runnerOverride: false);

        Xunit.Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        Xunit.Assert.True(File.Exists(managedAssembly));
        Xunit.Assert.False(File.Exists(Path.ChangeExtension(managedAssembly, ".exe")));
        var launchedAssembly = File.ReadAllLines(sandbox.ArgumentLog)[0];
        Xunit.Assert.False(
            string.Equals(managedAssembly, launchedAssembly, StringComparison.OrdinalIgnoreCase),
            $"Managed runner launched mutable shared output instead of a sealed closure: {launchedAssembly}");
        Xunit.Assert.StartsWith(sandbox.ResultsRoot, launchedAssembly, StringComparison.OrdinalIgnoreCase);
        Xunit.Assert.Contains(
            Path.Combine(".c"),
            launchedAssembly,
            StringComparison.OrdinalIgnoreCase);
        Xunit.Assert.EndsWith(
            Path.Combine("Mcg.AgentOrchestrator.Infrastructure.Tests.dll"),
            launchedAssembly,
            StringComparison.OrdinalIgnoreCase);
        Xunit.Assert.DoesNotContain("MISSING APPHOST", result.Stdout, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void No_build_closure_Passes_source_bin_root_to_test_process()
    {
        using var sandbox = ScriptSandbox.Create("success");
        sandbox.CreateManagedAssemblyPlaceholder();

        var result = sandbox.RunPartition("GoalWorktree", dotnetPath: sandbox.RunnerPath,
            runnerOverride: false, inheritedBuildOutputRoot: "caller-sentinel");

        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        Assert.Equal(Path.Combine(sandbox.Root, "bin"),
            File.ReadAllText(sandbox.ArgumentLog + ".build-output-root").TrimEnd('\r', '\n'));
        var launchedAssembly = File.ReadAllLines(sandbox.ArgumentLog)[0];
        Assert.Contains(Path.DirectorySeparatorChar + ".c" + Path.DirectorySeparatorChar,
            launchedAssembly, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void In_place_runner_Leaves_build_output_root_unset()
    {
        using var sandbox = ScriptSandbox.Create("success");

        var result = sandbox.RunPartition("GoalWorktree", inheritedBuildOutputRoot: "caller-sentinel");

        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        Assert.Equal("<unset>",
            File.ReadAllText(sandbox.ArgumentLog + ".build-output-root").TrimEnd('\r', '\n'));
    }

    [Xunit.Fact(DisplayName = "MTP_no_build_requires_a_matching_build_receipt_before_launch")]
    public void MtpNoBuildRequiresMatchingBuildReceiptBeforeLaunch()
    {
        using var sandbox = ScriptSandbox.Create("success");
        var managedAssembly = sandbox.CreateManagedAssemblyPlaceholder();
        File.Delete(Path.Combine(Path.GetDirectoryName(managedAssembly)!, ".mcg-build-receipt.txt"));

        var result = sandbox.RunPartition("GoalWorktree", dotnetPath: sandbox.RunnerPath, runnerOverride: false);

        Xunit.Assert.Equal(24, result.ExitCode);
        Xunit.Assert.Contains("build receipt verification failed", result.Stdout, StringComparison.OrdinalIgnoreCase);
        var projectPath = Path.Combine(sandbox.Root, "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests", "Mcg.AgentOrchestrator.Infrastructure.Tests.csproj");
        Xunit.Assert.Contains(
            $"Sanctioned build: & \"{sandbox.Root}/scripts/Invoke-WorkerBuildCheck.ps1\" \"{projectPath}\" -Configuration \"Debug\"",
            result.Stdout, StringComparison.Ordinal);
        Xunit.Assert.False(File.Exists(sandbox.ArgumentLog));
    }

    [Xunit.Fact(DisplayName = "MTP_no_build_rejects_source_changed_after_receipted_build")]
    public void MtpNoBuildRejectsSourceChangedAfterReceiptedBuild()
    {
        using var sandbox = ScriptSandbox.Create("success");
        var managedAssembly = sandbox.CreateManagedAssemblyPlaceholder();
        File.AppendAllText(Path.Combine(Path.GetDirectoryName(managedAssembly)!, "receipt-source.cs"), "// changed after build");

        var result = sandbox.RunPartition("GoalWorktree", dotnetPath: sandbox.RunnerPath, runnerOverride: false);

        Xunit.Assert.Equal(24, result.ExitCode);
        Xunit.Assert.Contains("receipt source checksum mismatch", result.Stdout, StringComparison.OrdinalIgnoreCase);
        Xunit.Assert.False(File.Exists(sandbox.ArgumentLog));
    }

    [Xunit.Fact(DisplayName = "MTP_no_build_rejects_two_receipt_verified_candidates_with_different_assemblies")]
    public void MtpNoBuildRejectsAmbiguousVerifiedCandidatesBeforeLaunch()
    {
        using var sandbox = ScriptSandbox.Create("success");
        var declaredAssembly = sandbox.CreateManagedAssemblyPlaceholder();
        var declaredDirectory = Path.GetDirectoryName(declaredAssembly)!;
        var evaluatedDirectory = Path.Combine(
            sandbox.Root,
            "tests",
            "Mcg.AgentOrchestrator.Infrastructure.Tests",
            "bin",
            "Debug",
            "net10.0");
        Directory.CreateDirectory(evaluatedDirectory);
        foreach (var source in Directory.EnumerateFiles(declaredDirectory))
        {
            File.Copy(source, Path.Combine(evaluatedDirectory, Path.GetFileName(source)), overwrite: true);
        }

        var evaluatedAssembly = Path.Combine(evaluatedDirectory, Path.GetFileName(declaredAssembly));
        using (var stream = new FileStream(evaluatedAssembly, FileMode.Append, FileAccess.Write, FileShare.None))
        {
            stream.WriteByte(0);
        }
        var receiptPath = Path.Combine(evaluatedDirectory, ".mcg-build-receipt.txt");
        var receipt = File.ReadAllText(receiptPath)
            .Replace(declaredDirectory + Path.DirectorySeparatorChar, evaluatedDirectory + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            .Replace(
                $"S\tsource\t{Path.Combine(evaluatedDirectory, "receipt-source.cs")}\t{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(declaredDirectory, "receipt-source.cs"))))}",
                $"S\tsource\t{Path.Combine(declaredDirectory, "receipt-source.cs")}\t{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(declaredDirectory, "receipt-source.cs"))))}",
                StringComparison.Ordinal)
            .Replace(
                $"K\tassemblySha256\t{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(declaredAssembly)))}",
                $"K\tassemblySha256\t{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(evaluatedAssembly)))}",
                StringComparison.Ordinal)
            .Replace(
                $"F\tclosure\t{evaluatedAssembly}\t{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(declaredAssembly)))}",
                $"F\tclosure\t{evaluatedAssembly}\t{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(evaluatedAssembly)))}",
                StringComparison.Ordinal);
        File.WriteAllText(receiptPath, receipt);

        var result = sandbox.RunPartition("GoalWorktree", dotnetPath: sandbox.RunnerPath, runnerOverride: false);

        Xunit.Assert.Equal(24, result.ExitCode);
        Xunit.Assert.Contains("ambiguous verified no-build outputs", result.Stdout, StringComparison.OrdinalIgnoreCase);
        Xunit.Assert.Contains(declaredDirectory, result.Stdout, StringComparison.OrdinalIgnoreCase);
        Xunit.Assert.Contains(evaluatedDirectory, result.Stdout, StringComparison.OrdinalIgnoreCase);
        Xunit.Assert.False(File.Exists(sandbox.ArgumentLog), "The runner must not launch an ambiguous build output.");
    }

    [Xunit.Fact(DisplayName = "MTP_no_build_rejects_two_receipt_verified_candidates_with_different_closure_dependencies")]
    public void MtpNoBuildRejectsAmbiguousVerifiedCandidatesWithDifferentCopiedDependenciesBeforeLaunch()
    {
        using var sandbox = ScriptSandbox.Create("success");
        var declaredAssembly = sandbox.CreateManagedAssemblyPlaceholder();
        var declaredDirectory = Path.GetDirectoryName(declaredAssembly)!;
        var evaluatedDirectory = Path.Combine(
            sandbox.Root,
            "tests",
            "Mcg.AgentOrchestrator.Infrastructure.Tests",
            "bin",
            "Debug",
            "net10.0");
        Directory.CreateDirectory(evaluatedDirectory);
        foreach (var source in Directory.EnumerateFiles(declaredDirectory))
        {
            File.Copy(source, Path.Combine(evaluatedDirectory, Path.GetFileName(source)), overwrite: true);
        }

        var evaluatedDependency = Path.Combine(evaluatedDirectory, "Mcg.AgentOrchestrator.App.dll");
        using (var stream = new FileStream(evaluatedDependency, FileMode.Append, FileAccess.Write, FileShare.None))
        {
            stream.WriteByte(0);
        }

        var receiptPath = Path.Combine(evaluatedDirectory, ".mcg-build-receipt.txt");
        var receipt = File.ReadAllText(receiptPath)
            .Replace(declaredDirectory + Path.DirectorySeparatorChar, evaluatedDirectory + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            .Replace(
                $"S\tsource\t{Path.Combine(evaluatedDirectory, "receipt-source.cs")}\t{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(declaredDirectory, "receipt-source.cs"))))}",
                $"S\tsource\t{Path.Combine(declaredDirectory, "receipt-source.cs")}\t{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(declaredDirectory, "receipt-source.cs"))))}",
                StringComparison.Ordinal)
            .Replace(
                $"F\tclosure\t{evaluatedDependency}\t{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(declaredDirectory, "Mcg.AgentOrchestrator.App.dll"))))}",
                $"F\tclosure\t{evaluatedDependency}\t{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(evaluatedDependency)))}",
                StringComparison.Ordinal);
        File.WriteAllText(receiptPath, receipt);

        var result = sandbox.RunPartition("GoalWorktree", dotnetPath: sandbox.RunnerPath, runnerOverride: false);

        Xunit.Assert.Equal(24, result.ExitCode);
        Xunit.Assert.Contains("ambiguous verified no-build outputs", result.Stdout, StringComparison.OrdinalIgnoreCase);
        Xunit.Assert.Contains(declaredDirectory, result.Stdout, StringComparison.OrdinalIgnoreCase);
        Xunit.Assert.Contains(evaluatedDirectory, result.Stdout, StringComparison.OrdinalIgnoreCase);
        Xunit.Assert.Contains("closureSha256=", result.Stdout, StringComparison.Ordinal);
        Xunit.Assert.False(File.Exists(sandbox.ArgumentLog), "The runner must not launch a closure whose copied dependencies identify a different build.");
    }

    [Xunit.Fact(DisplayName = "MTP_no_build_rejects_receipt_for_a_different_target_framework_before_launch")]
    public void MtpNoBuildRejectsReceiptForDifferentTargetFrameworkBeforeLaunch()
    {
        using var sandbox = ScriptSandbox.Create("success");
        var managedAssembly = sandbox.CreateManagedAssemblyPlaceholder();
        var receiptPath = Path.Combine(Path.GetDirectoryName(managedAssembly)!, ".mcg-build-receipt.txt");
        File.WriteAllText(
            receiptPath,
            File.ReadAllText(receiptPath).Replace("K\ttargetFramework\tnet10.0", "K\ttargetFramework\tnet9.0", StringComparison.Ordinal));

        var result = sandbox.RunPartition("GoalWorktree", dotnetPath: sandbox.RunnerPath, runnerOverride: false);

        Xunit.Assert.Equal(24, result.ExitCode);
        Xunit.Assert.Contains("receipt key 'targetFramework' does not match: recorded='net9.0' expected='net10.0'", result.Stdout, StringComparison.Ordinal);
        Xunit.Assert.False(File.Exists(sandbox.ArgumentLog), "The runner must not launch a receipt for a different target framework.");
    }

    [Xunit.Fact(DisplayName = "MTP_no_build_rejects_receipt_for_a_different_runtime_identifier_before_launch")]
    public void MtpNoBuildRejectsReceiptForDifferentRuntimeIdentifierBeforeLaunch()
    {
        using var sandbox = ScriptSandbox.Create("success");
        var managedAssembly = sandbox.CreateManagedAssemblyPlaceholder();
        var receiptPath = Path.Combine(Path.GetDirectoryName(managedAssembly)!, ".mcg-build-receipt.txt");
        File.WriteAllText(
            receiptPath,
            File.ReadAllText(receiptPath).Replace("K\truntimeIdentifier\t", "K\truntimeIdentifier\twin-x64", StringComparison.Ordinal));

        var result = sandbox.RunPartition("GoalWorktree", dotnetPath: sandbox.RunnerPath, runnerOverride: false);

        Xunit.Assert.Equal(24, result.ExitCode);
        Xunit.Assert.Contains("receipt key 'runtimeIdentifier' does not match: recorded='win-x64' expected=''", result.Stdout, StringComparison.Ordinal);
        Xunit.Assert.False(File.Exists(sandbox.ArgumentLog), "The runner must not launch a receipt for a different runtime identifier.");
    }

    [Xunit.Fact(DisplayName = "MTP_closure_no_build_never_launches_mixed_or_unversioned_repository_closure")]
    public void MtpNoBuildNeverLaunchesMixedOrUnversionedRepositoryClosure()
    {
        using var sandbox = ScriptSandbox.Create("success");
        var managedAssembly = sandbox.CreateManagedAssemblyPlaceholder();
        var outputDirectory = Path.GetDirectoryName(managedAssembly)!;
        var corruptedDependency = Path.Combine(outputDirectory, "Mcg.AgentOrchestrator.App.dll");
        Xunit.Assert.True(File.Exists(corruptedDependency));
        File.WriteAllText(corruptedDependency, "stale app from a different build");

        var result = sandbox.RunPartition(
            "GoalWorktree",
            dotnetPath: sandbox.RunnerPath,
            runnerOverride: false);

        Xunit.Assert.Equal(24, result.ExitCode);
        Xunit.Assert.Contains("NO-BUILD CLOSURE FAILURE", result.Stdout, StringComparison.Ordinal);
        Xunit.Assert.Contains("receipt closure file checksum mismatch", result.Stdout, StringComparison.Ordinal);
        Xunit.Assert.False(File.Exists(sandbox.ArgumentLog), "The fake dotnet runner must not be launched for an unsealed closure.");
    }

    [Xunit.Fact(DisplayName = "MTP_no_build_rejects_a_receipt_verified_output_with_a_changed_copied_dependency_before_launch")]
    public void MtpNoBuildRejectsVerifiedOutputWithChangedCopiedDependencyBeforeLaunch()
    {
        using var sandbox = ScriptSandbox.Create("success");
        var managedAssembly = sandbox.CreateManagedAssemblyPlaceholder();
        var outputDirectory = Path.GetDirectoryName(managedAssembly)!;
        var copiedDependency = Path.Combine(outputDirectory, "Mcg.AgentOrchestrator.App.dll");
        var differentValidDependency = Path.Combine(outputDirectory, "Mcg.AgentOrchestrator.Core.dll");
        Xunit.Assert.True(File.Exists(copiedDependency));
        Xunit.Assert.True(File.Exists(differentValidDependency));
        File.Copy(differentValidDependency, copiedDependency, overwrite: true);

        var result = sandbox.RunPartition(
            "GoalWorktree",
            dotnetPath: sandbox.RunnerPath,
            runnerOverride: false);

        Xunit.Assert.Equal(24, result.ExitCode);
        Xunit.Assert.False(File.Exists(sandbox.ArgumentLog), "The fake dotnet runner must not launch a closure with a changed copied dependency.");
    }

    [Xunit.Fact(DisplayName = "MTP_medium_integrity_results_override_fails_before_runner_launch")]
    public void MtpMediumIntegrityResultsOverrideFailsBeforeRunnerLaunch()
    {
        using var sandbox = ScriptSandbox.Create("success");
        var mediumResults = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Temp", "mcg-mtp-medium-tests", Guid.NewGuid().ToString("n"));

        try
        {
            var result = sandbox.RunPartition("GoalWorktree", resultsRoot: mediumResults);

            Xunit.Assert.True(result.ExitCode == 22, result.Stdout + result.Stderr);
            Xunit.Assert.Contains("RESULTS DIRECTORY FAILURE", result.Stdout, StringComparison.Ordinal);
            Xunit.Assert.Contains("Low-integrity-writable root", result.Stdout, StringComparison.Ordinal);
            Xunit.Assert.Contains("Medium-integrity", result.Stdout, StringComparison.Ordinal);
            Xunit.Assert.False(File.Exists(sandbox.ArgumentLog));
            Xunit.Assert.False(Directory.Exists(mediumResults));
        }
        finally
        {
            if (Directory.Exists(mediumResults))
            {
                Directory.Delete(mediumResults, recursive: true);
            }
        }
    }

    [Xunit.Fact(DisplayName = "MTP_runner_preserves_child_and_caller_temp_roots_after_clean_run")]
    public void MtpRunnerPreservesChildAndCallerTempRootsAfterCleanRun()
    {
        using var sandbox = ScriptSandbox.Create("success");

        var result = sandbox.RunModuleAndReportEnvironment();

        Xunit.Assert.Equal(0, result.ExitCode);
        var json = result.Stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Last(line => line.StartsWith('{'));
        using var document = JsonDocument.Parse(json);
        Xunit.Assert.Contains("stub temp=caller-temp tmp=caller-tmp tmpdir=caller-tmpdir", result.Stdout, StringComparison.Ordinal);
        Xunit.Assert.Equal("caller-temp", document.RootElement.GetProperty("temp").GetString());
        Xunit.Assert.Equal("caller-tmp", document.RootElement.GetProperty("tmp").GetString());
        Xunit.Assert.Equal("caller-tmpdir", document.RootElement.GetProperty("tmpdir").GetString());
        Xunit.Assert.Equal(
            document.RootElement.GetProperty("expectedLocalAppData").GetString(),
            document.RootElement.GetProperty("localAppData").GetString());
        Xunit.Assert.Equal(0, document.RootElement.GetProperty("exitCode").GetInt32());
    }

    [Xunit.Fact(DisplayName = "MTP_startup_hook_cache_uses_extended_filesystem_paths_at_pinned_long_lengths")]
    public void MtpStartupHookCacheUsesExtendedFilesystemPathsAtPinnedLongLengths()
    {
        using var sandbox = ScriptSandbox.Create("success");
        var exactBoundaryTemp = sandbox.CreateStartupHookTempRoot(assemblyPathLength: 264);
        var adjacentBoundaryTemp = sandbox.CreateStartupHookTempRoot(assemblyPathLength: 265);
        var longerMarkerTemp = sandbox.CreateStartupHookTempRoot(assemblyPathLength: 300);
        var approvedParents = new[]
        {
            Path.GetTempPath(),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        }.Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) + Path.DirectorySeparatorChar)
            .ToArray();
        foreach (var fixturePath in new[] { exactBoundaryTemp, adjacentBoundaryTemp, longerMarkerTemp })
        {
            Xunit.Assert.True(
                approvedParents.Any(parent => fixturePath.StartsWith(parent, StringComparison.OrdinalIgnoreCase)),
                $"Startup-hook fixture escaped the approved test-temp/user-data parents: '{fixturePath}'.");
        }

        var exactBoundary = sandbox.RunModuleAndReportEnvironmentWithTempRoot(exactBoundaryTemp);
        Xunit.Assert.True(exactBoundary.ExitCode == 0, exactBoundary.Stdout + exactBoundary.Stderr);
        var exactHook = StartupHookPathFromStubOutput(exactBoundary.Stdout);
        Xunit.Assert.Equal(264, exactHook.Length);
        Xunit.Assert.False(exactHook.StartsWith(@"\\?\", StringComparison.Ordinal));
        Xunit.Assert.True(File.Exists(exactHook), $"Expected startup-hook assembly at '{exactHook}'.");
        AssertReportedCallerEnvironment(exactBoundary, exactBoundaryTemp, sandbox.LocalApplicationDataRoot);
        Xunit.Assert.Equal(
            "Mcg.AgentOrchestrator.FaultDialogStartupHook",
            System.Reflection.Assembly.Load(File.ReadAllBytes(exactHook)).GetName().Name);
        Xunit.Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(exactHook)!, ".mcg-startup-hook.json")));
        Xunit.Assert.Contains($"stub temp={exactBoundaryTemp} tmp={exactBoundaryTemp} tmpdir={exactBoundaryTemp}", exactBoundary.Stdout, StringComparison.Ordinal);

        var adjacentBoundary = sandbox.RunModuleAndReportEnvironmentWithTempRoot(adjacentBoundaryTemp);
        Xunit.Assert.True(adjacentBoundary.ExitCode == 0, adjacentBoundary.Stdout + adjacentBoundary.Stderr);
        Xunit.Assert.Equal(265, StartupHookPathFromStubOutput(adjacentBoundary.Stdout).Length);
        AssertReportedCallerEnvironment(adjacentBoundary, adjacentBoundaryTemp, sandbox.LocalApplicationDataRoot);

        var longerMarker = sandbox.RunModuleAndReportEnvironmentWithTempRoot(longerMarkerTemp);
        Xunit.Assert.True(longerMarker.ExitCode == 0, longerMarker.Stdout + longerMarker.Stderr);
        var longerHook = StartupHookPathFromStubOutput(longerMarker.Stdout);
        var longerMarkerPath = Path.Combine(Path.GetDirectoryName(longerHook)!, ".mcg-startup-hook.json");
        Xunit.Assert.Equal(300, longerHook.Length);
        Xunit.Assert.True(longerMarkerPath.Length > 260, longerMarkerPath);
        Xunit.Assert.True(File.Exists(longerMarkerPath));
        AssertReportedCallerEnvironment(longerMarker, longerMarkerTemp, sandbox.LocalApplicationDataRoot);

        var reused = sandbox.RunModuleAndReportEnvironmentWithTempRoot(exactBoundaryTemp);
        Xunit.Assert.True(reused.ExitCode == 0, reused.Stdout + reused.Stderr);
        Xunit.Assert.Equal(exactHook, StartupHookPathFromStubOutput(reused.Stdout));
        AssertReportedCallerEnvironment(reused, exactBoundaryTemp, sandbox.LocalApplicationDataRoot);
        var remainingDirectories = Directory.EnumerateDirectories(exactBoundaryTemp, "*", SearchOption.AllDirectories)
            .Select(Path.GetFileName)
            .ToArray();
        Xunit.Assert.DoesNotContain(remainingDirectories, name => name!.StartsWith(".staging-", StringComparison.Ordinal));
    }

    [Xunit.Fact(DisplayName = "MTP_startup_hook_cache_refuses_invalid_long_path_entries")]
    public void MtpStartupHookCacheRefusesInvalidLongPathEntries()
    {
        using var sandbox = ScriptSandbox.Create("success");
        var tempRoot = sandbox.CreateStartupHookTempRoot(assemblyPathLength: 300);
        var run = sandbox.RunModuleAndReportEnvironmentWithTempRoot(tempRoot);
        Xunit.Assert.True(run.ExitCode == 0, run.Stdout + run.Stderr);

        var assemblyPath = StartupHookPathFromStubOutput(run.Stdout);
        var cacheDirectory = Path.GetDirectoryName(assemblyPath)!;
        var markerPath = Path.Combine(cacheDirectory, ".mcg-startup-hook.json");
        var sourceDigest = Path.GetFileName(cacheDirectory);
        var assemblyBytes = File.ReadAllBytes(assemblyPath);
        var markerText = File.ReadAllText(markerPath);
        using var markerDocument = JsonDocument.Parse(markerText);
        var assemblyDigest = markerDocument.RootElement.GetProperty("assemblyDigest").GetString();
        Xunit.Assert.NotNull(assemblyDigest);

        File.WriteAllText(markerPath, "{");
        AssertStartupHookCacheRejected(sandbox.Root, cacheDirectory, sourceDigest, "marker is invalid");
        File.WriteAllText(markerPath, markerText);

        File.WriteAllText(markerPath, JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            sourceDigest,
            assemblyDigest
        }));
        AssertStartupHookCacheRejected(sandbox.Root, cacheDirectory, sourceDigest, "marker does not match the current source");
        File.WriteAllText(markerPath, markerText);

        File.WriteAllText(markerPath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            sourceDigest = sourceDigest + "0",
            assemblyDigest
        }));
        AssertStartupHookCacheRejected(sandbox.Root, cacheDirectory, sourceDigest, "marker does not match the current source");
        File.WriteAllText(markerPath, markerText);

        File.Delete(markerPath);
        AssertStartupHookCacheRejected(sandbox.Root, cacheDirectory, sourceDigest, "cache is incomplete");
        File.WriteAllText(markerPath, markerText);

        File.WriteAllBytes(assemblyPath, assemblyBytes.Concat([(byte)0]).ToArray());
        AssertStartupHookCacheRejected(sandbox.Root, cacheDirectory, sourceDigest, "assembly digest does not match its marker");
        File.WriteAllBytes(assemblyPath, assemblyBytes);

        File.Delete(assemblyPath);
        AssertStartupHookCacheRejected(sandbox.Root, cacheDirectory, sourceDigest, "cache is incomplete");

        Directory.CreateDirectory(assemblyPath);
        AssertStartupHookCacheRejected(sandbox.Root, cacheDirectory, sourceDigest, "cache is incomplete");
    }

    [Xunit.Theory(DisplayName = "MTP_startup_hook_cache_filesystem_converter_normalizes_supported_windows_paths")]
    [Xunit.InlineData(@"C:\mtp-cache\segment\..\hook.dll", @"\\?\C:\mtp-cache\hook.dll")]
    [Xunit.InlineData(@"\\?\C:\mtp-cache\segment\..\hook.dll", @"\\?\C:\mtp-cache\hook.dll")]
    [Xunit.InlineData(@"\\server\share\mtp-cache\segment\..\hook.dll", @"\\?\UNC\server\share\mtp-cache\hook.dll")]
    [Xunit.InlineData(@"\\?\UNC\server\share\mtp-cache\segment\..\hook.dll", @"\\?\UNC\server\share\mtp-cache\hook.dll")]
    public void MtpStartupHookCacheFilesystemConverterNormalizesSupportedWindowsPaths(string input, string expected)
    {
        if (!OperatingSystem.IsWindows()) Xunit.Assert.Skip("Windows filesystem converter.");
        using var sandbox = ScriptSandbox.Create("success");
        var module = Path.Combine(sandbox.Root, "scripts", "MtpTestRunner.psm1").Replace("'", "''", StringComparison.Ordinal);
        var escapedInput = input.Replace("'", "''", StringComparison.Ordinal);
        var start = sandbox.SandboxPowerShellStartInfo();
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add($"$ErrorActionPreference='Stop'; $m=Import-Module '{module}' -Force -PassThru; & $m {{ ConvertTo-MtpStartupHookCacheFileSystemPath -Path '{escapedInput}' }}");

        var result = Run(start);

        Xunit.Assert.Equal(0, result.ExitCode);
        Xunit.Assert.Equal(expected, result.Stdout.Trim());
    }

    [Xunit.Theory(DisplayName = "MTP_startup_hook_cache_filesystem_converter_rejects_nonqualified_paths")]
    [Xunit.InlineData(@"relative\hook.dll")]
    [Xunit.InlineData(@"C:relative\hook.dll")]
    [Xunit.InlineData(@"\rooted-but-not-qualified\hook.dll")]
    [Xunit.InlineData(@"\\.\pipe\hook.dll")]
    public void MtpStartupHookCacheFilesystemConverterRejectsNonqualifiedPaths(string input)
    {
        if (!OperatingSystem.IsWindows()) Xunit.Assert.Skip("Windows filesystem converter.");
        using var sandbox = ScriptSandbox.Create("success");
        var module = Path.Combine(sandbox.Root, "scripts", "MtpTestRunner.psm1").Replace("'", "''", StringComparison.Ordinal);
        var escapedInput = input.Replace("'", "''", StringComparison.Ordinal);
        var start = sandbox.SandboxPowerShellStartInfo();
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add($"$ErrorActionPreference='Stop'; $m=Import-Module '{module}' -Force -PassThru; & $m {{ ConvertTo-MtpStartupHookCacheFileSystemPath -Path '{escapedInput}' }}");

        var result = Run(start);

        Xunit.Assert.NotEqual(0, result.ExitCode);
        Xunit.Assert.Contains("must be a fully qualified drive or UNC path", result.Stderr, StringComparison.Ordinal);
    }

    [Xunit.Fact(DisplayName = "MTP_public_scripts_have_no_VSTest_or_discarded_runner_path")]
    public void MtpPublicScriptsHaveNoVstestOrDiscardedRunnerPath()
    {
        var root = RepositoryRoot();
        var scriptsDirectory = Path.Combine(root, "scripts");
        var checkedInScripts = Directory.EnumerateFiles(scriptsDirectory, "*.ps1", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateFiles(scriptsDirectory, "*.psm1", SearchOption.TopDirectoryOnly))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        Xunit.Assert.NotEmpty(checkedInScripts);
        foreach (var scriptPath in checkedInScripts)
        {
            Xunit.Assert.DoesNotContain(
                "dotnet test",
                File.ReadAllText(scriptPath),
                StringComparison.OrdinalIgnoreCase);
        }

        var sources = new[]
        {
            File.ReadAllText(Path.Combine(root, "scripts", "Invoke-InfrastructureTestPartition.ps1")),
            File.ReadAllText(Path.Combine(root, "scripts", "Invoke-TestSummary.ps1")),
            File.ReadAllText(Path.Combine(root, "scripts", "MtpTestRunner.psm1"))
        };
        foreach (var source in sources)
        {
            Xunit.Assert.DoesNotContain("dotnet test", source, StringComparison.OrdinalIgnoreCase);
            Xunit.Assert.DoesNotContain("--logger", source, StringComparison.OrdinalIgnoreCase);
            Xunit.Assert.DoesNotContain("NO TRX OUTPUT", source, StringComparison.OrdinalIgnoreCase);
            Xunit.Assert.DoesNotContain("stable-slot-dotnet", source, StringComparison.OrdinalIgnoreCase);
        }
        Xunit.Assert.Contains("MtpTestRunner.psm1", sources[0], StringComparison.Ordinal);
        Xunit.Assert.Contains("MtpTestRunner.psm1", sources[1], StringComparison.Ordinal);
        Xunit.Assert.Contains("[System.Diagnostics.Process]::new()", sources[2], StringComparison.Ordinal);
        Xunit.Assert.DoesNotContain("& $DotnetPath build", sources[2], StringComparison.Ordinal);
        Xunit.Assert.Contains(
            "$startInfo = New-MtpProcessStartInfo -Executable $Executable -Arguments $Arguments -StartupHookPath $StartupHookPath",
            sources[2],
            StringComparison.Ordinal);
        Xunit.Assert.Contains("$startInfo.CreateNoWindow = $true", sources[2], StringComparison.Ordinal);
        Xunit.Assert.Contains("Resolve-MtpManagedAssemblyPath", sources[2], StringComparison.Ordinal);
        Xunit.Assert.Contains("$executable = if ($usesManagedAssembly) { $DotnetPath }", sources[2], StringComparison.Ordinal);
        Xunit.Assert.Contains("'-clp:ErrorsOnly;Summary'", sources[2], StringComparison.Ordinal);
        Xunit.Assert.Contains("Get-MtpBoundedFileName -Stem \"build-$projectName\"", sources[2], StringComparison.Ordinal);
        Xunit.Assert.Contains("-flp:LogFile=$buildLogPath;Verbosity=Normal", sources[2], StringComparison.Ordinal);
        Xunit.Assert.Contains("'-nodeReuse:false'", sources[2], StringComparison.Ordinal);
        Xunit.Assert.Contains("Resolve-MtpFaultDialogStartupHook", sources[2], StringComparison.Ordinal);
        Xunit.Assert.Contains("DOTNET_STARTUP_HOOKS", sources[2], StringComparison.Ordinal);
        Xunit.Assert.Contains("WerFaultReportingNoUi = 0x0020", sources[2], StringComparison.Ordinal);
        Xunit.Assert.Contains("WerGetFlags(GetCurrentProcess(), out werFlags)", sources[2], StringComparison.Ordinal);
        Xunit.Assert.DoesNotContain("MtpBuildTimeoutSeconds", sources[2], StringComparison.Ordinal);
        Xunit.Assert.Contains("MonitoringFailureMessage = $monitoringFailureMessage", sources[2], StringComparison.Ordinal);
        Xunit.Assert.Contains("Build output log: $buildLogPath", sources[2], StringComparison.Ordinal);
        Xunit.Assert.Equal(
            3,
            System.Text.RegularExpressions.Regex.Matches(
                sources[2],
                @"\[McgMtpSuppressedProcessStart\]::Start\(",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant).Count);
        Xunit.Assert.DoesNotContain(
            "$executable = if ([string]::IsNullOrWhiteSpace($RunnerPath)) { $expectedAppHost }",
            sources[2],
            StringComparison.Ordinal);
        Xunit.Assert.Contains("[switch]$AllowBreakaway", sources[1], StringComparison.Ordinal);
        Xunit.Assert.Contains("-AllowBreakaway:$AllowBreakaway", sources[1], StringComparison.Ordinal);
        Xunit.Assert.Contains("JobObjectLimitBreakawayOk", sources[2], StringComparison.Ordinal);
        Xunit.Assert.Contains("[McgMtpOwnedJob]::new($AllowBreakaway.IsPresent)", sources[2], StringComparison.Ordinal);
        Xunit.Assert.Contains("/PID $($Process.Id) /T /F", sources[2], StringComparison.Ordinal);
        Xunit.Assert.DoesNotContain("/IM ", sources[2], StringComparison.OrdinalIgnoreCase);
        Xunit.Assert.Contains("CLEANUP FAILURE", sources[2], StringComparison.Ordinal);
        Xunit.Assert.DoesNotContain("$runDirectory -Recurse -Force -ErrorAction SilentlyContinue", sources[2], StringComparison.Ordinal);

        var isolatedRunner = File.ReadAllText(Path.Combine(root, "scripts", "Invoke-IsolatedDotnet.ps1"));
        Xunit.Assert.DoesNotContain("Get-OneStepMtpDotnetTestArguments", isolatedRunner, StringComparison.Ordinal);
        Xunit.Assert.DoesNotContain("& dotnet @oneStepArguments", isolatedRunner, StringComparison.Ordinal);
        Xunit.Assert.Contains("& dotnet $builtArtifacts.AssemblyPath @mtpArguments", isolatedRunner, StringComparison.Ordinal);

    }

    internal static ProcessResult RunPowerShellCommand(string workingDirectory, string command)
    {
        InvocationCounterScope.CountPowerShellLaunch();
        var startInfo = PowerShellStartInfo(workingDirectory);
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(command);
        return Run(startInfo);
    }

    private static JsonDocument TranslateMtpFilterCases(string[] filters)
    {
        var root = RepositoryRoot();
        var module = Path.Combine(root, "scripts", "MtpTestRunner.psm1").Replace("'", "''", StringComparison.Ordinal);
        var input = JsonSerializer.Serialize(filters).Replace("'", "''", StringComparison.Ordinal);
        var command = $"Import-Module '{module}' -Force; " +
            $"$filters = ConvertFrom-Json -InputObject '{input}'; " +
            "$results = @($filters | ForEach-Object { $filter = $_; " +
            "try { $arguments = @(ConvertTo-MtpFilterArguments -Filter $filter); " +
            "[ordered]@{ filter = $filter; ok = $true; args = $arguments; message = '' } } " +
            "catch { [ordered]@{ filter = $filter; ok = $false; args = @(); message = $_.Exception.Message } } }); " +
            "ConvertTo-Json -InputObject $results -Depth 4 -Compress";
        var result = RunPowerShellCommand(root, command);
        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        return JsonDocument.Parse(result.Stdout.Trim());
    }

    internal static string[] TranslateMtpFilter(string filter)
    {
        var module = Path.Combine(RepositoryRoot(), "scripts", "MtpTestRunner.psm1").Replace("'", "''", StringComparison.Ordinal);
        var escapedFilter = filter.Replace("'", "''", StringComparison.Ordinal);
        var result = RunPowerShellCommand(
            RepositoryRoot(),
            $"Import-Module '{module}' -Force; @(ConvertTo-MtpFilterArguments -Filter '{escapedFilter}') | ConvertTo-Json -Compress");
        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        using var document = JsonDocument.Parse(result.Stdout.Trim());
        return document.RootElement.EnumerateArray().Select(item => item.GetString()!).ToArray();
    }

    internal static string RejectMtpFilter(string filter)
    {
        var module = Path.Combine(RepositoryRoot(), "scripts", "MtpTestRunner.psm1").Replace("'", "''", StringComparison.Ordinal);
        var escapedFilter = filter.Replace("'", "''", StringComparison.Ordinal);
        var result = RunPowerShellCommand(
            RepositoryRoot(),
            $"Import-Module '{module}' -Force; ConvertTo-MtpFilterArguments -Filter '{escapedFilter}'");
        Assert.NotEqual(0, result.ExitCode);
        return result.Stdout + result.Stderr;
    }

    internal static IReadOnlyDictionary<string, string> DiscoverManagedTests(params string[] filterArguments) =>
        DiscoverManagedTests(allowEmpty: false, filterArguments);

    internal static IReadOnlyDictionary<string, string> DiscoverManagedTests(
        bool allowEmpty,
        params string[] filterArguments)
        => DiscoverManagedTestCatalog(allowEmpty, filterArguments)
            .ToDictionary(test => test.Uid, test => test.DisplayName, StringComparer.Ordinal);

    internal static IReadOnlyList<ManagedTestDescriptor> DiscoverManagedTestCatalog(
        bool allowEmpty,
        params string[] filterArguments)
        => ValidateManagedDiscovery(LaunchManagedDiscovery(filterArguments), allowEmpty);

    internal static IReadOnlyList<ManagedTestDescriptor> DiscoverManagedTestCatalog(
        ManagedDiscoveryLaunchLedger ledger,
        bool allowEmpty,
        params string[] filterArguments)
        => ValidateManagedDiscovery(ledger.Request(filterArguments), allowEmpty);

    internal static ProcessResult LaunchManagedDiscovery(string[] filterArguments)
    {
        InvocationCounterScope.CountDiscovery();
        var resultsDirectory = Path.GetFullPath(SharedTestSupport.CreateTempDirectory());
        try
        {
            if (!filterArguments.Contains("--results-directory", StringComparer.Ordinal))
                filterArguments = [.. filterArguments, "--results-directory", resultsDirectory];
            var stdoutPipeName = $"mcg-managed-discovery-{Guid.NewGuid():N}-out";
            var stderrPipeName = $"mcg-managed-discovery-{Guid.NewGuid():N}-err";
            using var stdoutPipe = OperatingSystem.IsWindows()
                ? GoalAcceptanceVerifierCaptureCustody.CreateCapturePipe(stdoutPipeName) : null;
            using var stderrPipe = OperatingSystem.IsWindows()
                ? GoalAcceptanceVerifierCaptureCustody.CreateCapturePipe(stderrPipeName) : null;
            var startInfo = GoalAcceptanceVerifierCaptureCustody.BuildAcceptanceProcessStartInfo(
                [ResolveDotnetHostPath(), typeof(MtpTestRunnerScriptTests).Assembly.Location, "--list-tests", "json", .. filterArguments],
                RepositoryRoot(),
                stdoutPipe is null ? null : $@"\\.\pipe\{stdoutPipeName}",
                stderrPipe is null ? null : $@"\\.\pipe\{stderrPipeName}",
                forceUtf8ConsoleOutput: true);

            // Owned pipes keep cmd's UTF-8 preflight isolated from the parent's console and handles.
            var result = Run(startInfo, TimeSpan.FromMinutes(2),
                capturePipes: stdoutPipe is null ? null : (stdoutPipe, stderrPipe!));
            return result;
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(resultsDirectory);
        }
    }

    internal static IReadOnlyList<ManagedTestDescriptor> ValidateManagedDiscovery(ProcessResult result, bool allowEmpty)
    {
        Assert.True(
            result.ExitCode == 0 || (allowEmpty && result.ExitCode is 1 or 8),
            $"exit={result.ExitCode}{Environment.NewLine}{result.Stdout}{result.Stderr}");
        using var document = ManagedDiscoveryParseDiagnostics.Parse(
            result, TestCoverageInvariantDiscoveryJson.EscapeRawControlCharacters(result.Stdout.Trim()));
        var tests = document.RootElement.GetProperty("tests")
            .EnumerateArray()
            .Select(test =>
            {
                var type = test.GetProperty("type");
                var traits = test.TryGetProperty("traits", out var traitElements)
                    ? traitElements.EnumerateArray()
                        .Select(trait => new KeyValuePair<string, string>(
                            trait.GetProperty("key").GetString()!,
                            trait.GetProperty("value").GetString()!))
                        .ToArray()
                    : [];
                return new ManagedTestDescriptor(
                    test.GetProperty("uid").GetString()!,
                    test.GetProperty("displayName").GetString()!,
                    type.GetProperty("typeName").GetString()!,
                    type.GetProperty("methodName").GetString()!,
                    traits);
            })
            .ToArray();
        if (!allowEmpty)
        {
            Assert.NotEmpty(tests);
        }
        return tests;
    }

    internal sealed record ManagedTestDescriptor(
        string Uid,
        string DisplayName,
        string TypeName,
        string MethodName,
        IReadOnlyList<KeyValuePair<string, string>> Traits);

    internal sealed class ManagedFilterExpressionEvaluator
    {
        private readonly string _filter;
        private readonly ManagedTestDescriptor _test;
        private int _index;

        private ManagedFilterExpressionEvaluator(string filter, ManagedTestDescriptor test)
        {
            _filter = filter;
            _test = test;
        }

        public static bool Evaluate(string filter, ManagedTestDescriptor test)
        {
            var evaluator = new ManagedFilterExpressionEvaluator(filter, test);
            var result = evaluator.ReadOr();
            evaluator.SkipWhitespace();
            if (evaluator._index != filter.Length)
            {
                throw new InvalidOperationException($"Unexpected manifest filter text at position {evaluator._index}: {filter}");
            }
            return result;
        }

        private bool ReadOr()
        {
            var result = ReadAnd();
            while (TryRead('|'))
            {
                result |= ReadAnd();
            }
            return result;
        }

        private bool ReadAnd()
        {
            var result = ReadAtom();
            while (TryRead('&'))
            {
                result &= ReadAtom();
            }
            return result;
        }

        private bool ReadAtom()
        {
            SkipWhitespace();
            if (TryRead('('))
            {
                var result = ReadOr();
                if (!TryRead(')'))
                {
                    throw new InvalidOperationException($"Unclosed group in manifest filter: {_filter}");
                }
                return result;
            }

            var start = _index;
            while (_index < _filter.Length && _filter[_index] is not ('&' or '|' or '(' or ')'))
            {
                _index++;
            }
            var predicate = _filter[start.._index].Trim();
            return EvaluatePredicate(predicate);
        }

        private bool EvaluatePredicate(string predicate)
        {
            var (property, operation, value) = SplitPredicate(predicate);
            return (property, operation) switch
            {
                ("FullyQualifiedName", "~") => Contains(_test.TypeName, value),
                ("FullyQualifiedName", "!~") => !Contains(_test.TypeName, value),
                ("Name", "~") => Contains(_test.MethodName, value),
                ("Name", "!~") => !Contains(_test.MethodName, value),
                ("Isolation", "=") => HasTrait(property, value),
                ("Category" or "Isolation", "!=") => !HasTrait(property, value),
                _ => throw new InvalidOperationException($"Unsupported manifest predicate '{predicate}' in '{_filter}'.")
            };
        }

        private bool HasTrait(string property, string value) => _test.Traits.Any(trait =>
            trait.Key.Equals(property, StringComparison.OrdinalIgnoreCase) &&
            trait.Value.Equals(value, StringComparison.OrdinalIgnoreCase));

        private static (string Property, string Operation, string Value) SplitPredicate(string predicate)
        {
            foreach (var operation in new[] { "!~", "!=", "~", "=" })
            {
                var operatorIndex = predicate.IndexOf(operation, StringComparison.Ordinal);
                if (operatorIndex > 0 && operatorIndex + operation.Length < predicate.Length)
                {
                    return (
                        predicate[..operatorIndex].Trim(),
                        operation,
                        predicate[(operatorIndex + operation.Length)..].Trim());
                }
            }
            throw new InvalidOperationException($"Malformed manifest predicate '{predicate}'.");
        }

        private static bool Contains(string candidate, string value) =>
            candidate.Contains(value, StringComparison.OrdinalIgnoreCase);

        private bool TryRead(char expected)
        {
            SkipWhitespace();
            if (_index >= _filter.Length || _filter[_index] != expected)
            {
                return false;
            }
            _index++;
            return true;
        }

        private void SkipWhitespace()
        {
            while (_index < _filter.Length && char.IsWhiteSpace(_filter[_index]))
            {
                _index++;
            }
        }
    }

    private static string StartupHookPathFromStubOutput(string stdout)
    {
        var line = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Single(line => line.StartsWith("stub hook=", StringComparison.Ordinal));
        return line["stub hook=".Length..];
    }

    private static void AssertReportedCallerEnvironment(
        ProcessResult result,
        string expectedTempRoot,
        string expectedLocalApplicationData)
    {
        var json = result.Stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Last(line => line.StartsWith('{'));
        using var document = JsonDocument.Parse(json);
        Xunit.Assert.Equal(expectedTempRoot, document.RootElement.GetProperty("temp").GetString());
        Xunit.Assert.Equal(expectedTempRoot, document.RootElement.GetProperty("tmp").GetString());
        Xunit.Assert.Equal(expectedTempRoot, document.RootElement.GetProperty("tmpdir").GetString());
        Xunit.Assert.Equal(expectedLocalApplicationData, document.RootElement.GetProperty("localAppData").GetString());
    }

    private static void AssertStartupHookCacheRejected(
        string workingDirectory,
        string cacheDirectory,
        string sourceDigest,
        string expectedMessage)
    {
        var module = Path.Combine(RepositoryRoot(), "scripts", "MtpTestRunner.psm1").Replace("'", "''", StringComparison.Ordinal);
        var path = cacheDirectory.Replace("'", "''", StringComparison.Ordinal);
        var digest = sourceDigest.Replace("'", "''", StringComparison.Ordinal);
        var command =
            $"Import-Module '{module}' -Force; $module = Get-Module MtpTestRunner; " +
            $"try {{ & $module {{ param($cache, $expected) Assert-MtpFaultDialogStartupHook -Path $cache -ExpectedSourceDigest $expected }} '{path}' '{digest}'; exit 0 }} " +
            "catch { Write-Output $_.Exception.Message; exit 1 }";
        var result = RunPowerShellCommand(workingDirectory, command);
        Xunit.Assert.Equal(1, result.ExitCode);
        Xunit.Assert.Contains(expectedMessage, result.Stdout, StringComparison.Ordinal);
    }

    private static ProcessStartInfo PowerShellStartInfo(string workingDirectory) => new()
    {
        FileName = "powershell.exe",
        WorkingDirectory = workingDirectory,
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true,
        ArgumentList = { "-NoProfile", "-ExecutionPolicy", "Bypass" }
    };

    private static ProcessStartInfo RealProcessControlStartInfo(
        string workingDirectory,
        string readyPath,
        bool neverExits,
        TimeSpan? completionDelay = null,
        string? descendantPidPath = null)
    {
        static string Quote(string path) => path.Replace("'", "''", StringComparison.Ordinal);

        var startInfo = PowerShellStartInfo(workingDirectory);
        startInfo.ArgumentList.Add("-Command");
        if (neverExits)
        {
            startInfo.ArgumentList.Add(
                "$child = Start-Process powershell.exe -ArgumentList '-NoProfile','-NonInteractive','-Command','while ($true) { Start-Sleep -Seconds 60 }' -WindowStyle Hidden -PassThru; " +
                $"Set-Content -LiteralPath '{Quote(descendantPidPath!)}' -Value $child.Id; " +
                $"Set-Content -LiteralPath '{Quote(readyPath)}' -Value ready; " +
                "while ($true) { Start-Sleep -Seconds 60 }");
        }
        else
        {
            var delay = completionDelay
                ?? throw new ArgumentNullException(nameof(completionDelay), "A completing control must declare its real delay.");
            var delayMilliseconds = checked((int)delay.TotalMilliseconds);
            startInfo.ArgumentList.Add(
                $"Set-Content -LiteralPath '{Quote(readyPath)}' -Value ready; Start-Sleep -Milliseconds {delayMilliseconds}");
        }
        return startInfo;
    }

    internal static ProcessResult Run(
        ProcessStartInfo startInfo,
        TimeSpan? timeout = null,
        string? readinessPath = null,
        string? descendantPidPath = null,
        (NamedPipeServerStream Stdout, NamedPipeServerStream Stderr)? capturePipes = null,
        Action<string, string>? observeOutput = null,
        Action<Process>? observeStarted = null)
    {
        if (startInfo.RedirectStandardOutput && startInfo.StandardOutputEncoding is null)
        {
            startInfo.StandardOutputEncoding = Encoding.UTF8;
        }
        if (startInfo.RedirectStandardError && startInfo.StandardErrorEncoding is null)
        {
            startInfo.StandardErrorEncoding = Encoding.UTF8;
        }
        var guard = RealProcessSilenceGuard.Start();
        Exception? observerFailure = null;
        Process? process = null;
        using var captureCancellation = capturePipes is null ? null
            : new CancellationTokenSource(timeout ?? guard.Ceiling);
        var ownedStdout = capturePipes is { } outputPipes
            ? ReadCaptureAsync(outputPipes.Stdout, "stdout", captureCancellation!.Token) : null;
        var ownedStderr = capturePipes is { } errorPipes
            ? ReadCaptureAsync(errorPipes.Stderr, "stderr", captureCancellation!.Token) : null;
        using (ProcessTreeGuiSuppression.AcquireErrorModeForChildSpawn())
        {
            process = Process.Start(startInfo)
                ?? throw new InvalidOperationException($"Failed to start {startInfo.FileName}.");
        }
        using var processScope = process;
        try { observeStarted?.Invoke(process); }
        catch (Exception error) { ObserverFailed(error); }
        var stdout = ownedStdout ?? RealProcessSilenceGuard.ReadChunksAsync(process.StandardOutput, guard.Stamp,
            observeOutput: chunk => Forward("stdout", chunk));
        var stderr = ownedStderr ?? RealProcessSilenceGuard.ReadChunksAsync(process.StandardError, guard.Stamp,
            observeOutput: chunk => Forward("stderr", chunk));
        Process? descendant = null;
        if (readinessPath is not null)
        {
            string[] readinessPaths = descendantPidPath is null ? [readinessPath] : [readinessPath, descendantPidPath];
            try
            {
                WaitForFilesAsync(startInfo.WorkingDirectory, readinessPaths, ProcessControlReadinessHangGuard).GetAwaiter().GetResult();
            }
            catch
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
                process.WaitForExit(10_000);
                stdout.GetAwaiter().GetResult();
                stderr.GetAwaiter().GetResult();
                throw;
            }
            if (descendantPidPath is not null)
            {
                descendant = Process.GetProcessById(int.Parse(File.ReadAllText(descendantPidPath).Trim(), System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        var timeoutMilliseconds = checked((int)(timeout ?? guard.Ceiling).TotalMilliseconds);
        var stopwatch = Stopwatch.StartNew();
        if (!guard.WaitForExit(process, timeout))
        {
            process.Kill(entireProcessTree: true);
            var rootExited = process.WaitForExit(10_000);
            var descendantExited = descendant is null || descendant.WaitForExit(10_000);
            var timedOutStdout = stdout.GetAwaiter().GetResult();
            var timedOutStderr = stderr.GetAwaiter().GetResult();
            descendant?.Dispose();
            throw new RealProcessHangGuardException(
                (timeout is not null
                    ? $"{startInfo.FileName} did not exit within {timeoutMilliseconds / 1000} seconds; elapsed={stopwatch.Elapsed}."
                    : $"{startInfo.FileName} {guard.Failure}") +
                $"{Environment.NewLine}stdout:{Environment.NewLine}{timedOutStdout}" +
                $"{Environment.NewLine}stderr:{Environment.NewLine}{timedOutStderr}",
                rootExited,
                descendantExited);
        }
        descendant?.Dispose();
        var result = new ProcessResult(process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
        if (observerFailure is not null)
            throw new InvalidOperationException(
                $"Nested process observer failed; child exit={result.ExitCode}. stdout:{result.Stdout} stderr:{result.Stderr}", observerFailure);
        return result;

        void ObserverFailed(Exception error)
        {
            // Keep draining both streams after a failed observer, but never leave its child running.
            if (Interlocked.CompareExchange(ref observerFailure, error, null) is null && process is { HasExited: false })
                process.Kill(entireProcessTree: true);
        }

        void Forward(string stream, string chunk)
        {
            if (observerFailure is not null) return;
            try { observeOutput?.Invoke(stream, chunk); }
            catch (Exception error) { ObserverFailed(error); }
        }

        async Task<string> ReadCaptureAsync(NamedPipeServerStream pipe, string stream, CancellationToken cancellationToken)
        {
            await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            return await RealProcessSilenceGuard.ReadChunksAsync(reader, guard.Stamp, cancellationToken,
                chunk => Forward(stream, chunk)).ConfigureAwait(false);
        }
    }

    private static async Task WaitForFilesAsync(string directory, string[] paths, TimeSpan hangGuard)
    {
        if (paths.All(File.Exists))
        {
            return;
        }

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new FileSystemWatcher(directory)
        {
            EnableRaisingEvents = true,
            IncludeSubdirectories = false
        };
        FileSystemEventHandler checkReady = (_, _) =>
        {
            if (paths.All(File.Exists))
            {
                ready.TrySetResult();
            }
        };
        watcher.Created += checkReady;
        watcher.Changed += checkReady;
        if (paths.All(File.Exists))
        {
            return;
        }

        using var timeout = new CancellationTokenSource(hangGuard);
        using var registration = timeout.Token.Register(
            () => ready.TrySetException(new Xunit.Sdk.XunitException(
                $"Real-process readiness files did not arrive within {hangGuard.TotalSeconds:0} seconds: {string.Join(", ", paths)}")));
        await ready.Task;
    }

    private static ProcessResult RunAfterStdoutGate(
        ProcessStartInfo startInfo,
        string stdoutGate,
        string releasePath,
        string? nextStdoutGate = null,
        string? nextReleasePath = null)
    {
        // Allow wrapper startup, the 15-second cancellation grace period, and the
        // wrapper's separate process-exit and stream-drain waits before failing the fixture.
        var hangGuard = TimeSpan.FromMinutes(2);
        using var process = new Process { StartInfo = startInfo };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var outputGate = new object();
        var firstGateReached = false;
        process.OutputDataReceived += (_, args) =>
        {
            if (args.Data is null)
            {
                return;
            }
            lock (outputGate)
            {
                stdout.AppendLine(args.Data);
                if (!firstGateReached && args.Data.Contains(stdoutGate, StringComparison.Ordinal))
                {
                    File.WriteAllText(releasePath, "release");
                    firstGateReached = true;
                }
                else if (firstGateReached && nextStdoutGate is not null &&
                    args.Data.Contains(nextStdoutGate, StringComparison.Ordinal) &&
                    nextReleasePath is not null && !File.Exists(nextReleasePath))
                {
                    File.WriteAllText(nextReleasePath, "release");
                }
            }
        };
        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is not null)
            {
                lock (outputGate)
                {
                    stderr.AppendLine(args.Data);
                }
            }
        };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start {startInfo.FileName}.");
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var deadline = new CancellationTokenSource(hangGuard);
        try
        {
            process.WaitForExitAsync(deadline.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                    // The wrapper exited while cleanup was starting.
                }
                process.WaitForExit(10_000);
            }
            lock (outputGate)
            {
                var nextGateReached = nextReleasePath is not null && File.Exists(nextReleasePath);
                throw new TimeoutException(
                    $"{startInfo.FileName} did not exit and drain output within {hangGuard.TotalSeconds:0} seconds. " +
                    $"Readiness signaled={firstGateReached}, root released={nextGateReached}.{Environment.NewLine}" +
                    $"stdout:{Environment.NewLine}{stdout}{Environment.NewLine}stderr:{Environment.NewLine}{stderr}");
            }
        }
        lock (outputGate)
        {
            return new ProcessResult(process.ExitCode, stdout.ToString(), stderr.ToString());
        }
    }

    private static JsonElement TerminalSummary(ProcessResult result)
    {
        var lines = result.Stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var summaries = lines.Where(line => line.StartsWith("MTP_TERMINAL_SUMMARY ", StringComparison.Ordinal)).ToArray();
        Assert.Single(summaries);
        Assert.Equal(summaries[0], lines[^1]);
        using var document = JsonDocument.Parse(summaries[0]["MTP_TERMINAL_SUMMARY ".Length..]);
        return document.RootElement.Clone();
    }

    internal static string RepositoryRoot([CallerFilePath] string sourceFile = "") =>
        VerifiedRepositoryRoot.TryGetVerifiedRoot(out var verifiedRoot)
            ? verifiedRoot
            : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourceFile)!, "..", ".."));

    internal sealed record ProcessResult(int ExitCode, string Stdout, string Stderr);

    internal sealed class RealProcessHangGuardException(
        string message,
        bool rootExited,
        bool descendantExited) : TimeoutException(message)
    {
        public bool RootExited { get; } = rootExited;
        public bool DescendantExited { get; } = descendantExited;
    }

    internal sealed class ScriptSandbox : IDisposable
    {
        private readonly List<string> _startupHookTempRoots = [];

        private ScriptSandbox(
            string root,
            string localApplicationDataRoot,
            string resultsRoot,
            string runnerPath,
            string argumentLog,
            string lockPath,
            string readyPath,
            string releasePath)
        {
            Root = root;
            LocalApplicationDataRoot = localApplicationDataRoot;
            ResultsRoot = resultsRoot;
            RunnerPath = runnerPath;
            ArgumentLog = argumentLog;
            LockPath = lockPath;
            ReadyPath = readyPath;
            ReleasePath = releasePath;
        }

        public string Root { get; }
        public string LocalApplicationDataRoot { get; }
        public string ResultsRoot { get; }
        public string RunnerPath { get; }
        public string ArgumentLog { get; }
        public string LockPath { get; }
        public string ReadyPath { get; }
        public string ReleasePath { get; }

        public static ScriptSandbox Create(string behavior, string rootNamePrefix = "sandbox", string? checkoutParent = null)
        {
            var suffix = Guid.NewGuid().ToString("n")[..8];
            var repositoryRoot = RepositoryRoot();
            var root = Path.Combine(checkoutParent ?? repositoryRoot, $".mtp-{rootNamePrefix}-{suffix}");
            // Scheduled checkouts can be deep. Keep the nested closure and TRX paths under a short,
            // private profile root so they still fit the runner's Low-integrity results layout.
            var localApplicationDataRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp", $".mtp-local-{suffix}");
            var resultsRoot = Path.Combine(localApplicationDataRoot, "Temp", "Low", "mcg-tests");
            var scripts = Path.Combine(root, "scripts");
            var config = Path.Combine(root, "config");
            var projectDirectory = Path.Combine(root, "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests");
            Directory.CreateDirectory(scripts);
            Directory.CreateDirectory(config);
            Directory.CreateDirectory(projectDirectory);
            Directory.CreateDirectory(resultsRoot);

            foreach (var fileName in new[] { "Invoke-InfrastructureTestPartition.ps1", "Invoke-TestSummary.ps1", "MtpTestRunner.psm1", "WorkerBuildReceipt.psm1" })
            {
                File.Copy(Path.Combine(repositoryRoot, "scripts", fileName), Path.Combine(scripts, fileName));
            }
            WorkerBuildAnalyzerPropertiesTests.CopyAnalyzerArgumentSource(repositoryRoot, root);
            File.WriteAllText(Path.Combine(projectDirectory, "Mcg.AgentOrchestrator.Infrastructure.Tests.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(config, "acceptance-manifest.json"), """
                {
                  "engine": {
                    "infrastructureTestLanes": [
                      { "name": "Goal lane", "filter": "FullyQualifiedName~GoalWorktreeTests" }
                    ],
                    "localTestPartitions": [
                      { "name": "GoalWorktree", "description": "Goal tests.", "laneNames": [ "Goal lane" ] }
                    ],
                    "mtpInvocations": [
                      {
                        "project": "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj",
                        "executablePathTemplate": "bin/{projectName}/{configuration}/{projectName}{executableExtension}",
                        "firewallExecutablePathTemplate": "bin/{projectName}/{configuration}/{projectName}.exe",
                        "arguments": [
                          "{executable}", "--no-ansi", "--progress", "off",
                          "--results-directory", "{resultsDirectory}",
                          "--report-trx", "--report-trx-filename", "{trxFileName}"
                        ]
                      }
                    ]
                  }
                }
                """);

            var argumentLog = Path.Combine(root, "runner-arguments.txt");
            var fakeRunnerScript = Path.Combine(scripts, "FakeRunner.ps1");
            var escapedArgumentLog = argumentLog.Replace("'", "''");
            var resultBody = behavior switch
            {
                "success" => TrxBody(total: 1, passed: 1, failed: 0),
                "zero" => TrxBody(total: 0, passed: 0, failed: 0),
                "failed" => TrxBody(total: 1, passed: 0, failed: 1),
                "late-output" => TrxBody(total: 1, passed: 1, failed: 0),
                "no-trx" => string.Empty,
                "hang" => string.Empty,
                "root-exits-descendant-locks" => string.Empty,
                _ => throw new ArgumentOutOfRangeException(nameof(behavior))
            };
            var exitCode = behavior switch
            {
                "failed" => 3,
                "no-trx" => 7,
                _ => 0
            };
            var escapedTrx = resultBody.Replace("'", "''");
            var lockPath = Path.Combine(root, "hang.lock");
            var readyPath = Path.Combine(root, "hang.ready");
            var releasePath = Path.Combine(root, "root.release");
            var escapedLockPath = lockPath.Replace("'", "''");
            var escapedReadyPath = readyPath.Replace("'", "''");
            var escapedReleasePath = releasePath.Replace("'", "''");
            File.WriteAllText(fakeRunnerScript, $$"""
                # powershell.exe -File binds script parameters, which mangles MSBuild-style argument
                # tokens: '-getResultOutputFile:<path>' arrives as two argv entries and a bare '-p'
                # is swallowed by common-parameter prefix matching. Real dotnet.exe receives each
                # token whole, so the stub collects $args (no param block, nothing is swallowed) and
                # rejoins the known '-switch' + value pairs before matching them.
                $mcgRaw = @($args)
                $mcgArguments = [System.Collections.Generic.List[string]]::new()
                $mcgSplitSwitches = @('-p', '-getProperty', '-getItem', '-getResultOutputFile')
                for ($mcgIndex = 0; $mcgIndex -lt $mcgRaw.Count; $mcgIndex++) {
                    $mcgToken = [string]$mcgRaw[$mcgIndex]
                    if ($mcgSplitSwitches -contains $mcgToken -and ($mcgIndex + 1) -lt $mcgRaw.Count) {
                        $mcgArguments.Add($mcgToken + ':' + [string]$mcgRaw[$mcgIndex + 1])
                        $mcgIndex++
                        continue
                    }
                    $mcgArguments.Add($mcgToken)
                }
                $Arguments = $mcgArguments.ToArray()
                if ($Arguments.Count -gt 0 -and $Arguments[0] -eq 'msbuild') {
                    $targetPath = '{{Path.Combine(root, "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests", "bin", "Debug", "net10.0", "Mcg.AgentOrchestrator.Infrastructure.Tests.dll")}}'
                    $sourcePath = '{{Path.Combine(root, "bin", "Mcg.AgentOrchestrator.Infrastructure.Tests", "Debug", "receipt-source.cs")}}'
                    $open = [char]123
                    $close = [char]125
                    $payload = ($open + '"Properties":' + $open + '"TargetPath":' + ($targetPath | ConvertTo-Json -Compress) + ',"TargetFramework":"net10.0","RuntimeIdentifier":""' + $close + ',"Items":' + $open + '"Compile":[' + $open + '"Identity":' + ($sourcePath | ConvertTo-Json -Compress) + $close + ']' + $close + $close)
                    # Real MSBuild writes the evaluation payload to -getResultOutputFile, never to the
                    # shared stdout/stderr capture. Fail loudly if the caller stops isolating it.
                    $resultFile = @($Arguments | Where-Object { $_ -like '-getResultOutputFile:*' })
                    if ($resultFile.Count -ne 1) {
                        [Console]::Error.WriteLine('stub msbuild requires exactly one -getResultOutputFile argument')
                        exit 9
                    }
                    Set-Content -LiteralPath $resultFile[0].Substring('-getResultOutputFile:'.Length) -Value $payload -Encoding utf8
                    exit 0
                }
                $Arguments | Set-Content -LiteralPath '{{escapedArgumentLog}}'
                $buildOutputRoot = if (Test-Path Env:MCG_TEST_BUILD_OUTPUT_ROOT) { $env:MCG_TEST_BUILD_OUTPUT_ROOT } else { '<unset>' }
                $buildOutputRoot | Set-Content -LiteralPath '{{escapedArgumentLog}}.build-output-root'
                Write-Output 'stub stdout'
                Write-Output "stub temp=$env:TEMP tmp=$env:TMP tmpdir=$env:TMPDIR"
                Write-Output "stub hook=$env:DOTNET_STARTUP_HOOKS"
                [Console]::Error.WriteLine('stub stderr')
                if ('{{behavior}}' -eq 'hang') {
                    $lock = [System.IO.File]::Open('{{escapedLockPath}}', 'OpenOrCreate', 'ReadWrite', 'None')
                    try {
                        Set-Content -LiteralPath '{{escapedReadyPath}}' -Value 'ready'
                        Write-Output 'hang descendant ready'
                        $never = [System.Threading.ManualResetEvent]::new($false)
                        [void]$never.WaitOne()
                    }
                    finally {
                        $lock.Dispose()
                    }
                }
                if ('{{behavior}}' -eq 'root-exits-descendant-locks') {
                    $childCommand = @'
                $lock = [System.IO.File]::Open('{{escapedLockPath}}', 'OpenOrCreate', 'ReadWrite', 'None')
                try {
                    Set-Content -LiteralPath '{{escapedReadyPath}}' -Value 'ready'
                    $never = [System.Threading.ManualResetEvent]::new($false)
                    [void]$never.WaitOne()
                }
                finally {
                    $lock.Dispose()
                }
                '@
                    $childEncoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($childCommand))
                    Start-Process powershell.exe -ArgumentList @('-NoProfile', '-EncodedCommand', $childEncoded) -NoNewWindow | Out-Null
                    while (-not (Test-Path -LiteralPath '{{escapedReadyPath}}')) {
                        [System.Threading.Thread]::Sleep(25)
                    }
                    Write-Output 'hang descendant ready'
                    while (-not (Test-Path -LiteralPath '{{escapedReleasePath}}')) {
                        [System.Threading.Thread]::Sleep(25)
                    }
                    Write-Output 'root released after wrapper timeout'
                    exit 0
                }
                if ('{{behavior}}' -eq 'late-output') {
                    $lateCommand = "Start-Sleep -Seconds 2; Write-Output 'late descendant output'"
                    $lateEncoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($lateCommand))
                    Start-Process powershell.exe -ArgumentList @('-NoProfile', '-EncodedCommand', $lateEncoded) -NoNewWindow | Out-Null
                }
                $resultsIndex = [Array]::IndexOf($Arguments, '--results-directory')
                $fileIndex = [Array]::IndexOf($Arguments, '--report-trx-filename')
                if ('{{behavior}}' -ne 'no-trx') {
                    $trxPath = Join-Path $Arguments[$resultsIndex + 1] $Arguments[$fileIndex + 1]
                    '{{escapedTrx}}' | Set-Content -LiteralPath $trxPath -Encoding UTF8
                }
                exit {{exitCode}}
                """);
            var runnerPath = Path.Combine(scripts, "FakeRunner.cmd");
            File.WriteAllText(runnerPath, """
                @echo off
                powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0FakeRunner.ps1" %*
                exit /b %ERRORLEVEL%
                """);
            return new ScriptSandbox(
                root,
                localApplicationDataRoot,
                resultsRoot,
                runnerPath,
                argumentLog,
                lockPath,
                readyPath,
                releasePath);
        }

        public string CreateBuildStub(
            int exitCode,
            string markerPath,
            bool diagnosticToStderr = false,
            string? launchLogPath = null)
        {
            var path = Path.Combine(Root, "fake-dotnet.cmd");
            var diagnosticRedirection = diagnosticToStderr ? " 1>&2" : string.Empty;
            var lines = new List<string>
            {
                "@echo off",
                "setlocal EnableExtensions EnableDelayedExpansion",
                $"echo started>\"{EscapeBatchPercent(markerPath)}\""
            };
            if (launchLogPath is not null)
            {
                var escapedLaunchLog = EscapeBatchPercent(launchLogPath);
                lines.Add($"echo CMDCMDLINE=%CMDCMDLINE%>\"{escapedLaunchLog}\"");
                lines.Add(":mcg_argument_loop");
                lines.Add("if \"%~1\"==\"\" goto mcg_arguments_done");
                lines.Add("set \"mcg_argument=%~1\"");
                lines.Add($"echo ARG=!mcg_argument!>>\"{escapedLaunchLog}\"");
                lines.Add("shift");
                lines.Add("goto mcg_argument_loop");
                lines.Add(":mcg_arguments_done");
            }
            lines.Add($"echo compiler diagnostic from stub{diagnosticRedirection}");
            lines.Add($"exit /b {exitCode}");
            File.WriteAllText(path, string.Join(Environment.NewLine, lines) + Environment.NewLine);
            return path;
        }

        internal void AddNestedDiagnosticsToRunner(bool malformed = false)
        {
            var script = Path.Combine(Root, "scripts", "FakeRunner.ps1");
            var insertion =
                "$nested = Join-Path $Arguments[$resultsIndex + 1] 'nested-managed-projects/p-1234abcd'\n" +
                "[void][IO.Directory]::CreateDirectory($nested)\n" +
                "[IO.File]::WriteAllText((Join-Path $nested 'build.binlog'), 'nested build sentinel')\n" +
                "[IO.File]::WriteAllText((Join-Path $nested 'phases.jsonl'), 'nested phase sentinel')\n" +
                "[IO.File]::WriteAllText((Join-Path $nested '.mtp-run-ownership.json'), 'nested custody sentinel')\n" +
                (malformed ? "[IO.File]::WriteAllText((Join-Path $nested 'unexpected.txt'), 'invalid')\n" : string.Empty);
            File.WriteAllText(script, File.ReadAllText(script).Replace(
                "$fileIndex = [Array]::IndexOf($Arguments, '--report-trx-filename')",
                insertion + "$fileIndex = [Array]::IndexOf($Arguments, '--report-trx-filename')", StringComparison.Ordinal));
        }

        private static string EscapeBatchPercent(string value) => value.Replace("%", "%%", StringComparison.Ordinal);

        public string CreateManagedAssemblyPlaceholder()
        {
            var outputDirectory = Path.Combine(
                Root,
                "bin",
                "Mcg.AgentOrchestrator.Infrastructure.Tests",
                "Debug");
            Directory.CreateDirectory(outputDirectory);
            var depsLeaf = "Mcg.AgentOrchestrator.Infrastructure.Tests.deps.json";
            using var deps = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, depsLeaf)));
            foreach (var library in deps.RootElement.GetProperty("libraries").EnumerateObject())
            {
                if (!string.Equals(library.Value.GetProperty("type").GetString(), "project", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var assemblyLeaf = library.Name.Split('/', 2)[0] + ".dll";
                File.Copy(
                    Path.Combine(AppContext.BaseDirectory, assemblyLeaf),
                    Path.Combine(outputDirectory, assemblyLeaf),
                    overwrite: true);
            }
            File.Copy(
                Path.Combine(AppContext.BaseDirectory, depsLeaf),
                Path.Combine(outputDirectory, depsLeaf),
                overwrite: true);
            var path = Path.Combine(outputDirectory, "Mcg.AgentOrchestrator.Infrastructure.Tests.dll");
            var pdbPath = Path.ChangeExtension(path, ".pdb");
            File.Copy(Path.ChangeExtension(Path.Combine(AppContext.BaseDirectory, "Mcg.AgentOrchestrator.Infrastructure.Tests.dll"), ".pdb"), pdbPath, overwrite: true);
            var sourcePath = Path.Combine(outputDirectory, "receipt-source.cs");
            File.WriteAllText(sourcePath, "// receipt source");
            var receiptLines = new[]
            {
                "K\tschemaVersion\t2",
                $"K\tproject\t{Path.Combine(Root, "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests", "Mcg.AgentOrchestrator.Infrastructure.Tests.csproj")}",
                "K\tconfiguration\tDebug",
                "K\ttargetFramework\tnet10.0",
                "K\truntimeIdentifier\t",
                $"K\trepositoryRoot\t{Root}{Path.DirectorySeparatorChar}",
                $"K\toutputDirectory\t{outputDirectory}{Path.DirectorySeparatorChar}",
                "K\tassemblyLeaf\tMcg.AgentOrchestrator.Infrastructure.Tests.dll",
                $"K\tassemblySha256\t{Sha256(path)}",
                $"K\tpdbSha256\t{Sha256(pdbPath)}",
                $"S\tsource\t{sourcePath}\t{Sha256(sourcePath)}"
            }.Concat(Directory.EnumerateFiles(outputDirectory)
                .Where(path => !Path.GetFileName(path).Equals(".mcg-build-receipt.txt", StringComparison.OrdinalIgnoreCase))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .Select(path => $"F\tclosure\t{path}\t{Sha256(path)}"));
            File.WriteAllLines(Path.Combine(outputDirectory, ".mcg-build-receipt.txt"), receiptLines);
            Xunit.Assert.True(File.Exists(path), $"Expected managed test assembly fixture at '{path}'.");
            return path;
        }

        private static string Sha256(string path)
            => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

        public ProcessResult RunPartition(
            string partition,
            bool noBuild = true,
            string? dotnetPath = null,
            bool runnerOverride = true,
            string? resultsRoot = null,
            int testHostTimeoutSeconds = 780,
            string? inheritedBuildOutputRoot = null)
        {
            var startInfo = PartitionStartInfo(
                partition,
                noBuild,
                dotnetPath,
                runnerOverride,
                resultsRoot,
                testHostTimeoutSeconds);
            if (inheritedBuildOutputRoot is not null)
                startInfo.Environment[TestBuildOutputLocator.BuildOutputRootVariable] = inheritedBuildOutputRoot;
            return Run(startInfo);
        }

        public ProcessResult RunPartitionUnderAcceptanceAttempt(string partition, string attemptId)
        {
            var startInfo = PartitionStartInfo(
                partition,
                noBuild: true,
                dotnetPath: RunnerPath,
                runnerOverride: false);
            startInfo.Environment["MCG_ACCEPTANCE_GATE_ATTEMPT_ID"] = attemptId;
            return Run(startInfo);
        }

        private ProcessStartInfo PartitionStartInfo(
            string partition,
            bool noBuild = true,
            string? dotnetPath = null,
            bool runnerOverride = true,
            string? resultsRoot = null,
            int testHostTimeoutSeconds = 780)
        {
            var startInfo = SandboxPowerShellStartInfo();
            startInfo.ArgumentList.Add("-File");
            startInfo.ArgumentList.Add(Path.Combine(Root, "scripts", "Invoke-InfrastructureTestPartition.ps1"));
            startInfo.ArgumentList.Add("-Partition");
            startInfo.ArgumentList.Add(partition);
            startInfo.ArgumentList.Add("-ResultsRoot");
            startInfo.ArgumentList.Add(resultsRoot ?? ResultsRoot);
            startInfo.ArgumentList.Add("-TestHostTimeoutSeconds");
            startInfo.ArgumentList.Add(testHostTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (noBuild)
            {
                startInfo.ArgumentList.Add("-NoBuild");
            }
            if (runnerOverride)
            {
                startInfo.ArgumentList.Add("-RunnerPath");
                startInfo.ArgumentList.Add(RunnerPath);
            }
            if (dotnetPath is not null)
            {
                startInfo.ArgumentList.Add("-DotnetPath");
                startInfo.ArgumentList.Add(dotnetPath);
            }
            return startInfo;
        }

        public ProcessResult RunPartitionWithTimeoutSignal(
            string partition,
            bool skipGrace,
            bool releaseAfterTimeout = false)
        {
            var startInfo = PartitionStartInfo(partition);
            var signalPath = Path.Combine(Root, $"timeout-signal-{Guid.NewGuid():N}");
            startInfo.Environment["MCG_MTP_TEST_TIMEOUT_SIGNAL_PATH"] = signalPath;
            if (skipGrace)
            {
                startInfo.Environment["MCG_MTP_TEST_GRACEFUL_EXIT_SECONDS"] = "0";
            }
            else
            {
                startInfo.Environment.Remove("MCG_MTP_TEST_GRACEFUL_EXIT_SECONDS");
            }
            return RunAfterStdoutGate(
                startInfo,
                "hang descendant ready",
                signalPath,
                releaseAfterTimeout ? "timeout signaled by test seam" : null,
                releaseAfterTimeout ? ReleasePath : null);
        }

        public ProcessResult RunSummaryPartition(string partition)
            => RunSummary(partition: partition);

        public ProcessResult RunSummary(
            string? partition = null,
            string? filter = null,
            bool noBuild = true,
            string? dotnetPath = null,
            string? workingDirectory = null,
            string? target = SandboxProject)
        {
            var startInfo = SandboxPowerShellStartInfo();
            startInfo.WorkingDirectory = workingDirectory ?? Root;
            startInfo.ArgumentList.Add("-File");
            startInfo.ArgumentList.Add(Path.Combine(Root, "scripts", "Invoke-TestSummary.ps1"));
            if (target is not null)
            {
                startInfo.ArgumentList.Add("-Target");
                startInfo.ArgumentList.Add(target);
            }
            if (partition is not null)
            {
                startInfo.ArgumentList.Add("-Partition");
                startInfo.ArgumentList.Add(partition);
            }
            if (filter is not null)
            {
                startInfo.ArgumentList.Add("-Filter");
                startInfo.ArgumentList.Add(filter);
            }
            if (noBuild)
            {
                startInfo.ArgumentList.Add("-NoBuild");
            }
            startInfo.ArgumentList.Add("-ResultsRoot");
            startInfo.ArgumentList.Add(ResultsRoot);
            startInfo.ArgumentList.Add("-RunnerPath");
            startInfo.ArgumentList.Add(RunnerPath);
            if (dotnetPath is not null)
            {
                startInfo.ArgumentList.Add("-DotnetPath");
                startInfo.ArgumentList.Add(dotnetPath);
            }
            return Run(startInfo);
        }

        public ProcessResult RunPartitionWithRejectedEvidenceOwnership()
        {
            var module = Path.Combine(Root, "scripts", "MtpTestRunner.psm1").Replace("'", "''", StringComparison.Ordinal);
            var manifest = Path.Combine(Root, "config", "acceptance-manifest.json").Replace("'", "''", StringComparison.Ordinal);
            var root = Root.Replace("'", "''", StringComparison.Ordinal);
            var resultsRoot = ResultsRoot.Replace("'", "''", StringComparison.Ordinal);
            var runner = RunnerPath.Replace("'", "''", StringComparison.Ordinal);
            var command =
                $"Import-Module '{module}' -Force; " +
                $"$manifest = Read-MtpTestManifest '{manifest}'; " +
                "$ownershipWriter = { param($directory, $label) $false }; " +
                $"$run = Invoke-MtpTestRun -RepositoryRoot '{root}' -Manifest $manifest " +
                "-Target 'tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj' " +
                "-Filters 'FullyQualifiedName~GoalWorktreeTests' -RunLabel 'ownership-failure' -NoBuild " +
                $"-ResultsRoot '{resultsRoot}' -RunnerPath '{runner}' -RetainedEvidenceOwnershipWriter $ownershipWriter; " +
                "$run | ConvertTo-Json -Compress";
            var startInfo = SandboxPowerShellStartInfo();
            startInfo.ArgumentList.Add("-Command");
            startInfo.ArgumentList.Add(command);
            return Run(startInfo);
        }

        public void DeleteManifest() => File.Delete(Path.Combine(Root, "config", "acceptance-manifest.json"));

        public ProcessResult RunModuleAndReportEnvironment()
        {
            var module = Path.Combine(Root, "scripts", "MtpTestRunner.psm1").Replace("'", "''");
            var manifest = Path.Combine(Root, "config", "acceptance-manifest.json").Replace("'", "''");
            var root = Root.Replace("'", "''");
            var resultsRoot = ResultsRoot.Replace("'", "''");
            var runner = RunnerPath.Replace("'", "''");
            var command =
                $"Import-Module '{module}' -Force; " +
                "$env:TEMP = 'caller-temp'; $env:TMP = 'caller-tmp'; $env:TMPDIR = 'caller-tmpdir'; $beforeLocalAppData = $env:LOCALAPPDATA; " +
                $"$manifest = Read-MtpTestManifest '{manifest}'; " +
                $"$run = Invoke-MtpTestRun -RepositoryRoot '{root}' -Manifest $manifest " +
                "-Target 'tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj' " +
                $"-Filters 'FullyQualifiedName~GoalWorktreeTests' -RunLabel 'environment' -NoBuild -ResultsRoot '{resultsRoot}' -RunnerPath '{runner}'; " +
                "$result = [ordered]@{ exitCode = $run.ExitCode; temp = $env:TEMP; tmp = $env:TMP; tmpdir = $env:TMPDIR; localAppData = $env:LOCALAPPDATA; expectedLocalAppData = $beforeLocalAppData }; " +
                "$result | ConvertTo-Json -Compress";
            var startInfo = SandboxPowerShellStartInfo();
            startInfo.ArgumentList.Add("-Command");
            startInfo.ArgumentList.Add(command);
            return Run(startInfo);
        }

        public string CreateStartupHookTempRoot(int assemblyPathLength)
        {
            const string assemblyLeaf = "Mcg.AgentOrchestrator.FaultDialogStartupHook.dll";
            var fixtureId = $".mtp-hook-{Guid.NewGuid():N}";
            foreach (var parent in EnumerateStartupHookFixtureParents())
            {
                var cacheRoot = Path.Combine(parent, fixtureId);
                var fixedAssemblyPath = Path.Combine(
                    cacheRoot,
                    "p",
                    "mcg-mtp-startup-hook",
                    "v1",
                    new string('0', 64),
                    assemblyLeaf);
                var paddingLength = assemblyPathLength - fixedAssemblyPath.Length + 1;
                if (paddingLength <= 0)
                {
                    continue;
                }

                var tempRoot = Path.Combine(cacheRoot, new string('p', paddingLength));
                // Creation can fail after creating intermediate directories. Own the attempt
                // before touching the filesystem so disposal also covers partial failures.
                _startupHookTempRoots.Add(cacheRoot);
                try
                {
                    Directory.CreateDirectory(tempRoot);
                }
                catch (UnauthorizedAccessException)
                {
                    continue;
                }
                catch (IOException)
                {
                    continue;
                }

                var actualAssemblyPath = Path.Combine(
                    tempRoot,
                    "mcg-mtp-startup-hook",
                    "v1",
                    new string('0', 64),
                    assemblyLeaf);
                Xunit.Assert.Equal(assemblyPathLength, actualAssemblyPath.Length);
                return tempRoot;
            }

            throw new InvalidOperationException(
                $"No writable fixture root could construct a {assemblyPathLength}-character startup-hook assembly path.");
        }

        private static IEnumerable<string> EnumerateStartupHookFixtureParents()
        {
            // Prefer the test host's owned temp root. If it is too long for the
            // requested boundary, use the per-user application-data directory.
            // Never walk ancestors into shared user directories or the drive root.
            return new[]
            {
                Path.GetTempPath(),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            }
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
                .Distinct(StringComparer.OrdinalIgnoreCase);
        }

        public ProcessResult RunModuleAndReportEnvironmentWithTempRoot(string tempRoot)
        {
            var module = Path.Combine(Root, "scripts", "MtpTestRunner.psm1").Replace("'", "''");
            var manifest = Path.Combine(Root, "config", "acceptance-manifest.json").Replace("'", "''");
            var root = Root.Replace("'", "''");
            var resultsRoot = ResultsRoot.Replace("'", "''");
            var runner = RunnerPath.Replace("'", "''");
            var command =
                $"Import-Module '{module}' -Force; " +
                $"$manifest = Read-MtpTestManifest '{manifest}'; " +
                $"$run = Invoke-MtpTestRun -RepositoryRoot '{root}' -Manifest $manifest " +
                "-Target 'tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj' " +
                $"-Filters 'FullyQualifiedName~GoalWorktreeTests' -RunLabel 'environment' -NoBuild -ResultsRoot '{resultsRoot}' -RunnerPath '{runner}'; " +
                "$result = [ordered]@{ exitCode = $run.ExitCode; temp = $env:TEMP; tmp = $env:TMP; tmpdir = $env:TMPDIR; localAppData = $env:LOCALAPPDATA }; " +
                "$result | ConvertTo-Json -Compress";
            var startInfo = SandboxPowerShellStartInfo();
            startInfo.Environment["TEMP"] = tempRoot;
            startInfo.Environment["TMP"] = tempRoot;
            startInfo.Environment["TMPDIR"] = tempRoot;
            startInfo.ArgumentList.Add("-Command");
            startInfo.ArgumentList.Add(command);
            return Run(startInfo);
        }

        internal ProcessStartInfo SandboxPowerShellStartInfo()
        {
            var startInfo = PowerShellStartInfo(Root);
            startInfo.Environment["LOCALAPPDATA"] = LocalApplicationDataRoot;
            startInfo.Environment["MCG_DOTNET_ISOLATED_ROOT"] = Path.Combine(LocalApplicationDataRoot, "worker-builds");
            startInfo.Environment["DOTNET_STARTUP_HOOKS"] = string.Empty;
            return startInfo;
        }

        public void Dispose()
        {
            ScriptSandboxCleanup.DeleteOrThrow([Root, LocalApplicationDataRoot, .. _startupHookTempRoots]);
        }

        private static string TrxBody(int total, int passed, int failed) => $"""
            <?xml version="1.0" encoding="utf-8"?>
            <TestRun>
              <ResultSummary outcome="Completed">
                <Counters total="{total}" executed="{total}" passed="{passed}" failed="{failed}" notExecuted="0" />
              </ResultSummary>
              <Results>{(failed > 0 ? "<UnitTestResult testName=\"stub failure\" outcome=\"Failed\"><Output><ErrorInfo><Message>expected failure</Message></ErrorInfo></Output></UnitTestResult>" : string.Empty)}</Results>
            </TestRun>
            """;

    }
}

// Only these tests may build a repository test project. This opt-in class runs in
// the "Mtp managed project rebuild" lane when the build system changes.
// Each real build produces an apphost and managed assembly in isolated artifacts;
// the built test host runs at least one test from the named class and exits 0:
// - Mcg.AgentOrchestrator.Core.Tests: RepositoryChangeClassifierTests.
// - Mcg.AgentOrchestrator.Infrastructure.Tests: ProcessStartInfoSourceGuardTests.
// - Mcg.AgentOrchestrator.Infrastructure.ProviderEnvironment.Tests: ProviderDefaultTests.
// - Mcg.AgentOrchestrator.Infrastructure.Cli.Tests: CliArgumentNormalizationTests.
[Xunit.Collection("MtpManagedProjectRebuild")]
[Xunit.Trait("Category", "AcceptanceOptIn")]
[Xunit.Trait("Isolation", "MtpManagedProjectRebuild")]
public sealed class MtpTestRunnerScriptTestsManagedProjectRebuild
{
    [Xunit.Theory(DisplayName = "Managed_MTP_runner_executes_large_repository_test_projects_after_isolated_build")]
    [Xunit.InlineData("tests/Mcg.AgentOrchestrator.Core.Tests/Mcg.AgentOrchestrator.Core.Tests.csproj", "RepositoryChangeClassifierTests")]
    [Xunit.InlineData("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj", "ProcessStartInfoSourceGuardTests")]
    [Xunit.InlineData("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ProviderEnvironment/Mcg.AgentOrchestrator.Infrastructure.ProviderEnvironment.Tests.csproj", "ProviderDefaultTests")]
    [Xunit.InlineData("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Cli/Mcg.AgentOrchestrator.Infrastructure.Cli.Tests.csproj", "CliArgumentNormalizationTests")]
    public void ManagedMtpRunnerExecutesEveryRepositoryTestProjectAfterIsolatedBuild(string project, string testClass)
    {
        MtpTestRunnerScriptTestSupport.RunManagedProjectContract(project, testClass);
    }
}

internal sealed class MtpManagedProjectDiagnostics : IDisposable
{
    private readonly object _sync = new();
    private readonly StreamWriter _records;
    private readonly StreamWriter _stdout;
    private readonly StreamWriter _stderr;
    private readonly string _project;
    private readonly string _testClass;
    private readonly Stopwatch _case = Stopwatch.StartNew();
    private int _recordSequence;
    private string _outcome = "incomplete";
    private Exception? _failure;
    internal string DirectoryPath { get; }

    internal static string ResolveResultsDirectory(string[] arguments)
    {
        var indices = arguments.Select((value, index) => (value, index))
            .Where(item => item.value == "--results-directory").Select(item => item.index).ToArray();
        if (indices.Length != 1 || indices[0] + 1 >= arguments.Length)
            throw new InvalidOperationException("Managed-project diagnostics require one explicit MTP --results-directory.");
        return Path.GetFullPath(arguments[indices[0] + 1]);
    }

    internal MtpManagedProjectDiagnostics(string resultsDirectory, string project, string testClass,
        Func<int, Process>? resolveOwner = null)
        : this(resultsDirectory, project, testClass, resolveOwner, ownedRowDirectory: null)
    {
    }

    internal static MtpManagedProjectDiagnostics ForCurrentManagedRun(string project, string testClass)
    {
        var resultsDirectory = ResolveResultsDirectory(Environment.GetCommandLineArgs());
        ValidateCurrentManagedRun(resultsDirectory);
        RejectLinks(resultsDirectory);
        var nestedRoot = Path.Combine(resultsDirectory, "nested-managed-projects");
        Directory.CreateDirectory(nestedRoot);
        RejectLinks(nestedRoot);
        var rowDirectory = Path.Combine(nestedRoot, "p-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(rowDirectory);
        RejectLinks(rowDirectory);
        // Run-wide retention custody may belong to an exited launcher from an earlier run.
        // The actual managed test process owns only this new diagnostic row, proven below
        // from its invocation and live identity; it never rewrites or adopts runner custody.
        PublishCurrentRunOwnership(resultsDirectory, Path.Combine(rowDirectory, ".mtp-run-ownership.json"));
        return new MtpManagedProjectDiagnostics(resultsDirectory, project, testClass, null, rowDirectory);
    }

    private MtpManagedProjectDiagnostics(string resultsDirectory, string project, string testClass,
        Func<int, Process>? resolveOwner, string? ownedRowDirectory)
    {
        resultsDirectory = Path.GetFullPath(resultsDirectory);
        RejectLinks(resultsDirectory);
        var sidecar = Path.Combine(ownedRowDirectory ?? resultsDirectory, ".mtp-run-ownership.json");
        if (!File.Exists(sidecar)) PublishCurrentRunOwnership(resultsDirectory, sidecar);
        if ((File.GetAttributes(sidecar) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Managed-project diagnostics cannot use linked run ownership.");
        using var receipt = JsonDocument.Parse(File.ReadAllText(sidecar));
        var ownership = receipt.RootElement;
        using var owner = ResolveRunOwner(ownership.GetProperty("ownerProcessId").GetInt32(),
            resolveOwner ?? Process.GetProcessById);
        if (ownership.GetProperty("schemaVersion").GetInt32() != 1 ||
            ownership.GetProperty("machineName").GetString() != Environment.MachineName ||
            string.IsNullOrWhiteSpace(ownership.GetProperty("runLabel").GetString()) || owner.HasExited ||
            DateTimeOffset.Parse(ownership.GetProperty("ownerProcessStartedAt").GetString()!,
                System.Globalization.CultureInfo.InvariantCulture).UtcDateTime != owner.StartTime.ToUniversalTime() ||
            (ownedRowDirectory is not null && ownership.GetProperty("runLabel").GetString() != "managed-test-process") ||
            !IsCurrentProcessOrAncestor(owner))
            throw new InvalidOperationException("Managed-project diagnostics require a live matching MTP run owner.");
        if (ownership.GetProperty("runLabel").GetString() == "managed-test-process")
        {
            var image = ValidateCurrentManagedRun(resultsDirectory);
            if (owner.Id != Environment.ProcessId ||
                ownership.GetProperty("ownerProcessImage").GetString() != image ||
                ownership.GetProperty("resultsDirectory").GetString() != resultsDirectory ||
                (ownedRowDirectory is not null && ownership.GetProperty("diagnosticsDirectory").GetString() != ownedRowDirectory) ||
                ownership.GetProperty("managedAssembly").GetString() != typeof(MtpManagedProjectDiagnostics).Assembly.Location)
                throw new InvalidOperationException("Managed-project diagnostics custody does not match this managed run.");
        }
        var nestedRoot = Path.Combine(resultsDirectory, "nested-managed-projects");
        Directory.CreateDirectory(nestedRoot);
        RejectLinks(nestedRoot);
        DirectoryPath = ownedRowDirectory ?? Path.Combine(nestedRoot, "p-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(DirectoryPath);
        _project = project;
        _testClass = testClass;
        _records = new StreamWriter(new FileStream(Path.Combine(DirectoryPath, "phases.jsonl"),
            FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true };
        _stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
        _stderr = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false));
        try
        {
            Record(seq => new { seq, kind = "project-start", project, testClass, atUtc = DateTimeOffset.UtcNow });
            Label($"project-start project={project} testClass={testClass} diagnostics={DirectoryPath}");
        }
        catch
        {
            _records.Dispose();
            _stdout.Dispose();
            _stderr.Dispose();
            throw;
        }
    }

    private static Process ResolveRunOwner(int ownerId, Func<int, Process> resolveOwner)
    {
        try { return resolveOwner(ownerId); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException("Managed-project diagnostics require a live matching MTP run owner.", error);
        }
    }

    private static string ValidateCurrentManagedRun(string resultsDirectory)
    {
        var arguments = Environment.GetCommandLineArgs();
        var assembly = typeof(MtpManagedProjectDiagnostics).Assembly.Location;
        using var current = Process.GetCurrentProcess();
        var image = current.MainModule?.FileName;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!ResolveResultsDirectory(arguments).Equals(resultsDirectory, comparison) ||
            !Path.GetFullPath(arguments[0]).Equals(assembly, comparison) ||
            System.Reflection.Assembly.GetEntryAssembly()?.Location != assembly ||
            string.IsNullOrWhiteSpace(image) || !image.Equals(Environment.ProcessPath, comparison) ||
            !Path.GetFileName(image).Equals(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet", comparison))
            throw new InvalidOperationException("Managed-project diagnostics require the current managed MTP run's explicit results directory.");
        return image;
    }

    private static void PublishCurrentRunOwnership(string resultsDirectory, string sidecar)
    {
        // Older trusted acceptance hosts prepare TRX paths but cannot publish custody. The
        // candidate test process owns these diagnostics itself; no parent identity is asserted.
        var image = ValidateCurrentManagedRun(resultsDirectory);
        using var owner = Process.GetCurrentProcess();
        var temporary = sidecar + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(new
            {
                schemaVersion = 1, machineName = Environment.MachineName,
                ownerProcessId = owner.Id, ownerProcessStartedAt = owner.StartTime.ToUniversalTime().ToString("o"),
                ownerProcessImage = image, resultsDirectory,
                diagnosticsDirectory = Path.GetDirectoryName(sidecar),
                managedAssembly = typeof(MtpManagedProjectDiagnostics).Assembly.Location,
                createdAt = DateTimeOffset.UtcNow, runLabel = "managed-test-process"
            }));
            try { File.Move(temporary, sidecar, overwrite: false); }
            catch (IOException) when (File.Exists(sidecar) && Path.GetDirectoryName(sidecar) == resultsDirectory)
            {
                // Cases can share a run-wide record. An already claimed row must fail loudly.
                // Validate a shared record below, never replace it.
            }
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static bool IsCurrentProcessOrAncestor(Process owner)
    {
        using var current = Process.GetCurrentProcess();
        var childId = current.Id;
        var childStart = current.StartTime.ToUniversalTime();
        var seen = new HashSet<int>();
        for (var depth = 0; depth < 64 && seen.Add(childId); depth++)
        {
            if (childId == owner.Id) return !owner.HasExited && owner.StartTime.ToUniversalTime() == childStart;
            var parentId = ProcessParentIdResolver.TryGetParentProcessId(childId);
            if (parentId is null or <= 0) return false;
            try
            {
                using var parent = Process.GetProcessById(parentId.Value);
                var parentStart = parent.StartTime.ToUniversalTime();
                if (parent.HasExited || parentStart > childStart) return false; // Recycled parent PID.
                childId = parent.Id;
                childStart = parentStart;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return false; // Unavailable ancestry cannot establish custody.
            }
        }
        return false;
    }

    private static void RejectLinks(string path)
    {
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException($"Managed-project diagnostics cannot use a linked directory: {directory.FullName}");
    }

    internal MtpTestRunnerScriptTests.ProcessResult RunPhase(string phase, ProcessStartInfo startInfo)
    {
        var elapsed = Stopwatch.StartNew();
        int? lastOutputSeq = null;
        int? exitCode = null;
        try
        {
            var result = MtpTestRunnerScriptTests.Run(startInfo,
                timeout: MtpTestRunnerScriptTests.NativeMtpRealProcessHangGuard,
                observeStarted: process =>
                {
                    var identity = new { pid = process.Id, startedAtUtc = process.StartTime.ToUniversalTime(),
                        image = process.MainModule?.FileName, command = startInfo.FileName, arguments = startInfo.ArgumentList.ToArray() };
                    Record(seq => new { seq, kind = "phase-start", project = _project, phase, identity, atUtc = DateTimeOffset.UtcNow });
                    Label($"phase-start project={_project} phase={phase} pid={process.Id}");
                },
                observeOutput: (stream, chunk) =>
                {
                    lock (_sync)
                    {
                        lastOutputSeq = Record(seq => new { seq, kind = "output", phase,
                            output = new { stream, text = chunk, elapsedMs = elapsed.Elapsed.TotalMilliseconds, atUtc = DateTimeOffset.UtcNow } });
                        // xUnit may replace Console.Out/Error with per-test capture. These writers
                        // use the OS handles so actual chunks reach the enclosing runner immediately.
                        var writer = stream == "stdout" ? _stdout : _stderr;
                        writer.Write(chunk);
                        writer.Flush();
                    }
                });
            exitCode = result.ExitCode;
            if (phase == "build" && result.ExitCode == 0 && !File.Exists(Path.Combine(DirectoryPath, "build.binlog")))
                throw new IOException("Successful nested build did not retain its binlog.");
            Record(seq => new { seq, kind = "phase-exit", project = _project, phase, result.ExitCode,
                elapsedMs = elapsed.Elapsed.TotalMilliseconds, lastOutputSeq, atUtc = DateTimeOffset.UtcNow });
            Label($"phase-exit project={_project} phase={phase} exit={result.ExitCode} elapsedMs={elapsed.Elapsed.TotalMilliseconds:F0}");
            return result;
        }
        catch (Exception error)
        {
            Fail(error);
            try
            {
                Record(seq => new { seq, kind = "phase-failure", project = _project, phase, ExitCode = exitCode,
                    outcome = error is MtpTestRunnerScriptTests.RealProcessHangGuardException ? "timeout" : "exception",
                    binlogStatus = phase == "build" ? "partial-or-unavailable" : null,
                    error = error.ToString(), elapsedMs = elapsed.Elapsed.TotalMilliseconds, lastOutputSeq, atUtc = DateTimeOffset.UtcNow });
                Label($"phase-failure project={_project} phase={phase} error={error.GetType().Name} elapsedMs={elapsed.Elapsed.TotalMilliseconds:F0}");
            }
            catch (Exception retentionError)
            {
                throw new AggregateException("Nested phase failed and its diagnostic receipt could not be retained.", error, retentionError);
            }
            throw;
        }
    }

    private int Record(Func<int, object> createEntry)
    {
        lock (_sync)
        {
            var sequence = ++_recordSequence;
            _records.WriteLine(JsonSerializer.Serialize(createEntry(sequence)));
            return sequence;
        }
    }

    internal void Complete() => _outcome = "passed";
    internal void Fail(Exception error) => _failure = error;

    private void Label(string text)
    {
        lock (_sync)
        {
            _stdout.WriteLine("NESTED_MANAGED_PROJECT " + text);
            _stdout.Flush();
        }
    }

    public void Dispose()
    {
        var errors = new List<Exception>();
        try
        {
            Record(seq => new { seq, kind = "project-exit", project = _project, testClass = _testClass,
                outcome = _outcome, elapsedMs = _case.Elapsed.TotalMilliseconds, atUtc = DateTimeOffset.UtcNow });
            Label($"project-exit project={_project} outcome={_outcome} elapsedMs={_case.Elapsed.TotalMilliseconds:F0}");
        }
        catch (Exception error) { errors.Add(error); }
        foreach (var writer in new[] { _records, _stdout, _stderr })
        {
            try { writer.Dispose(); }
            catch (Exception error) { errors.Add(error); }
        }
        if (errors.Count == 0) return;
        if (_failure is not null) errors.Insert(0, _failure);
        throw new AggregateException("Nested diagnostic finalization failed; any original phase failure is preserved.", errors);
    }
}

file static class MtpTestRunnerScriptTestSupport
{
    public static void RunManagedProjectContract(string project, string testClass)
    {
        using var diagnostics = MtpManagedProjectDiagnostics.ForCurrentManagedRun(project, testClass);
        var root = MtpTestRunnerScriptTests.RepositoryRoot();
        var goalId = new GoalId(Guid.NewGuid().ToString("N"));
        var testRoot = Path.Combine(Path.GetTempPath(), $"mtp-{Guid.NewGuid():N}"[..13]);
        var storage = new DotnetBuildStorageRoot(Path.Combine(testRoot, "isolated"));
        var leakProbe = new PerUserGoalRootLeakProbe(goalId);
        var environment = DotnetBuildEnvironmentManager.CreateAttempt(
            goalId, "mtp-managed-runner-contract", storageRoot: storage);
        var acquisition = DotnetBuildEnvironmentManager.TryAcquireFirstAvailableBuildPermit(
            environment,
            timeout: TimeSpan.FromMinutes(5));
        var acquired = Xunit.Assert.IsType<DotnetBuildLeaseAcquisition.Acquired>(acquisition);
        var lease = acquired.Lease;
        var artifactsPath = lease.Environment.ArtifactsPath;
        try
        {
            var buildStartInfo = new ProcessStartInfo
            {
                FileName = "dotnet",
                WorkingDirectory = root,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            var nugetHttpCache = Path.Combine(lease.Environment.RootPath, "nuget-http-cache");
            Directory.CreateDirectory(nugetHttpCache);
            buildStartInfo.Environment["NUGET_HTTP_CACHE_PATH"] = nugetHttpCache;
            buildStartInfo.Environment["MCG_ORCHESTRATOR_REPOSITORY_ROOT"] = root;
            foreach (var argument in new[]
            {
                "build",
                project,
                $"--property:McgIsolatedArtifactsPath={artifactsPath}",
                "--property:BuildInParallel=false",
                "--verbosity",
                "minimal",
                $"-bl:{Path.Combine(diagnostics.DirectoryPath, "build.binlog")};ProjectImports=None"
            })
            {
                buildStartInfo.ArgumentList.Add(argument);
            }

            foreach (var argument in BuildAnalyzerArguments.Off)
            {
                buildStartInfo.ArgumentList.Add(argument);
            }

            var buildResult = diagnostics.RunPhase("build", buildStartInfo);
            Xunit.Assert.True(
                buildResult.ExitCode == 0,
                $"dotnet build {project} exited {buildResult.ExitCode}.{Environment.NewLine}" +
                $"stdout:{Environment.NewLine}{buildResult.Stdout}{Environment.NewLine}" +
                $"stderr:{Environment.NewLine}{buildResult.Stderr}");

            var projectName = Path.GetFileNameWithoutExtension(project);
            var buildOutput = Path.Combine(artifactsPath, "bin", projectName, "debug");
            var managedAssembly = Path.Combine(buildOutput, $"{projectName}.dll");
            var appHost = Path.Combine(
                buildOutput,
                OperatingSystem.IsWindows() ? $"{projectName}.exe" : projectName);
            Xunit.Assert.True(File.Exists(appHost), $"Expected built MTP apphost '{appHost}'.");
            Xunit.Assert.True(File.Exists(managedAssembly), $"Expected built MTP assembly '{managedAssembly}'.");

            var testStartInfo = new ProcessStartInfo
            {
                FileName = "dotnet",
                WorkingDirectory = root,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            testStartInfo.Environment["MCG_ORCHESTRATOR_REPOSITORY_ROOT"] = root;
            foreach (var argument in new[]
            {
                managedAssembly,
                "--filter-class",
                $"*{testClass}*",
                "--minimum-expected-tests",
                "1",
                "--no-ansi",
                "--progress",
                "off"
            })
            {
                testStartInfo.ArgumentList.Add(argument);
            }

            Xunit.Assert.Equal(managedAssembly, testStartInfo.ArgumentList[0]);
            var result = diagnostics.RunPhase("test", testStartInfo);

            Xunit.Assert.True(
                result.ExitCode == 0,
                $"dotnet {managedAssembly} exited {result.ExitCode}.{Environment.NewLine}" +
                $"stdout:{Environment.NewLine}{result.Stdout}{Environment.NewLine}" +
                $"stderr:{Environment.NewLine}{result.Stderr}");
            leakProbe.AssertScopedTo(environment.RootPath, testRoot);
            diagnostics.Complete();
        }
        catch (Exception error)
        {
            diagnostics.Fail(error);
            throw;
        }
        finally
        {
            lease.Dispose();
            PerUserGoalRootLeakProbe.DrainRegistrationReports(storage);
            DotnetBuildEnvironmentManager.TryDeleteGoalArtifacts(goalId, storage);
            if (Directory.Exists(testRoot))
                Directory.Delete(testRoot, recursive: true);
        }
    }
}
