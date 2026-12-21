using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

[LiveTreeStructural]
public sealed class BuildLaunchAnalyzerInventoryTests
{
    private const string Authority = "src/Mcg.AgentOrchestrator.Execution/Processes/BuildAnalyzerArguments.cs";
    private const string Accessor = "scripts/BuildAnalyzerArguments.psm1";
    private const string Diagnostic = "scripts/Invoke-WorkerBuildDiagnostic.ps1";
    private const string Experiment = "scripts/CompilerCapExperiment.psm1";
    private const string IsolatedRunner = "scripts/Invoke-IsolatedDotnet.ps1";

    private static readonly (string Path, string Route)[] PowerShellRoutes =
    [
        ("scripts/Invoke-WorkerBuildCheck.ps1", ") + @(Get-BuildAnalyzerArguments)"),
        ("scripts/WorkerBuildReceipt.psm1", "@(Get-BuildAnalyzerArguments)"),
        ("scripts/executor/tools/Invoke-ExecutorLane.ps1", "Invoke-WorkerBuildDiagnostic.ps1"),
        ("scripts/MtpTestRunner.psm1", "$arguments += $analyzerArguments"),
        (Diagnostic, "Add-BuildAnalyzerArguments -Arguments $Arguments -Mode $mode"),
        ("scripts/WorkerBuildScopeToolCache.ps1", "'-getProperty:NETCoreSdkPortableRuntimeIdentifier' @analyzerArguments"),
        ("scripts/Invoke-OrchestratorSqliteTool.ps1", "-p:McgIsolatedArtifactsPath= @analyzerArguments"),
        ("scripts/OrchestratorAutoResume.Install.psm1", "--verbosity quiet @analyzerArguments"),
        ("scripts/Set-OrchestratorGoalStatus.ps1", "@analyzerArguments -- set-goal-status"),
        ("scripts/publish-headless.ps1", "-o $Output @analyzerArguments"),
        ("scripts/publish-windows.ps1", "-o $Output @analyzerArguments")
    ];

    private static readonly (string Path, string Operation)[] PowerShellLaunches =
    [
        (IsolatedRunner, "@buildarguments"),
        (IsolatedRunner, "@commandarguments"),
        (IsolatedRunner, "focused build"), // S12 supplement: -FocusedTest builds via Invoke-FocusedChildProcess.
        ("scripts/Invoke-WorkerBuildCheck.ps1", "@buildarguments"),
        ("scripts/Invoke-WorkerBuildCheck.ps1", "build"),
        ("scripts/Invoke-OrchestratorSqliteTool.ps1", "build"),
        ("scripts/WorkerBuildScopeToolCache.ps1", "build"),
        ("scripts/publish-windows.ps1", "publish"),
        ("scripts/publish-headless.ps1", "publish"),
        ("scripts/OrchestratorAutoResume.Install.psm1", "publish"),
        ("scripts/Set-OrchestratorGoalStatus.ps1", "run"),
        // These splats run already-built DLLs.
        ("scripts/Invoke-OrchestratorCommand.ps1", "@nativearguments"),
        ("scripts/Start-OrchestratorCommand.ps1", "@nativearguments")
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
    public void NestedIsolatedTestBuilds_CarrySharedAnalyzersOff()
    {
        var root = VerifiedRepositoryRoot.Find();
        (string Path, string Start, string End, string Route)[] builds =
        [
            ("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/MtpTestRunnerScriptTests.cs",
                "public static void RunManagedProjectContract(", "diagnostics.RunPhase(\"build\", buildStartInfo)",
                @"(?m)^\s*foreach \(var argument in BuildAnalyzerArguments\.Off\)\s*\{\s*buildStartInfo\.ArgumentList\.Add\(argument\);\s*\}"),
            ("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/PreTesterResolverCorpusTests.cs",
                "ReplayBuild StageApp(", "var app = Path.Combine(stage,",
                """(?m)^\s*Dotnet\(checkout, root,\s*\[\s*"build",[^\]]*^\s*\.\.\s*BuildAnalyzerArguments\.Off\s*\]\);""")
        ];

        foreach (var (path, start, end, route) in builds)
        {
            var source = File.ReadAllText(Path.Combine(root, path));
            var startIndex = source.IndexOf(start, StringComparison.Ordinal);
            Assert.True(startIndex >= 0, $"{path}: missing build start anchor '{start}'");
            var endIndex = source.IndexOf(end, startIndex + start.Length, StringComparison.Ordinal);
            Assert.True(endIndex >= 0, $"{path}: missing build end anchor '{end}'");

            var build = source[startIndex..endIndex];
            Assert.Null(FindNestedAnalyzerArgumentFailure(path, build, route));
            var withoutSharedArguments = build.Replace("BuildAnalyzerArguments.Off", "", StringComparison.Ordinal);
            Assert.Equal($"{path}: missing analyzer-off arguments",
                FindNestedAnalyzerArgumentFailure(path, withoutSharedArguments, route));
        }
    }

    private static string? FindNestedAnalyzerArgumentFailure(string path, string build, string route)
    {
        if (!Regex.IsMatch(build, route))
            return $"{path}: missing analyzer-off arguments";
        if (Regex.Matches(build, @"\bBuildAnalyzerArguments\.Off\b").Count != 1 ||
            Regex.IsMatch(build, @"(?:RunAnalyzers|EnforceCodeStyleInBuild)\s*=", RegexOptions.IgnoreCase))
            return $"{path}: expected exactly one shared analyzer-off argument list";
        return null;
    }

    [Fact]
    public void ScriptAndLauncherSites_ReferenceSharedSource()
    {
        var root = VerifiedRepositoryRoot.Find();
        Assert.Contains("%ANALYZER_ARGS%", File.ReadAllLines(Path.Combine(root, "mcg-orchestrator.cmd"))
            .Single(line => line.TrimStart().StartsWith("call \"%DOTNET_HOST%\" build ", StringComparison.OrdinalIgnoreCase)),
            StringComparison.Ordinal);
        Assert.Contains("\"${ANALYZER_PROPERTIES[@]}\"", File.ReadAllLines(Path.Combine(root, "mcg-orchestrator.sh"))
            .Single(line => line.TrimStart().StartsWith("dotnet build ", StringComparison.Ordinal)), StringComparison.Ordinal);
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
        const string unwired = "scripts/UnwiredBuild.ps1";
        const string spoofed = "scripts/publish-windows.ps1";
        var root = VerifiedRepositoryRoot.Find();
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var unwiredFile = Path.Combine(directory.FullName, "UnwiredBuild.ps1");
            File.WriteAllText(unwiredFile, """
                $arguments = @('build', 'Fixture.csproj')
                & dotnet @arguments
                """);
            var spoofedFile = Path.Combine(directory.FullName, "publish-windows.ps1");
            File.WriteAllText(spoofedFile, """
                # dotnet publish $project -o $Output @analyzerArguments
                dotnet publish $project -o $Output
                """);

            var inventory = RepositorySourceInventory.Build(root);
            Assert.True(inventory.Complete, string.Join(", ", inventory.IncompleteReasons));
            var failures = AuditPowerShellBuilds(root, inventory, (unwired, unwiredFile), (spoofed, spoofedFile));
            Assert.Equal(new[]
            {
                $"{unwired}:2: unlisted launch @arguments",
                $"{spoofed}: missing analyzer route"
            }, failures);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void Audit_NegativeControl_NamesFocusedBuildOmittingSharedSource()
    {
        var root = VerifiedRepositoryRoot.Find();
        var inventory = RepositorySourceInventory.Build(root);
        Assert.True(inventory.Complete, string.Join(", ", inventory.IncompleteReasons));
        var source = File.ReadAllText(Path.Combine(root, IsolatedRunner));
        const string analyzerAssignment = "$buildArguments = @(Add-BuildAnalyzerArguments -Arguments $buildArguments)";
        var focusedMode = source.IndexOf("function Invoke-FocusedTestMode", StringComparison.Ordinal);
        Assert.True(focusedMode >= 0);
        var assignment = source.IndexOf(analyzerAssignment, focusedMode, StringComparison.Ordinal);
        var launch = source.IndexOf("$build = Invoke-FocusedChildProcess", focusedMode, StringComparison.Ordinal);
        Assert.True(assignment >= 0 && assignment < launch, "Expected the shared analyzer assignment before the focused build launch.");

        var fixture = Path.GetTempFileName();
        try
        {
            File.WriteAllText(fixture, source.Remove(assignment, analyzerAssignment.Length));
            Assert.Equal(new[] { $"{IsolatedRunner}: missing analyzer route for focused build" },
                AuditPowerShellBuilds(root, inventory, (IsolatedRunner, fixture)));
        }
        finally
        {
            File.Delete(fixture);
        }
    }

    [Fact]
    public void Discovery_EveryBuildLaunchIsInventoried()
    {
        var root = VerifiedRepositoryRoot.Find();
        var inventory = RepositorySourceInventory.Build(root);
        Assert.True(inventory.Complete, string.Join(", ", inventory.IncompleteReasons));
        Assert.Empty(AuditPowerShellBuilds(root, inventory));
        var directLaunch = new Regex("""["']dotnet["']\s*,\s*["'](?:build|msbuild)["']\s*[,}\]]""", RegexOptions.IgnoreCase);
        string[] csharpSites =
        [
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceCheckCommandBuilder.cs",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceVerifier.DotnetBuildPhase.cs",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/DotnetBaseBuildCacheIdentity.cs" // evaluation only
        ];
        var unlisted = ProductionSources(inventory)
            .Where(path => path.EndsWith(".cs", StringComparison.Ordinal) && !csharpSites.Contains(path, StringComparer.Ordinal))
            .Where(path => File.ReadLines(Path.Combine(root, path)).Any(directLaunch.IsMatch))
            .ToArray();
        Assert.Empty(unlisted);
    }

    [Theory]
    [InlineData("test")]
    [InlineData("build")]
    public void IsolatedRunner_PassesSharedArgumentsToDotnet(string verb)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var root = VerifiedRepositoryRoot.Find();
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var info = CreatePowerShellStartInfo(directory.CreateSubdirectory("work").FullName);
            info.Environment["MCG_DOTNET_ISOLATED_ROOT"] = Path.Combine(directory.FullName, "isolated");
            info.Environment["TEMP"] = directory.FullName;
            info.Environment["TMP"] = directory.FullName;
            info.Environment.Remove("MCG_ORCHESTRATOR_WORKER_DISPATCH");
            info.Environment["INVENTORY_ISOLATED_RUNNER"] = Path.Combine(root, IsolatedRunner);
            info.Environment["INVENTORY_DOTNET_VERB"] = verb;
            var arguments = ReadPowerShellJson<string[]>(info, """
                $ErrorActionPreference = 'Stop'
                function dotnet {
                    $global:inventoryCapturedArguments = [string[]]$args
                    throw 'inventory captured dotnet arguments'
                }
                try {
                    $null = & $env:INVENTORY_ISOLATED_RUNNER $env:INVENTORY_DOTNET_VERB Fixture.Tests.csproj
                } catch {
                    if ($_.Exception.Message -cne 'inventory captured dotnet arguments') { throw }
                }
                ConvertTo-Json -InputObject $global:inventoryCapturedArguments -Compress
                """);
            Assert.Equal(new[] { "build", "Fixture.Tests.csproj" }, arguments.Take(2));
            Assert.Empty(FindMissingArguments($"{IsolatedRunner} {verb}", arguments, BuildAnalyzerArguments.Off));
            Assert.DoesNotContain(arguments, argument => BuildAnalyzerArguments.On.Contains(argument));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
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

    private sealed record ScriptSource(string Path, string File, string[] Routes);
    private sealed record ScriptLaunch(string Path, string Operation, int Line);
    private sealed record ScriptAudit(ScriptLaunch[] Launches, string[] MissingRoutes);

    private static string[] AuditPowerShellBuilds(string root, RepositorySourceInventoryResult inventory,
        params (string Path, string File)[] fixtures)
    {
        var files = ProductionSources(inventory)
            .Where(path => Path.GetExtension(path) is ".ps1" or ".psm1")
            .ToDictionary(path => path, path => Path.Combine(root, path), StringComparer.Ordinal);
        foreach (var fixture in fixtures)
            files[fixture.Path] = fixture.File;

        var missingScripts = PowerShellRoutes.Where(site => !files.ContainsKey(site.Path))
            .Select(site => $"{site.Path}: missing script");
        var sources = files.Select(file => new ScriptSource(file.Key, file.Value,
            PowerShellRoutes.Where(site => site.Path == file.Key).Select(site => site.Route).ToArray()));
        var manifest = Path.GetTempFileName();
        try
        {
            File.WriteAllText(manifest, JsonSerializer.Serialize(sources));
            var info = CreatePowerShellStartInfo(root);
            info.Environment["INVENTORY_SOURCE_MANIFEST"] = manifest;
            var audit = ReadPowerShellJson<ScriptAudit>(info, PowerShellSourceAudit);
            var expected = PowerShellLaunches.ToHashSet();
            var unlisted = audit.Launches.Where(launch => !expected.Remove((launch.Path, launch.Operation)))
                .Select(launch => $"{launch.Path}:{launch.Line}: unlisted launch {launch.Operation}").ToArray();
            return [.. unlisted, .. expected.Select(site => $"{site.Path}: missing launch {site.Operation}"),
                .. missingScripts, .. audit.MissingRoutes];
        }
        finally
        {
            File.Delete(manifest);
        }
    }

    private const string PowerShellSourceAudit = """
        $ErrorActionPreference = 'Stop'
        $sources = ConvertFrom-Json ([IO.File]::ReadAllText($env:INVENTORY_SOURCE_MANIFEST))
        $missingRoutes = [System.Collections.Generic.List[string]]::new()
        $launches = @(
            foreach ($source in $sources) {
                $tokens = $null
                $errors = $null
                $ast = [System.Management.Automation.Language.Parser]::ParseFile($source.File, [ref]$tokens, [ref]$errors)
                if ($errors) { throw "$($source.Path): $($errors[0].Message)" }
                foreach ($command in $ast.FindAll({
                    param($node)
                    $node -is [System.Management.Automation.Language.CommandAst] -and $node.CommandElements.Count -gt 1 -and
                        ($node.GetCommandName() -in 'dotnet', 'dotnet.exe', 'Invoke-FocusedChildProcess' -or $node.CommandElements[0].Extent.Text -in '$dotnetHost', '$dotnetPath')
                }, $true)) {
                    if ($command.GetCommandName() -eq 'Invoke-FocusedChildProcess') {
                        $elements = $command.CommandElements
                        $parameters = @{}
                        for ($index = 1; $index -lt $elements.Count - 1; $index++) {
                            if ($elements[$index] -is [System.Management.Automation.Language.CommandParameterAst]) {
                                $parameters[$elements[$index].ParameterName] = $elements[$index + 1]
                            }
                        }
                        if ($parameters.FileName.Value -eq 'dotnet' -and $parameters.ProcessArguments.Extent.Text -eq '$buildArguments') {
                            @{ Path = $source.Path; Operation = 'focused build'; Line = $command.Extent.StartLineNumber }
                            # Follow the argument variable within the block that starts the build.
                            $buildStatement = $command.Parent.Parent
                            $argumentAssignment = $buildStatement.Parent.Statements | Where-Object {
                                $_ -is [System.Management.Automation.Language.AssignmentStatementAst] -and
                                    $_.Left.Extent.Text -eq '$buildArguments' -and
                                    $_.Extent.StartOffset -lt $buildStatement.Extent.StartOffset
                            } | Select-Object -Last 1
                            if ($argumentAssignment.Right.Extent.Text -cne '@(Add-BuildAnalyzerArguments -Arguments $buildArguments)') {
                                $missingRoutes.Add("$($source.Path): missing analyzer route for focused build")
                            }
                        }
                        continue
                    }
                    $first = $command.CommandElements[1]
                    $operation = if ($first -is [System.Management.Automation.Language.StringConstantExpressionAst]) {
                        $first.Value
                    } else {
                        $first.Extent.Text
                    }
                    if ($operation -match '^(build|publish|run|test|msbuild|pack|@\w+)$') {
                        @{ Path = $source.Path; Operation = $operation.ToLowerInvariant(); Line = $command.Extent.StartLineNumber }
                    }
                }
                if ($source.Routes.Count -gt 0) {
                    $code = $ast.Extent.Text
                    for ($index = $tokens.Count - 1; $index -ge 0; $index--) {
                        $token = $tokens[$index]
                        if ($token.Kind -eq 'Comment') {
                            $extent = $token.Extent
                            $code = $code.Remove($extent.StartOffset, $extent.EndOffset - $extent.StartOffset)
                        }
                    }
                    foreach ($route in $source.Routes) {
                        if (-not $code.Contains($route)) { $missingRoutes.Add("$($source.Path): missing analyzer route") }
                    }
                }
            }
        )
        ConvertTo-Json -InputObject @{ Launches = $launches; MissingRoutes = $missingRoutes.ToArray() } -Depth 4 -Compress
        """;

    private static IEnumerable<string> FindMissingArguments(string site, IReadOnlyList<string> arguments, IReadOnlyList<string> expected)
    {
        var invalid = expected.Where(property => arguments.Count(argument => argument == property) != 1).ToArray();
        if (invalid.Length != 0)
            yield return $"{site} must pass exactly one of each property: {string.Join(", ", invalid)}";
    }

    private static string[] ReadPowerShellArguments(string root, string expression) =>
        ReadPowerShellJson<string[]>(CreatePowerShellStartInfo(root),
            $"$ErrorActionPreference = 'Stop'; Import-Module './{Accessor}'; ConvertTo-Json -InputObject @({expression}) -Compress");

    private static ProcessStartInfo CreatePowerShellStartInfo(string directory) =>
        new(WorkerShell.Executable)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

    private static T ReadPowerShellJson<T>(ProcessStartInfo info, string command)
    {
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", command })
            info.ArgumentList.Add(argument);
        var result = TestChildProcessCapture.Run(info, hangBound: TimeSpan.FromSeconds(60));
        Assert.True(result.ExitCode == 0, result.Stderr);
        return JsonSerializer.Deserialize<T>(result.Stdout)!;
    }
}
