using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class BuildLaunchAnalyzerInventoryTests
{
    private const string Authority = "src/Mcg.AgentOrchestrator.Execution/Processes/BuildAnalyzerArguments.cs";
    private const string Accessor = "scripts/BuildAnalyzerArguments.psm1";
    private const string Diagnostic = "scripts/Invoke-WorkerBuildDiagnostic.ps1";
    private const string Experiment = "scripts/CompilerCapExperiment.psm1";

    private static readonly (string Path, string Route)[] ScriptSites =
    [
        ("scripts/Invoke-WorkerBuildCheck.ps1", ") + @(Get-BuildAnalyzerArguments)"),
        ("scripts/WorkerBuildReceipt.psm1", "@(Get-BuildAnalyzerArguments)"),
        ("scripts/executor/tools/Invoke-ExecutorLane.ps1", "Invoke-WorkerBuildDiagnostic.ps1"),
        ("scripts/MtpTestRunner.psm1", "$arguments += $analyzerArguments"),
        (Diagnostic, "Add-BuildAnalyzerArguments -Arguments $Arguments -Mode $mode"),
        ("scripts/Invoke-IsolatedDotnet.ps1", "Add-BuildAnalyzerArguments -Arguments $buildArguments"),
        ("scripts/Invoke-IsolatedDotnet.ps1", "Add-BuildAnalyzerArguments -Arguments $commandArguments"),
        ("scripts/WorkerBuildScopeToolCache.ps1", "'-getProperty:NETCoreSdkPortableRuntimeIdentifier' @analyzerArguments"),
        ("scripts/Invoke-OrchestratorSqliteTool.ps1", "-p:McgIsolatedArtifactsPath= @analyzerArguments"),
        ("scripts/OrchestratorAutoResume.Install.psm1", "--verbosity quiet @analyzerArguments"),
        ("scripts/Set-OrchestratorGoalStatus.ps1", "@analyzerArguments -- set-goal-status"),
        ("scripts/publish-headless.ps1", "-o $Output @analyzerArguments"),
        ("scripts/publish-windows.ps1", "-o $Output @analyzerArguments"),
        ("mcg-orchestrator.cmd", "%ANALYZER_ARGS%"),
        ("mcg-orchestrator.sh", "\"${ANALYZER_PROPERTIES[@]}\"")
    ];

    [Fact]
    public void EveryInventoriedSite_CarriesSharedAnalyzersOff()
    {
        const string project = "Fixture.csproj";
        const string output = "output";
        var root = VerifiedRepositoryRoot.Find();
        Assert.Equal(new[] { "-p:RunAnalyzers=false", "-p:EnforceCodeStyleInBuild=false" }, BuildAnalyzerArguments.Off);
        Assert.Same(BuildAnalyzerArguments.Off, AcceptanceCheckCommandBuilder.AnalyzersOffBuildProperties);
        var focused = AcceptanceCheckCommandBuilder.BuildDotnetTestBuildArguments(["dotnet", "test", project]);

        (string Site, IReadOnlyList<string> Arguments)[] builds =
        [
            ("focused evidence, pre-Tester and solo repair", focused),
            ("gate project lane", AcceptanceDotnetBuildPhase.BuildDotnetProjectBuildArguments(project, focused)),
            ("worker host and non-home completion builds", WorkerBuildRequestHost.BuildStartInfo(
                root, project, "Debug", [], Path.GetTempPath()).ArgumentList.ToArray()),
            ("experiment replay", ExperimentReplayRunner.LocalHost.CreatePrerequisiteBuildArguments(project, output)),
            ("stable-slot MTP", CliStableSlotDotnetCommand.CreateMtpBuildArguments(project, [])),
            ("stable-slot forwarded run", CliStableSlotDotnetCommand.CreateForwardedArguments(
                ["run", "--project", project, "--", "app-arg"], [])),
            ("landing", ConductorSelfRelaunch.CreateAppBuildCommand(project, output).Arguments),
            ("canary", PostLandingCanaryRunner.CreateMainBuildArguments(root, output)),
            ("worker tool publish", WorkerToolsInstaller.CreatePublishArguments(project, output))
        ];
        foreach (var (site, arguments) in builds)
            Assert.Empty(FindMissingArguments(site, arguments, BuildAnalyzerArguments.Off));

        var forwarded = builds.Single(build => build.Site == "stable-slot forwarded run").Arguments;
        Assert.Equal(new[] { "--", "app-arg" }, forwarded.TakeLast(2));
        Assert.Equal(BuildAnalyzerArguments.Off, ReadPowerShellArguments(root, "Get-BuildAnalyzerArguments"));
    }

    [Fact]
    public void ScriptAndLauncherSites_ReferenceSharedSource()
    {
        var root = VerifiedRepositoryRoot.Find();
        var sites = ScriptSites.Select(site => (site.Path, site.Route, File.ReadAllText(Path.Combine(root, site.Path))));
        Assert.Empty(FindMissingRoutes(sites));
        Assert.Contains("AcceptanceCheckCommandBuilder.AnalyzersOffBuildProperties",
            File.ReadAllText(Path.Combine(root, "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceVerifier.StructuralCoverageRemovedProject.cs")),
            StringComparison.Ordinal);
        Assert.Contains("WorkerBuildRequestHost.BuildStartInfo",
            File.ReadAllText(Path.Combine(root, "src/Mcg.AgentOrchestrator.App/Orchestration/NonHomeCompletionBuild.cs")),
            StringComparison.Ordinal);
    }

    [Fact]
    public void Audit_NegativeControl_NamesSiteOmittingSharedSource()
    {
        const string name = "scripts/UnwiredBuild.ps1";
        Assert.Equal(name, Assert.Single(FindMissingRoutes(
            [(name, "Get-BuildAnalyzerArguments", "dotnet build Fixture.csproj")])));
        Assert.Contains(name, Assert.Single(FindMissingArguments(name, ["build", "Fixture.csproj"], ["-p:RunAnalyzers=false"])));
    }

    [Fact]
    public void Discovery_EveryBuildLaunchIsInventoried()
    {
        var root = VerifiedRepositoryRoot.Find();
        var inventory = RepositorySourceInventory.Build(root);
        Assert.True(inventory.Complete, string.Join(", ", inventory.IncompleteReasons));
        var directLaunch = new Regex("""
            ^\s*(?:\$\w+\s*=\s*@\()?\s*(?:&\s*)?(?:dotnet|\$dotnetHost)\s+(?:build|publish|run|test|msbuild|pack)\s|
            ^\s*call\s+"%DOTNET_HOST%"\s+build\s|
            ["']dotnet["']\s*,\s*["'](?:build|msbuild)["']\s*[,}\]]
            """, RegexOptions.IgnorePatternWhitespace | RegexOptions.IgnoreCase);
        string[] csharpSites =
        [
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceCheckCommandBuilder.cs",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceVerifier.DotnetBuildPhase.cs",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/DotnetBaseBuildCacheIdentity.cs" // evaluation only
        ];
        var known = ScriptSites.Select(site => site.Path).Concat(csharpSites).ToHashSet(StringComparer.Ordinal);
        var unlisted = ProductionSources(inventory)
            .Where(path => !known.Contains(path) && File.ReadLines(Path.Combine(root, path)).Any(directLaunch.IsMatch))
            .ToArray();
        Assert.Empty(unlisted);
    }

    [Fact]
    public void AnalyzersOnSet_IsExposedAndUsedByNoRoutineSite()
    {
        var root = VerifiedRepositoryRoot.Find();
        Assert.Equal(new[] { "-p:RunAnalyzers=true", "-p:EnforceCodeStyleInBuild=true" }, BuildAnalyzerArguments.On);
        Assert.Equal(BuildAnalyzerArguments.On, ReadPowerShellArguments(root, "Get-BuildAnalyzerArguments -Mode On"));
        Assert.Equal(new[] { "build", "/p:RunAnalyzers=false", "-p:EnforceCodeStyleInBuild=false" },
            ReadPowerShellArguments(root, "Add-BuildAnalyzerArguments -Arguments @('build', '/p:RunAnalyzers=false')"));
        Assert.Equal(new[] { "build", "/p:RunAnalyzers=true", "-p:EnforceCodeStyleInBuild=true" },
            ReadPowerShellArguments(root, "Add-BuildAnalyzerArguments -Mode On -Arguments @('build', '/p:RunAnalyzers=true')"));
        Assert.Contains("$mode = if ($AnalyzersOn) { 'On' } else { 'Off' }",
            File.ReadAllText(Path.Combine(root, Diagnostic)), StringComparison.Ordinal);
        Assert.Contains("Get-BuildAnalyzerArguments -Mode On",
            File.ReadAllText(Path.Combine(root, Experiment)), StringComparison.Ordinal);

        var inventory = RepositorySourceInventory.Build(root);
        Assert.True(inventory.Complete, string.Join(", ", inventory.IncompleteReasons));
        var inlineAnalyzerProperties = new Regex(@"(?:[-/](?:p|property):|--property\s+)(?:RunAnalyzers|EnforceCodeStyleInBuild)=", RegexOptions.IgnoreCase);
        var exceptions = new[] { Authority, Accessor, Diagnostic, Experiment }.ToHashSet(StringComparer.Ordinal);
        var routineOptIns = ProductionSources(inventory).Where(path => !exceptions.Contains(path))
            .Where(path => File.ReadLines(Path.Combine(root, path)).Any(line =>
                inlineAnalyzerProperties.IsMatch(line) ||
                line.Contains("BuildAnalyzerArguments.On", StringComparison.Ordinal) ||
                line.Contains("-Mode On", StringComparison.Ordinal) ||
                line.Contains("-AnalyzersOn", StringComparison.Ordinal)));
        Assert.Empty(routineOptIns);
    }

    private static IEnumerable<string> ProductionSources(RepositorySourceInventoryResult inventory) =>
        inventory.Files.Where(path =>
            path is "mcg-orchestrator.cmd" or "mcg-orchestrator.sh" ||
            path.StartsWith("src/", StringComparison.Ordinal) && path.EndsWith(".cs", StringComparison.Ordinal) ||
            path.StartsWith("scripts/", StringComparison.Ordinal) && (Path.GetExtension(path) is ".ps1" or ".psm1"));

    private static IEnumerable<string> FindMissingRoutes(IEnumerable<(string Path, string Route, string Source)> sites) =>
        sites.Where(site => !site.Source.Contains(site.Route, StringComparison.Ordinal)).Select(site => site.Path);

    private static IEnumerable<string> FindMissingArguments(string site, IReadOnlyList<string> arguments, IReadOnlyList<string> expected)
    {
        var invalid = expected.Where(property => arguments.Count(argument => argument == property) != 1).ToArray();
        if (invalid.Length != 0)
            yield return $"{site} must pass exactly one of each property: {string.Join(", ", invalid)}";
    }

    private static string[] ReadPowerShellArguments(string root, string expression)
    {
        var info = new ProcessStartInfo(WorkerShell.Executable)
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[]
        {
            "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command",
            $"$ErrorActionPreference = 'Stop'; Import-Module './{Accessor}'; ConvertTo-Json -InputObject @({expression}) -Compress"
        })
            info.ArgumentList.Add(argument);
        var result = TestChildProcessCapture.Run(info, hangBound: TimeSpan.FromSeconds(60));
        Assert.True(result.ExitCode == 0, result.Stderr);
        return JsonSerializer.Deserialize<string[]>(result.Stdout)!;
    }
}
