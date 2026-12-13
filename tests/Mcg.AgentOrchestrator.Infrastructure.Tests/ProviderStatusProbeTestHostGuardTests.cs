using System.Diagnostics;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe. Each App and its fixture launcher use private directories and child environment.
public sealed class ProviderStatusProbeTestHostGuardTests
{
    [Theory]
    [InlineData("codex-cli")]
    [InlineData("claude-cli")]
    public async Task RealAdapterWithoutRunnerFaultsNamingSeam(string profileName)
    {
        var directory = Directory.CreateTempSubdirectory("mcg-test-host-probe-").FullName;
        try
        {
            var marker = Path.Combine(directory, "status-started");
            var launcher = Path.Combine(directory, OperatingSystem.IsWindows() ? "status.cmd" : "status");
            if (OperatingSystem.IsWindows())
            {
                await File.WriteAllTextAsync(launcher, "@echo started> \"%~dp0status-started\"\r\n");
            }
            else
            {
                await File.WriteAllTextAsync(launcher, "#!/bin/sh\nprintf started > status-started\n");
                File.SetUnixFileMode(launcher, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
            var lookedUp = false;
            var adapter = new ProviderConnectionStatusAdapters(directory, locate: _ =>
            {
                lookedUp = true;
                return launcher;
            });
            var profile = WorkerProfileCatalog.Default().GetRequired(profileName);

            var error = await Assert.ThrowsAsync<ProviderCliTestHostLaunchException>(() => adapter.CheckAsync(profile));

            Assert.Contains(nameof(ProviderConnectionStatusAdapters), error.Message);
            Assert.Contains("'run'", error.Message);
            Assert.False(lookedUp);
            Assert.False(File.Exists(marker));
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(directory);
        }
    }

    [Fact]
    public async Task RelocatedAppWithoutRunnerFaultsNamingSeam()
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = Directory.CreateTempSubdirectory("mcg-relocated-status-");
        try
        {
            var appAssembly = typeof(CliArgumentParser).Assembly.Location;
            var appSource = Path.GetDirectoryName(appAssembly)!;
            var app = fixture.CreateSubdirectory("app").FullName;
            var workspace = fixture.CreateSubdirectory("workspace").FullName;
            var tools = fixture.CreateSubdirectory("tools").FullName;
            const string testPlatform = "Microsoft.Testing.Platform.dll";

            foreach (var source in Directory.EnumerateFiles(appSource, "*.dll"))
            {
                var name = Path.GetFileName(source);
                if (name != testPlatform) File.Copy(source, Path.Combine(app, name));
            }
            foreach (var extension in new[] { ".deps.json", ".runtimeconfig.json" })
            {
                var source = Path.ChangeExtension(appAssembly, extension);
                File.Copy(source, Path.Combine(app, Path.GetFileName(source)));
            }
            var runtimes = Path.Combine(appSource, "runtimes");
            if (Directory.Exists(runtimes))
            {
                foreach (var source in Directory.EnumerateFiles(runtimes, "*", SearchOption.AllDirectories))
                {
                    var target = Path.Combine(app, Path.GetRelativePath(appSource, source));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(source, target);
                }
            }
            Assert.False(File.Exists(Path.Combine(app, testPlatform)));

            var marker = Path.Combine(workspace, "status-started");
            File.WriteAllText(Path.Combine(tools, "codex.ps1"), "'started' | Set-Content -LiteralPath 'status-started'");
            var start = new ProcessStartInfo(HandleListProcessLauncher.ResolveApplication("dotnet.exe"))
            {
                WorkingDirectory = workspace,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add(Path.Combine(app, Path.GetFileName(appAssembly)));
            foreach (var argument in new[] { "provider-connections", "check", "--profile", "codex-cli" })
                start.ArgumentList.Add(argument);
            start.Environment["PATH"] = tools;
            start.Environment["MCG_ORCHESTRATOR_REPOSITORY_ROOT"] = workspace;
            DotnetChildProfileEnvironment.Apply(start.Environment);

            var result = await CliChildProcessRunner.RunAsync(start);

            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("Inject the ProviderConnectionStatusAdapters 'run' delegate.", result.StandardError);
            Assert.False(File.Exists(marker));
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(fixture.FullName);
        }
    }
}
