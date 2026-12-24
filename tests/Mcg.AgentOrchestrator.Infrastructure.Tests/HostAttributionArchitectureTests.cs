using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

[LiveTreeStructural]
public sealed class HostAttributionArchitectureTests
{
    [Fact]
    public void UsesOnlyAccountingReadsAndSamplesEveryFiveSeconds()
    {
        var root = VerifiedRepositoryRoot.Find();
        var forbidden = new Regex(
            @"\b(?:ProcessStartInfo|Process\.Start|ProcessLauncher|HandleListProcessLauncher|StartProcess|CreateProcess\w*|GetProcesses\w*|GetProcessById|EnumProcesses|CreateToolhelp32Snapshot|Process32\w*|PerformanceCounter\w*|Pdh\w*|System\.Management|Management(?:Object|Scope|Class)\w*|WMI)\b",
            RegexOptions.CultureInvariant);
        foreach (var path in new[]
        {
            "Infrastructure/Workspaces/HostAttributionSampler.cs",
            "Infrastructure/Workspaces/HostAttributionReader.cs",
            "Infrastructure/Workspaces/HostAttributionSession.cs",
            "Infrastructure/Workspaces/HostAttributionStore.cs",
            "Infrastructure/Workspaces/HostAttributionTrim.cs",
            "Execution/Processes/ProcessOwnerRegistry.cs",
            "Execution/Processes/ProcessOwnerJobReader.cs"
        })
        {
            var source = File.ReadAllText(Path.Combine(root, "src", "Mcg.AgentOrchestrator." + path));
            var match = forbidden.Match(source);
            Assert.False(match.Success, $"{path} references {match.Value}.");
        }
        Assert.Equal(TimeSpan.FromSeconds(5), HostAttributionSampler.SamplePeriod);
    }
}
