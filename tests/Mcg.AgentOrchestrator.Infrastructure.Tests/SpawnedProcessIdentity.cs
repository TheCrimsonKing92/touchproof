using System.Diagnostics;
using System.Globalization;
using Mcg.AgentOrchestrator.Infrastructure;

internal static class SpawnedProcessIdentity
{
    internal static SpawnProcessIdentity Read(Process process)
    {
        var result = SpawnProcessIdentityReader.ReadForRegistration(process);
        if (!result.Succeeded)
        {
            Assert.Fail($"Could not read the identity of started process {process.Id.ToString(CultureInfo.InvariantCulture)}: {result.Evidence}");
        }

        return result.Identity!;
    }
}
