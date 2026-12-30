using Mcg.AgentOrchestrator.Core;
using Xunit;

// Parallel-safe: normalization uses only the supplied string.
public sealed class RepositoryPathTests
{
    [Theory]
    [InlineData(".github/workflows/x.yml", ".github/workflows/x.yml")]
    [InlineData(".editorconfig", ".editorconfig")]
    [InlineData("./a/b", "a/b")]
    [InlineData("././a", "a")]
    [InlineData("/././/folder", "folder")]
    [InlineData(@".\src\X.cs", "src/X.cs")]
    [InlineData(@"src\Mcg\File.cs", "src/Mcg/File.cs")]
    [InlineData("  src/a.cs  ", "src/a.cs")]
    [InlineData("Src/MixedCase/File.CS", "Src/MixedCase/File.CS")]
    [InlineData("src/clean/path.cs", "src/clean/path.cs")]
    [InlineData("../file", "../file")]
    [InlineData("a/../file", "a/../file")]
    [InlineData("a//./file", "a//./file")]
    [InlineData(".", ".")]
    [InlineData("   ", "")]
    [InlineData("", "")]
    public void Normalize_RepositoryPath_PreservesNamesAndInternalSegments(string path, string expected)
    {
        Assert.Equal(expected, RepositoryPath.Normalize(path));
    }

    [Fact]
    public void Normalize_Null_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => RepositoryPath.Normalize(null!));
    }
}
