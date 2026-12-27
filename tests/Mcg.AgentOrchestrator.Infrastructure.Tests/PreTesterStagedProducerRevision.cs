using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.Orchestration.PreTesterReverseDependencyObservation;

internal sealed class PreTesterStagedProducerRevision : IDisposable
{
    internal string AppOutputDirectory { get; } = InfrastructureTestSupport.CreateTempDirectory();
    internal string Revision { get; } = new('1', 40);
    internal string AppSha256 { get; }

    internal PreTesterStagedProducerRevision()
    {
        try
        {
            var loadedApp = typeof(PreTesterReverseDependencyObservation).Assembly.Location;
            var stagedApp = Path.Combine(AppOutputDirectory, Path.GetFileName(loadedApp));
            File.Copy(loadedApp, stagedApp);
            File.WriteAllText(stagedApp + ".git-head", Revision);
            AppSha256 = Sha256(stagedApp);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose() => Directory.Delete(AppOutputDirectory, recursive: true);
}
