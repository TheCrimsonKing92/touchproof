using System.Text.Json;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Infrastructure;

internal static class MtpFilterArgumentSemantics
{
    private static readonly string[] KnownOptions =
    [
        "--filter-class", "--filter-not-class", "--filter-method", "--filter-not-method", "--filter-trait", "--filter-not-trait"
    ];

    internal static IReadOnlyList<MtpTestRunnerScriptTests.ManagedTestDescriptor> ReadHostCatalog(string json)
    {
        using var document = JsonDocument.Parse(TestCoverageInvariantDiscoveryJson.EscapeRawControlCharacters(json.Trim()));
        return document.RootElement.GetProperty("tests").EnumerateArray().Select(test =>
        {
            var type = test.GetProperty("type");
            var typeName = RequiredString(type, "typeName");
            var typeNamespace = type.TryGetProperty("namespace", out var ns) ? ns.GetString() : null;
            var traits = test.TryGetProperty("traits", out var traitElements)
                ? traitElements.EnumerateArray()
                    .Select(trait => new KeyValuePair<string, string>(
                        RequiredString(trait, "key"), RequiredString(trait, "value")))
                    .ToArray()
                : [];
            return new MtpTestRunnerScriptTests.ManagedTestDescriptor(
                RequiredString(test, "uid"),
                RequiredString(test, "displayName"),
                string.IsNullOrEmpty(typeNamespace) ? typeName : $"{typeNamespace}.{typeName}",
                RequiredString(type, "methodName"),
                traits);
        }).ToArray();

        static string RequiredString(JsonElement element, string propertyName) =>
            element.GetProperty(propertyName).GetString() ?? throw new JsonException($"'{propertyName}' must be a string.");
    }

    internal static IReadOnlyList<MtpTestRunnerScriptTests.ManagedTestDescriptor> Select(
        IReadOnlyList<string> arguments,
        IReadOnlyList<MtpTestRunnerScriptTests.ManagedTestDescriptor> catalog)
    {
        var options = Parse(arguments);
        var includes = options.Where(option => IsInclusion(option.Kind)).GroupBy(option => option.Kind).ToArray();
        var excludes = options.Where(option => !IsInclusion(option.Kind)).ToArray();
        return SelectInclusions(catalog, includes).Where(test => excludes.All(option => !MatchesOption(test, option)))
            .ToArray();
    }

    internal static string KindSignature(IReadOnlyList<string> arguments)
    {
        var options = Parse(arguments);
        var kinds = options.GroupBy(option => option.Kind, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => group.Key + (group.Count() > 1 ? "+" : ""));
        var includes = options.Where(option => option.Kind == "--filter-class")
            .Select(option => option.Value.Trim('*'));
        var nested = options.Where(option => option.Kind == "--filter-not-class")
            .Any(option => includes.Any(value => option.Value.Trim('*').Contains(value, StringComparison.OrdinalIgnoreCase)));
        return string.Join("|", kinds) + (nested ? "|nested" : "");
    }

    internal static IReadOnlyList<string> UncoveredSignatures(
        IEnumerable<string> required,
        IEnumerable<string> validated) => required.Except(validated, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    internal static bool IsNonVacuous(
        IReadOnlyList<string> arguments,
        IReadOnlyList<MtpTestRunnerScriptTests.ManagedTestDescriptor> catalog)
    {
        var options = Parse(arguments);
        var includes = options.Where(option => IsInclusion(option.Kind)).GroupBy(option => option.Kind).ToArray();
        var positivelySelected = SelectInclusions(catalog, includes).ToArray();
        if (positivelySelected.Length == 0)
        {
            return false;
        }
        return options.Where(option => !IsInclusion(option.Kind))
            .GroupBy(option => option.Kind, StringComparer.Ordinal)
            .All(group => group.Any(option => positivelySelected.Any(test => MatchesOption(test, option))));
    }

    private static bool IsInclusion(string kind) => kind is "--filter-class" or "--filter-method" or "--filter-trait";

    private static IEnumerable<MtpTestRunnerScriptTests.ManagedTestDescriptor> SelectInclusions(
        IReadOnlyList<MtpTestRunnerScriptTests.ManagedTestDescriptor> catalog,
        IGrouping<string, (string Kind, string Value)>[] includes) =>
        catalog.Where(test => includes.All(group => group.Any(option => MatchesOption(test, option))));

    private static (string Kind, string Value)[] Parse(IReadOnlyList<string> arguments)
    {
        if (arguments.Count % 2 != 0)
        {
            throw new InvalidOperationException("MTP filter arguments must contain option/value pairs.");
        }
        var options = new (string Kind, string Value)[arguments.Count / 2];
        for (var index = 0; index < arguments.Count; index += 2)
        {
            var kind = arguments[index];
            if (!KnownOptions.Contains(kind, StringComparer.Ordinal))
            {
                throw new InvalidOperationException($"Unknown MTP filter option: {kind}");
            }
            options[index / 2] = (kind, arguments[index + 1]);
        }
        return options;
    }

    private static bool MatchesOption(MtpTestRunnerScriptTests.ManagedTestDescriptor test, (string Kind, string Value) option)
        => option.Kind switch
        {
            "--filter-class" or "--filter-not-class" => Matches(test.TypeName, option.Value),
            "--filter-method" or "--filter-not-method" => Matches(test.TypeName + "." + test.MethodName, option.Value),
            "--filter-trait" or "--filter-not-trait" => MatchesTrait(test, option.Value),
            _ => throw new InvalidOperationException($"Unknown MTP filter option: {option.Kind}")
        };

    private static bool MatchesTrait(MtpTestRunnerScriptTests.ManagedTestDescriptor test, string value)
    {
        var separator = value.IndexOf('=');
        if (separator <= 0 || separator == value.Length - 1)
        {
            throw new InvalidOperationException($"Malformed MTP trait filter: {value}");
        }
        return test.Traits.Any(trait =>
            Matches(trait.Key, value[..separator]) && Matches(trait.Value, value[(separator + 1)..]));
    }

    private static bool Matches(string candidate, string pattern)
    {
        if (pattern.Length >= 2 && pattern[0] == '*' && pattern[^1] == '*' &&
            pattern[1..^1].IndexOf('*') < 0)
        {
            return candidate.Contains(pattern[1..^1], StringComparison.OrdinalIgnoreCase);
        }
        if (pattern.IndexOf('*') < 0)
        {
            return candidate.Equals(pattern, StringComparison.OrdinalIgnoreCase);
        }
        return Regex.IsMatch(candidate,
            "^" + Regex.Escape(pattern).Replace("\\*", ".*", StringComparison.Ordinal) + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
