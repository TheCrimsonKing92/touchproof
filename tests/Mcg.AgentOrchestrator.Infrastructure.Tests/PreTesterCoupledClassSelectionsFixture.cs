using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using System.Reflection;

internal sealed class PreTesterCoupledClassSelectionsFixture : IDisposable
{
    internal const string Project = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj";
    internal const string OldSource = "src/Mcg.AgentOrchestrator.Core/OldContract.cs";
    internal const string Source = "src/Mcg.AgentOrchestrator.Core/NewContract.cs";
    internal string Root { get; }
    internal AcceptanceGateEngineSettings Settings { get; } = AcceptanceGateEngineSettings.Parse("""
        { "checks": [
          { "name": "infra", "type": "dotnet-test", "project": "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj" },
          { "name": "core", "type": "dotnet-test", "project": "tests/Mcg.AgentOrchestrator.Core.Tests/Mcg.AgentOrchestrator.Core.Tests.csproj" }
        ] }
        """);
    internal PreTesterCoupledClassSelectionsFixture(string? root = null)
    {
        Root = root ?? ConductorDriverFixture.CreateTempDirectory();
        Write(".git", "gitdir: fixture");
        Write("Mcg.AgentOrchestrator.sln", "");
        Write("src/Mcg.AgentOrchestrator.Core/Mcg.AgentOrchestrator.Core.csproj", "<Project />");
        Write(Project, """
            <Project><ItemGroup><ProjectReference Include="../../src/Mcg.AgentOrchestrator.Core/Mcg.AgentOrchestrator.Core.csproj" /></ItemGroup></Project>
            """);
        Write("tests/Mcg.AgentOrchestrator.Core.Tests/Mcg.AgentOrchestrator.Core.Tests.csproj", "<Project />");
    }
    internal void Test(string name, string? dependency = null, string prefix = "") =>
        Write("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/" + name + ".cs", prefix + " public class " + name +
            " { [Fact] public void Works() { " + (dependency is null ? "" : "_ = new " + dependency + "();") + " } }");
    internal void Write(string path, string text)
    {
        var target = Path.Combine(Root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, text);
    }
    internal (IReadOnlyList<FindingEvidenceSelection> Selections,
        IReadOnlyList<PreTesterChangedFileGuardClasses.Provenance> Provenance) Select(params string[] paths) =>
        PreTesterCoupledClassSelections.Select(Root, paths, Settings, _ => { });
    public void Dispose() => SharedTestSupport.RemoveTempDirectory(Root);
}
