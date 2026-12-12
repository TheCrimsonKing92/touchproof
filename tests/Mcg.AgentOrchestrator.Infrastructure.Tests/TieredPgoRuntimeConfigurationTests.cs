using System;
using System.IO;
using System.Text.Json;
using Xunit;

// Parallel-safe: only reads generated configuration beside the executing test assembly.
public sealed class TieredPgoRuntimeConfigurationTests
{
    internal const string TieredPgoProperty = "System.Runtime.TieredPGO";

    [Fact]
    public void OwnRuntimeConfig_DisablesTieredPgo() =>
        AssertFalseProperties(typeof(TieredPgoRuntimeConfigurationTests).Assembly.GetName().Name!, TieredPgoProperty);

    internal static void AssertFalseProperties(string projectName, params string[] propertyNames)
    {
        var assembly = typeof(TieredPgoRuntimeConfigurationTests).Assembly;
        var path = Path.Combine(Path.GetDirectoryName(assembly.Location)!, $"{projectName}.runtimeconfig.json");
        var context = $"{projectName} ({path}), checking {string.Join(", ", propertyNames)}";

        try
        {
            using var config = JsonDocument.Parse(File.ReadAllText(path));
            var root = config.RootElement;
            Assert.True(root.ValueKind == JsonValueKind.Object, $"{context}: expected a JSON object.");
            Assert.True(root.TryGetProperty("runtimeOptions", out var options) && options.ValueKind == JsonValueKind.Object,
                $"{context}: expected runtimeOptions to be a JSON object.");
            Assert.True(options.TryGetProperty("configProperties", out var properties) && properties.ValueKind == JsonValueKind.Object,
                $"{context}: expected runtimeOptions.configProperties to be a JSON object.");

            foreach (var name in propertyNames)
            {
                Assert.True(properties.TryGetProperty(name, out var value), $"{path}: missing {name}.");
                Assert.True(value.ValueKind == JsonValueKind.False,
                    $"{path}: expected {name} to be JSON false, found {value.GetRawText()}.");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            Assert.Fail($"{context}: {exception.Message}");
        }
    }
}
