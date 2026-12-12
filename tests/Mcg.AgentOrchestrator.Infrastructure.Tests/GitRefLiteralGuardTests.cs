using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

public sealed class GitRefLiteralGuardTests(ITestOutputHelper output)
{
    private const string SharedReaderPath = "src/Mcg.AgentOrchestrator.Core/Application/GitRefStoreReader.cs";
    private const string FixturePath = "src/Fixture.cs";
    private const string RestrictedText = "packed-refs";

    [Theory]
    [InlineData(""" "packed-refs" """)]
    [InlineData(""" @"packed-refs.lock" """)]
    [InlineData("""" """packed-refs""" """")]
    [InlineData(""" "packed\x2drefs" """)]
    [InlineData(""" "packed\u002drefs"u8 """)]
    [InlineData(""" $"packed-refs{1}" """)]
    public void FixtureRejectsDecodedStringLiteral(string expression)
    {
        var source = $"class Fixture {{ void Read() {{ var path = {expression}; }} }}";
        Assert.Equal($"{FixturePath}:1", Assert.Single(FindViolations(FixturePath, source)));
    }

    [Fact]
    public void ExemptsOnlyTheReaderAndIgnoresComments()
    {
        const string source = """class Fixture { string path = "packed-refs"; }""";
        Assert.Empty(FindViolations(SharedReaderPath, source));
        Assert.Single(FindViolations("src/GitRefStoreReader.cs", source));
        Assert.Empty(FindViolations(FixturePath, """
            /// <summary>Reads "packed-refs".</summary>
            class Fixture { /* "packed-refs" */ }
            """));
    }

    [Theory]
    [InlineData("src/Fixture.csproj", """<Project><!-- Path="packed-refs" --></Project>""",
        """<Project><Import Project="packed&#x2d;refs" /></Project>""")]
    [InlineData("src/Fixture.json", """{/* "path": "packed-refs" */}""",
        """{"path":"packed\u002drefs"}""")]
    [InlineData("src/Fixture.ps1", """
        # $ignored = 'packed-refs'
        <# $ignored = "packed-refs" #>
        """, """
        $path = "packed`-refs"
        """)]
    [InlineData("src/Fixture.ps1", """
        $path = "$(
            # 'packed-refs'
            1
        )"
        """, """
        $path = @"
        packed-refs$($offset)
        "@
        """)]
    public void NonCSharpSourceRejectsLiteralsAndIgnoresComments(string path, string comment, string literal)
    {
        AssertFixture();
        if (OperatingSystem.IsWindows() && Path.GetExtension(path) == ".ps1")
        {
            AssertFixture(useWindowsPowerShell: true);
        }

        void AssertFixture(bool useWindowsPowerShell = false)
        {
            Assert.Empty(FindViolations(path, comment, useWindowsPowerShell));
            Assert.Equal(path, Assert.Single(FindViolations(path, literal, useWindowsPowerShell)));
        }
    }

    [Fact]
    public void SrcContainsNoOtherPackedRefLiterals()
    {
        var root = VerifiedRepositoryRoot.Find();
        string[] arguments = ["ls-files", "-z", "--cached", "--others", "--exclude-standard", "--deduplicate", "--", "src"];
        var result = InfrastructureTestSupport.RunFixtureGit(root, arguments,
            () => GitCli.RunWithRawUtf8Output(root, arguments));
        Assert.True(result.Succeeded && !result.DrainTimedOut, $"Source inventory failed: {result.Error}");
        Assert.EndsWith("\0", result.Output);
        var paths = result.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        Assert.True(File.Exists(Path.Combine(root, SharedReaderPath)));

        var violations = paths.Where(path => File.Exists(Path.Combine(root, path)))
            .SelectMany(path => FindViolations(path, File.ReadAllText(Path.Combine(root, path)))).ToArray();
        Assert.True(violations.Length == 0, string.Join(Environment.NewLine, violations));
    }

    private IEnumerable<string> FindViolations(string path, string source, bool useWindowsPowerShell = false)
    {
        if (path == SharedReaderPath) yield break;
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension != ".cs")
        {
            var hasLiteral = extension switch
            {
                ".csproj" or ".props" or ".targets" => HasProjectLiteral(source),
                ".json" or ".jsonc" => HasJsonLiteral(source),
                ".ps1" or ".psm1" or ".psd1" => HasPowerShellLiteral(source, useWindowsPowerShell),
                _ => false
            };
            if (hasLiteral) yield return path;
            yield break;
        }

        var root = CSharpSyntaxTree.ParseText(source, path: path).GetRoot();
        foreach (var token in root.DescendantTokens())
        {
            if (token.Kind() is (SyntaxKind.StringLiteralToken or SyntaxKind.Utf8StringLiteralToken or
                SyntaxKind.SingleLineRawStringLiteralToken or SyntaxKind.MultiLineRawStringLiteralToken or
                SyntaxKind.Utf8SingleLineRawStringLiteralToken or SyntaxKind.Utf8MultiLineRawStringLiteralToken or
                SyntaxKind.InterpolatedStringTextToken) &&
                token.ValueText.Contains(RestrictedText, StringComparison.Ordinal))
            {
                yield return $"{path}:{token.GetLocation().GetLineSpan().StartLinePosition.Line + 1}";
            }
        }
    }

    private static bool HasProjectLiteral(string source)
    {
        var project = XDocument.Parse(source);
        return project.Descendants().SelectMany(element => element.Attributes())
            .Any(attribute => attribute.Value.Contains(RestrictedText, StringComparison.Ordinal)) ||
            project.DescendantNodes().OfType<XText>()
                .Any(text => text.Value.Contains(RestrictedText, StringComparison.Ordinal));
    }

    private static bool HasJsonLiteral(string source)
    {
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(source), new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });
        while (reader.Read())
        {
            if (reader.TokenType is JsonTokenType.String or JsonTokenType.PropertyName &&
                reader.GetString()!.Contains(RestrictedText, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private bool HasPowerShellLiteral(string source, bool useWindowsPowerShell)
    {
        // Use the installed parser so the test output stays free of PowerShell runtime assets.
        const string inspect = """
            using namespace System.Management.Automation.Language
            $ErrorActionPreference = 'Stop'
            $source = [IO.File]::ReadAllText($env:GIT_REF_GUARD_SOURCE)
            $restrictedText = $env:GIT_REF_GUARD_RESTRICTED_TEXT
            $tokens = $null
            $errors = $null
            $script = [Parser]::ParseInput($source, [ref]$tokens, [ref]$errors)
            $match = $script.Find({
                param($node)
                if ($node -is [StringConstantExpressionAst]) {
                    return ($node.Value.IndexOf($restrictedText, [StringComparison]::Ordinal) -ge 0)
                }
                if ($node -is [ExpandableStringExpressionAst]) {
                    # The AST visits interpolated expressions separately. Mask their text before
                    # decoding the surrounding literal so their comments and variables cannot match.
                    $literal = $node.Extent.Text.ToCharArray()
                    foreach ($expression in $node.NestedExpressions) {
                        for ($i = $expression.Extent.StartOffset; $i -lt $expression.Extent.EndOffset; $i++) {
                            $literal[$i - $node.Extent.StartOffset] = ' '
                        }
                    }

                    $literalTokens = $null
                    $literalErrors = $null
                    $null = [Parser]::ParseInput((-join $literal), [ref]$literalTokens, [ref]$literalErrors)
                    foreach ($token in $literalTokens) {
                        if ($token -is [StringToken] -and $token.Value.IndexOf($restrictedText, [StringComparison]::Ordinal) -ge 0) {
                            return $true
                        }
                    }
                }
                return $false
            }, $true)
            [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
            [Console]::WriteLine([Diagnostics.Process]::GetCurrentProcess().MainModule.FileName)
            [Console]::WriteLine($PSVersionTable.PSVersion.ToString())
            [Console]::WriteLine($null -ne $match)
            """;

        var inputPath = Path.GetTempFileName();
        try
        {
            File.WriteAllText(inputPath, source);
            var startInfo = new ProcessStartInfo
            {
                FileName = useWindowsPowerShell
                    ? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")
                    : WorkerShell.Executable,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-InputFormat");
            startInfo.ArgumentList.Add("None");
            startInfo.ArgumentList.Add("-EncodedCommand");
            startInfo.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(inspect)));
            startInfo.Environment["GIT_REF_GUARD_SOURCE"] = inputPath;
            startInfo.Environment["GIT_REF_GUARD_RESTRICTED_TEXT"] = RestrictedText;

            var result = TestChildProcessCapture.Run(startInfo);
            Assert.True(result.ExitCode == 0,
                $"PowerShell literal scan with {startInfo.FileName} exited {result.ExitCode}. {result.Stderr}");
            var lines = result.Stdout.TrimEnd().Split('\n', StringSplitOptions.TrimEntries);
            Assert.Equal(3, lines.Length);
            Assert.False(string.IsNullOrWhiteSpace(lines[0]));
            Assert.False(string.IsNullOrWhiteSpace(lines[1]));
            output.WriteLine($"PowerShell literal parser: {lines[0]} ({lines[1]})");
            if (useWindowsPowerShell)
            {
                Assert.Equal(startInfo.FileName, lines[0], ignoreCase: true);
                Assert.StartsWith("5.1.", lines[1], StringComparison.Ordinal);
            }

            return bool.Parse(lines[2]);
        }
        finally
        {
            File.Delete(inputPath);
        }
    }
}
