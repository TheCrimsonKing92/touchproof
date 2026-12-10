// Parallel-safe: reads repository data and uses in-memory fixtures.
using System.Globalization;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

public sealed class AtomicFileGuardTests
{
    private const string BaselinePath =
        "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/AtomicFileReplaceBaseline.txt";
    private const string HelperPath = "src/Mcg.AgentOrchestrator.Core/Application/AtomicFile.cs";
    private const string HelperType = "Mcg.AgentOrchestrator.Core.AtomicFile";
    private const string FixturePath = "src/Fixture.cs";
    private const string OverwritingMove = """File.Move("temp", "target", overwrite: true);""";
    private static readonly SyntaxTree GlobalUsings = CSharpSyntaxTree.ParseText("""
        global using System;
        global using System.Collections.Generic;
        global using System.IO;
        global using System.Linq;
        global using System.Net.Http;
        global using System.Threading;
        global using System.Threading.Tasks;
        """);

    [Fact]
    public void Overwriting_move_outside_helper_is_reported() =>
        Assert.Equal($"Unlisted: {FixturePath} (1)", Assert.Single(Validate(ScanFixture(OverwritingMove), [])));

    [Fact]
    public void Same_call_inside_helper_is_not_reported()
    {
        var source = $"namespace Mcg.AgentOrchestrator.Core; static class AtomicFile {{ static void Run() {{ {OverwritingMove} }} }}";
        Assert.Empty(Validate(Scan([(HelperPath, source)]), []));
        Assert.Equal(1, Scan([(FixturePath, source)])[FixturePath]);
        Assert.Equal(1, Scan([(HelperPath, source.Replace("class AtomicFile", "class Other", StringComparison.Ordinal))])[HelperPath]);
    }

    [Fact]
    public void Baselined_file_at_its_count_is_not_reported() =>
        Assert.Empty(Validate(ScanFixture(OverwritingMove), [$"{FixturePath}|1"]));

    [Fact]
    public void Baselined_file_with_one_extra_call_is_reported() =>
        Assert.Equal($"Excess: {FixturePath} has 2, baseline has 1",
            Assert.Single(Validate(ScanFixture(OverwritingMove + OverwritingMove), [$"{FixturePath}|1"])));

    [Fact]
    public void Baseline_entry_above_file_count_is_reported_as_stale() =>
        Assert.Equal($"Stale: {FixturePath} has 1, baseline has 2",
            Assert.Single(Validate(ScanFixture(OverwritingMove), [$"{FixturePath}|2"])));

    [Fact]
    public void Scan_resolves_aliases_static_imports_and_constants()
    {
        const string source = """
            using DiskFile = System.IO.File;
            using static System.IO.File;
            namespace Fixture;
            static class Calls
            {
                static void Run(bool overwrite)
                {
                    const bool Always = true;
                    DiskFile.Move("temp", "target", Always);
                    Move(overwrite: !false, destFileName: "target", sourceFileName: "temp");
                    global::System.IO.File.Replace("temp", "target", null);
                    DiskFile.Replace("temp", "target", null, true);
                    DiskFile.Move("temp", "target");
                    DiskFile.Move("temp", "target", false);
                    DiskFile.Move("temp", "target", overwrite);
                    File.Replace("temp", "target", null);
                }
            }
            static class File { public static void Replace(string a, string b, string c) {} }
            """;
        Assert.Equal(4, Scan([(FixturePath, source)])[FixturePath]);
    }

    [Fact]
    public void Baseline_rejects_growth_and_allows_reductions()
    {
        var trusted = new Dictionary<string, int> { [FixturePath] = 2, ["src/Removed.cs"] = 1 };
        Assert.Empty(ValidateShrinkOnly(trusted, new Dictionary<string, int> { [FixturePath] = 1 }));
        Assert.Equal([$"Baseline increased: {FixturePath} from 2 to 3", "Baseline increased: src/New.cs from 0 to 1"],
            ValidateShrinkOnly(trusted, new Dictionary<string, int> { [FixturePath] = 3, ["src/New.cs"] = 1 }));
    }

    [Fact]
    public void Repository_src_matches_the_committed_baseline()
    {
        var root = VerifiedRepositoryRoot.Find();
        var listing = ReadGit(root, "ls-files", "-z", "--cached", "--deduplicate", "--", "src");
        Assert.EndsWith("\0", listing);
        var paths = listing.Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(IsSourcePath).ToArray();
        Assert.Contains(HelperPath, paths);
        var snapshot = RepositorySourceSnapshotCache.Get(root);
        var counts = Scan(paths.Select(path => snapshot.GetSyntaxTree(path).WithFilePath(path)));
        var failures = Validate(counts, File.ReadAllLines(Path.Combine(root, BaselinePath)), ReadTrustedBaseline(root));
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static string[]? ReadTrustedBaseline(string root)
    {
        var main = ReadGit(root, "rev-parse", "--verify", "--quiet", "refs/heads/main");
        if (main.Length == 0)
            main = ReadGit(root, "rev-parse", "--verify", "--quiet", "refs/remotes/origin/main");
        if (main.Length == 0)
            return null;

        var commit = main.Trim();
        if (ReadGit(root, "ls-tree", "--name-only", commit, "--", BaselinePath).Length == 0)
            return null;
        using var reader = new StringReader(ReadGit(root, "show", $"{commit}:{BaselinePath}"));
        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
            lines.Add(line);
        return lines.ToArray();
    }

    private static string ReadGit(string root, params string[] arguments)
    {
        // The diagnostic probe truncates stdout. Use the shared Git funnel with full UTF-8 output.
        var result = InfrastructureTestSupport.RunFixtureGit(root, arguments,
            () => GitCli.RunWithRawUtf8Output(root, arguments));
        if (arguments[0] == "rev-parse" && result.ProcessStarted && !result.DrainTimedOut &&
            result.ExitCode == 1 && result.Error.Length == 0)
            return "";
        Assert.True(result.Succeeded && !result.DrainTimedOut,
            $"git {string.Join(' ', arguments)} exited {result.ExitCode}: {result.Error}");
        return result.Output;
    }

    private static bool IsSourcePath(string path) =>
        path.StartsWith("src/", StringComparison.Ordinal) && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
        !path.Contains('\\') && path.Split('/').All(segment => segment.Length > 0 && segment is not "." and not "..");

    private static List<string> Validate(
        Dictionary<string, int> counts, string[] baselineLines, string[]? trustedLines = null)
    {
        var failures = new List<string>();
        var baseline = ParseBaseline(baselineLines, failures);
        foreach (var (path, count) in counts.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            if (!baseline.TryGetValue(path, out var expected))
                failures.Add($"Unlisted: {path} ({count})");
            else if (count > expected)
                failures.Add($"Excess: {path} has {count}, baseline has {expected}");
        }
        foreach (var (path, expected) in baseline)
        {
            var count = counts.GetValueOrDefault(path);
            if (count < expected)
                failures.Add($"Stale: {path} has {count}, baseline has {expected}");
        }
        if (trustedLines is not null)
            failures.AddRange(ValidateShrinkOnly(ParseBaseline(trustedLines, failures), baseline));
        return failures;
    }

    private static Dictionary<string, int> ParseBaseline(string[] lines, List<string> failures)
    {
        var baseline = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var fields = line.Split('|');
            if (fields.Length != 2 || !IsSourcePath(fields[0]) ||
                !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count <= 0)
                failures.Add($"Malformed baseline entry: {line}");
            else if (!baseline.TryAdd(fields[0], count))
                failures.Add($"Duplicate baseline entry: {fields[0]}");
        }
        return baseline;
    }

    private static IEnumerable<string> ValidateShrinkOnly(IReadOnlyDictionary<string, int> trusted, Dictionary<string, int> candidate)
    {
        foreach (var (path, count) in candidate)
        {
            var previous = trusted.GetValueOrDefault(path);
            if (count > previous)
                yield return $"Baseline increased: {path} from {previous} to {count}";
        }
    }

    private static Dictionary<string, int> ScanFixture(string calls) =>
        Scan([(FixturePath, $"class Fixture {{ void Run() {{ {calls} }} }}")]);

    private static Dictionary<string, int> Scan((string Path, string Text)[] sources) =>
        Scan(sources.Select(source => CSharpSyntaxTree.ParseText(source.Text, path: source.Path)));

    private static Dictionary<string, int> Scan(IEnumerable<SyntaxTree> trees) =>
        CountOverwritingRenames(CSharpCompilation.Create("AtomicFileGuard", trees.Append(GlobalUsings),
            SharedTestSourcesCompilation.Base.References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)));

    private static Dictionary<string, int> CountOverwritingRenames(CSharpCompilation compilation)
    {
        var fileType = compilation.GetTypeByMetadataName("System.IO.File")
            ?? throw new InvalidOperationException("Atomic file guard could not bind System.IO.File.");
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var tree in compilation.SyntaxTrees)
        {
            SemanticModel? model = null;
            foreach (var call in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var name = call.Expression switch
                {
                    MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
                    SimpleNameSyntax simple => simple.Identifier.ValueText,
                    _ => null
                };
                if (name is not ("Move" or "Replace"))
                    continue;
                model ??= compilation.GetSemanticModel(tree);
                var binding = model.GetSymbolInfo(call);
                var method = binding.Symbol as IMethodSymbol;
                if (method is null && binding.CandidateSymbols.Length == 1)
                    method = binding.CandidateSymbols[0] as IMethodSymbol;
                if (method is null || !SymbolEqualityComparer.Default.Equals(method.ContainingType, fileType))
                    continue;
                if (name == "Move" && !Overwrites(call, model, method))
                    continue;
                if (tree.FilePath == HelperPath && model.GetEnclosingSymbol(call.SpanStart)?.ContainingType?.ToDisplayString() == HelperType)
                    continue;
                counts[tree.FilePath] = counts.GetValueOrDefault(tree.FilePath) + 1;
            }
        }
        return counts;
    }

    private static bool Overwrites(InvocationExpressionSyntax call, SemanticModel model, IMethodSymbol method)
    {
        if (method.Parameters.Length != 3 || method.Parameters[2].Name != "overwrite")
            return false;
        var arguments = call.ArgumentList.Arguments;
        var overwrite = arguments.FirstOrDefault(argument => argument.NameColon?.Name.Identifier.ValueText == "overwrite");
        if (overwrite is null && arguments.Count == 3 && arguments[2].NameColon is null)
            overwrite = arguments[2];
        return overwrite is not null && model.GetConstantValue(overwrite.Expression) is { HasValue: true, Value: true };
    }
}
