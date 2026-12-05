internal sealed class DeveloperDeferredTestSelectionFixture : IDisposable
{
    internal const string MainProject = "Main.Tests";
    internal const string CliProject = "Cli.Tests";
    internal static readonly DateTime InitialWriteTime = new(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    internal string Root { get; } = Directory.CreateTempSubdirectory("deferred-selection-").FullName;

    internal DeveloperDeferredTestSelectionFixture()
    {
        Write(MainProject, "Main.Tests.csproj", "<Project />");
        Write(CliProject, "Cli.Tests.csproj", "<Project />");
        Write("Core.Tests", "Core.Tests.csproj", "<Project />");
        Write(MainProject, "Nested/Nested.Tests.csproj", "<Project />");
        Write(MainProject, "UniqueTests.cs", "class UniqueTests {}");
        Write(MainProject, "Nested/UniqueTests.cs", "class SameNamedHelper {}");
        Write(CliProject, "UniqueTests.cs", "class CliHelper {}");
        Write(MainProject, "DuplicateTests.cs", "class DuplicateTests {}");
        Write(CliProject, "More/DuplicateTests.cs", "class DuplicateTests {}");
        Write(MainProject, "RepeatedTests.cs", "partial class RepeatedTests {}");
        Write(MainProject, "Nested/RepeatedTests.cs", "partial class RepeatedTests {}");
        Write(MainProject, "PlainHelper.cs", "class PlainHelper {}");
        Write(MainProject, "Nested/AlphaHelper.cs", "class AlphaHelper { [Xunit.Fact] void Runs() {} }");
        Write(MainProject, "BetaHelper.cs", "class BetaHelper { [Xunit.Fact] void Runs() {} }");
        Write(MainProject, "GammaHelper.cs", "class OtherHelper {}");
        Write(MainProject, "bin/MissingTests.cs", "class MissingTests {}");
        Write(MainProject, "obj/MissingTests.cs", "class MissingTests {}");
        for (var index = 0; index < 24; index++)
        {
            Write(MainProject, $"Nested/Support/Support{index}.cs", $"class Support{index} {{}}");
        }
    }

    internal string Write(string project, string relativePath, string text)
    {
        var path = Path.Combine(Root, "tests", project, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, InitialWriteTime);
        return path;
    }

    public void Dispose() => Directory.Delete(Root, recursive: true);
}
