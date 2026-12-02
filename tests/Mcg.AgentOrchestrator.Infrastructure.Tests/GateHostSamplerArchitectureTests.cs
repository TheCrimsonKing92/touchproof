using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

[LiveTreeStructural]
public sealed class GateHostSamplerArchitectureTests
{
    [Fact]
    public void SamplerLivesInItsOwnFileAndUsesNoLaunchingOrEnumeratingProbe()
    {
        var directory = Path.Combine(VerifiedRepositoryRoot.Find(), "src", "Mcg.AgentOrchestrator.Infrastructure", "Workspaces");
        var sampler = Path.Combine(directory, "GateHostSampler.cs");
        var ledger = Path.Combine(directory, "GateHostSampleLedger.cs");
        var forbidden = new Regex(
            @"\b(?:ProcessStartInfo|Process|ProcessLauncher|HandleListProcessLauncher|OwnedProcessGroup|StartProcess|CreateProcess\w*|GetProcesses\w*|GetProcessById|EnumProcesses|NtQuerySystemInformation|CreateToolhelp32Snapshot|Process32\w*|PerformanceCounter\w*|Pdh\w*|System\.Management|Management(?:Object|Scope|Class)\w*|WMI|GateHostHealthProbe)\b",
            RegexOptions.CultureInvariant);
        foreach (var file in new[] { sampler, ledger })
        {
            var match = forbidden.Match(File.ReadAllText(file));
            Assert.False(match.Success, $"{Path.GetFileName(file)} references {match.Value}.");
        }

        var declaration = new Regex(@"\b(?:class|struct|record)\s+GateHostSampler\b", RegexOptions.CultureInvariant);
        var declaringFile = Assert.Single(Directory.EnumerateFiles(directory, "*.cs")
            .Where(file => File.ReadLines(file).Any(declaration.IsMatch)));
        Assert.Equal(sampler, declaringFile);
        Assert.Matches(@"\binternal sealed class GateHostSampler\b", File.ReadAllText(sampler));
    }
}
