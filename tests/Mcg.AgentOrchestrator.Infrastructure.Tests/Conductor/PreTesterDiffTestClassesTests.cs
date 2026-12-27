using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// The repository and git configuration used by the fixture are scoped to its temporary directory.
public sealed class PreTesterDiffTestClassesTests
{
    [Fact]
    public void CandidateDiffUsesAddedModifiedAndMovedFilesAndAllTheirTestClasses()
    {
        var root = ConductorDriverFixture.CreateTempDirectory();
        try
        {
            Git(root, "init", "--template=");
            const string project = "tests/Example.Tests";
            Directory.CreateDirectory(Path.Combine(root, project));
            Write(root, $"{project}/Example.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write(root, $"{project}/Changed.cs", "public class ChangedTests { [Xunit.Fact] public void Runs() {} }");
            Write(root, $"{project}/Before.cs", "public class MovedTests { [Xunit.Fact] public void Runs() {} }");
            Write(root, $"{project}/Deleted.cs", "public class DeletedTests { [Xunit.Fact] public void Runs() {} }");
            Write(root, $"{project}/Unchanged.cs", "public class UnchangedTests { [Xunit.Fact] public void Runs() {} }");
            var baseline = Commit(root, "base");

            Write(root, $"{project}/Changed.cs", "public class ChangedTests { [Xunit.Fact] public void RunsAgain() {} }");
            Write(root, $"{project}/Added.cs", """
                using Check = Xunit.FactAttribute;
                public class AddedTests { [Check] public void Runs() {} }
                public class SecondTests { [Xunit.Theory] public void Runs() {} }
                namespace Helpers { public class AddedTests { [System.Obsolete] public void Help() {} } }
                public class FixtureHelper { public void Help() {} }
                """);
            File.Move(Path.Combine(root, $"{project}/Before.cs"), Path.Combine(root, $"{project}/After.cs"));
            File.Delete(Path.Combine(root, $"{project}/Deleted.cs"));
            var candidate = Commit(root, "candidate");

            Assert.Equal(new FindingEvidenceSelection[]
            {
                new("Example.Tests", "AddedTests"), new("Example.Tests", "ChangedTests"),
                new("Example.Tests", "MovedTests"), new("Example.Tests", "SecondTests")
            }, PreTesterDiffTestClasses.Read(root, baseline, candidate));
            Assert.Throws<IOException>(() => PreTesterDiffTestClasses.Read(root, new string('a', 40), candidate));

            Write(root, $"{project}/Added.cs", "public class ReplacedTests { [Xunit.Fact] public void Runs() {} }");
            Assert.Throws<IOException>(() => PreTesterDiffTestClasses.Read(root, baseline, candidate));
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(root);
        }
    }

    [Fact]
    public void SameNamedClassesKeepTheirConfiguredExtractedProjectOwners()
    {
        var root = ConductorDriverFixture.CreateTempDirectory();
        try
        {
            Git(root, "init", "--template=");
            const string umbrella = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests";
            const string cli = $"{umbrella}/Cli/Mcg.AgentOrchestrator.Infrastructure.Cli.Tests.csproj";
            const string acceptance = $"{umbrella}/Acceptance/Mcg.AgentOrchestrator.Infrastructure.Acceptance.Tests.csproj";
            Directory.CreateDirectory(Path.Combine(root, umbrella, "Cli"));
            Directory.CreateDirectory(Path.Combine(root, umbrella, "Acceptance"));
            foreach (var project in new[] { $"{umbrella}/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj", cli, acceptance })
                Write(root, project, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            var baseline = Commit(root, "base");
            const string test = "public class SharedTests { [Xunit.Fact] public void Runs() {} }";
            Write(root, $"{umbrella}/Cli/SharedTests.cs", test);
            Write(root, $"{umbrella}/Acceptance/SharedTests.cs", test);
            var candidate = Commit(root, "candidate");
            var settings = new AcceptanceGateEngineSettings
            {
                MtpInvocations = [new() { Project = cli }, new() { Project = acceptance }]
            };

            var selections = PreTesterDiffTestClasses.Read(root, baseline, candidate, settings);
            var normalized = DeveloperDeferredTestSelectionNormalization.Normalize(new(selections, []), settings);

            Assert.Empty(normalized.NotRun);
            Assert.Equal(new FindingEvidenceSelection[]
            {
                new("Infrastructure.Acceptance.Tests", "SharedTests"),
                new("Infrastructure.Cli.Tests", "SharedTests")
            }, normalized.Selections);
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(root);
        }
    }

    [Fact]
    public void IgnoredGlobalAliasCannotOverrideCandidateTestAttributes()
    {
        var root = ConductorDriverFixture.CreateTempDirectory();
        try
        {
            Git(root, "init", "--template=");
            const string project = "tests/Example.Tests";
            const string ignoredAlias = $"{project}/artifacts/IgnoredAlias.cs";
            Directory.CreateDirectory(Path.Combine(root, project, "artifacts"));
            Write(root, ".gitignore", "artifacts/\n");
            Write(root, $"{project}/Example.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write(root, $"{project}/Alias.cs", "global using Check = Xunit.FactAttribute;");
            var baseline = Commit(root, "base");
            Write(root, $"{project}/AliasedTests.cs", "public class AliasedTests { [Check] public void Runs() {} }");
            var candidate = Commit(root, "candidate");
            Write(root, ignoredAlias, "global using Check = Xunit.TheoryAttribute;");
            Assert.Equal(ignoredAlias, Git(root, "check-ignore", "--", ignoredAlias).Trim());

            var selected = PreTesterDiffTestClasses.Read(root, baseline, candidate);

            Assert.Equal(new FindingEvidenceSelection("Example.Tests", "AliasedTests"), Assert.Single(selected));
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(root);
        }
    }

    [Fact]
    public void HiddenWorktreeEditsCannotReplaceCandidateClassOrGlobalAlias()
    {
        var root = ConductorDriverFixture.CreateTempDirectory();
        try
        {
            Git(root, "init", "--template=");
            const string project = "tests/Example.Tests";
            const string alias = $"{project}/Alias.cs";
            const string source = $"{project}/CandidateTests.cs";
            Directory.CreateDirectory(Path.Combine(root, project));
            Write(root, $"{project}/Example.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write(root, alias, "global using Check = Xunit.FactAttribute;");
            var baseline = Commit(root, "base");
            Write(root, source, "public class CandidateTests { [Check] public void Runs() {} }");
            var candidate = Commit(root, "candidate");
            Git(root, "update-index", "--assume-unchanged", "--", alias, source);
            Write(root, source, "public class WorktreeTests { [Xunit.Fact] public void Runs() {} }");
            Write(root, alias, "global using Check = System.ObsoleteAttribute;");
            Assert.Empty(Git(root, "status", "--porcelain=v2"));

            var selected = PreTesterDiffTestClasses.Read(root, baseline, candidate);

            Assert.Equal(new FindingEvidenceSelection("Example.Tests", "CandidateTests"), Assert.Single(selected));
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(root);
        }
    }

    internal static void Write(string root, string path, string content) =>
        File.WriteAllText(Path.Combine(root, path), content);

    internal static string Commit(string root, string message)
    {
        Git(root, "add", "-A");
        Git(root, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.test",
            "-c", "commit.gpgsign=false", "commit", "-m", message);
        return Git(root, "rev-parse", "HEAD").Trim();
    }

    internal static string Git(string root, params string[] args)
    {
        var result = GitCli.RunForRepository(root, args);
        Assert.True(result.Succeeded && !result.DrainTimedOut, result.Error);
        return result.Output;
    }
}
