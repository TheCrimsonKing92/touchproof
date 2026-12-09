using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Mcg.TestAnalyzers;

internal sealed class WallClockSymbols
{
    private const string GenericTimeoutMessages =
        "timeout|timed out|time out|operation timed out|failed|did not complete|not completed|wait failed";

    private static readonly HashSet<string> GenericMessages = new(GenericTimeoutMessages.Split('|'));
    private static readonly Regex MessageWords = new(@"[\p{L}\p{N}]+", RegexOptions.CultureInvariant);

    private static readonly string[] RequiredTypes =
    {
        "System.Diagnostics.Stopwatch", "System.DateTime", "System.DateTimeOffset",
        "System.Environment", "System.Threading.Thread", "System.Threading.Tasks.Task", "System.Threading.Tasks.Task`1",
        "System.Threading.SpinWait", "System.Threading.SemaphoreSlim", "Xunit.Assert", "System.TimeSpan"
    };

    internal static readonly HashSet<string> SourceNames = new(StringComparer.Ordinal)
    {
        "Elapsed", "ElapsedMilliseconds", "ElapsedTicks", "GetElapsedTime", "GetTimestamp",
        "Now", "UtcNow", "TickCount", "TickCount64",
        "Sleep", "Delay", "Wait", "WaitOne", "WaitAsync", "SpinUntil"
    };

    private readonly Dictionary<string, INamedTypeSymbol> types;

    private WallClockSymbols(Dictionary<string, INamedTypeSymbol> types) => this.types = types;

    internal static bool TryResolve(Compilation compilation, out WallClockSymbols? symbols, out string? missing)
    {
        var types = new Dictionary<string, INamedTypeSymbol>();
        foreach (var name in RequiredTypes)
        {
            var symbol = compilation.GetTypeByMetadataName(name);
            if (symbol is null)
            {
                symbols = null;
                missing = name;
                return false;
            }

            types.Add(name, symbol);
        }

        symbols = new WallClockSymbols(types);
        missing = null;
        return true;
    }

    internal bool IsAssertion(IInvocationOperation call) => IsType(call.TargetMethod.ContainingType, "Xunit.Assert");

    internal static bool IsMessage(IParameterSymbol? parameter) =>
        parameter?.Type.SpecialType == SpecialType.System_String &&
        parameter.Name is "userMessage" or "message";

    internal static bool NamesEvent(IArgumentOperation argument)
    {
        var expression = argument.Syntax is ArgumentSyntax syntax ? syntax.Expression : null;
        while (expression is ParenthesizedExpressionSyntax parentheses)
            expression = parentheses.Expression;

        var text = expression switch
        {
            LiteralExpressionSyntax literal => literal.Token.ValueText,
            InterpolatedStringExpressionSyntax interpolation => string.Join(" ", interpolation.Contents
                .OfType<InterpolatedStringTextSyntax>().Select(part => part.TextToken.ValueText)),
            _ => string.Empty
        };
        var words = MessageWords.Matches(text.ToLowerInvariant()).Cast<Match>().Select(match => match.Value).ToArray();
        return words.Length >= 3 && !GenericMessages.Contains(string.Join(" ", words));
    }

    internal ClockValue PropertyOrigin(IPropertySymbol property)
    {
        var type = property.ContainingType;
        return property.Name switch
        {
            "Elapsed" or "ElapsedMilliseconds" or "ElapsedTicks"
                when IsType(type, "System.Diagnostics.Stopwatch") => ClockValue.Duration,
            "Now" or "UtcNow" when IsType(type, "System.DateTime") || IsType(type, "System.DateTimeOffset")
                => ClockValue.Instant,
            "TickCount" or "TickCount64" when IsType(type, "System.Environment") => ClockValue.Duration,
            _ => ClockValue.None
        };
    }

    internal ClockValue CallOrigin(IMethodSymbol method)
    {
        var type = method.ContainingType;
        return method.Name switch
        {
            "GetElapsedTime" when IsType(type, "System.Diagnostics.Stopwatch") => ClockValue.Duration,
            "GetTimestamp" when IsType(type, "System.Diagnostics.Stopwatch") => ClockValue.Instant,
            _ => ClockValue.None
        };
    }

    internal bool IsClockDifference(IMethodSymbol method) => method.Name == "Subtract" &&
        IsType(method.ReturnType, "System.TimeSpan") &&
        (IsType(method.ContainingType, "System.DateTime") || IsType(method.ContainingType, "System.DateTimeOffset"));

    internal bool IsFixedSleep(IInvocationOperation call) =>
        call.TargetMethod.Name == "Sleep" && IsType(call.TargetMethod.ContainingType, "System.Threading.Thread") &&
        HasConstantDuration(call);

    internal bool IsFixedDelay(IInvocationOperation call) =>
        call.TargetMethod.Name == "Delay" && IsType(call.TargetMethod.ContainingType, "System.Threading.Tasks.Task") &&
        HasConstantDuration(call);

    internal bool IsTimedBooleanWait(IInvocationOperation call)
    {
        var method = call.TargetMethod;
        var returnsTimeoutResult = method.ReturnType.SpecialType == SpecialType.System_Boolean ||
            // SemaphoreSlim returns false on timeout. Task<T>.WaitAsync throws on timeout.
            (method.Name == "WaitAsync" && IsType(method.ContainingType, "System.Threading.SemaphoreSlim"));
        return returnsTimeoutResult &&
            (method.Name is "Wait" or "WaitOne" or "WaitAsync" ||
             (method.Name == "SpinUntil" && IsType(method.ContainingType, "System.Threading.SpinWait"))) &&
            call.Arguments.Any(argument => argument.Parameter is { } parameter &&
                parameter.Name.IndexOf("timeout", StringComparison.OrdinalIgnoreCase) >= 0 && IsDuration(parameter.Type));
    }

    internal bool IsTaskWait(IMethodSymbol method) =>
        method.Name == "Wait" && IsType(method.ContainingType, "System.Threading.Tasks.Task");

    internal bool IsTaskResult(IPropertySymbol property) =>
        property.Name == "Result" && IsType(property.ContainingType.OriginalDefinition, "System.Threading.Tasks.Task`1");

    internal bool CarriesTaskProvenance(IMethodSymbol method) =>
        method.Name is "ConfigureAwait" or "GetAwaiter" or "WaitAsync" &&
        IsType(method.ContainingType, "System.Threading.Tasks.Task") ||
        method.Name == "ConfigureAwait" && IsType(method.ContainingType.OriginalDefinition, "System.Threading.Tasks.Task`1") ||
        method.Name == "GetAwaiter" && IsFrameworkAwaiter(method.ContainingType, "ConfiguredTaskAwaitable");

    internal static bool IsTaskGetResult(IMethodSymbol method) =>
        method.Name == "GetResult" &&
        (IsFrameworkAwaiter(method.ContainingType, "TaskAwaiter") ||
         IsFrameworkAwaiter(method.ContainingType, "ConfiguredTaskAwaiter"));

    private static bool IsFrameworkAwaiter(INamedTypeSymbol type, string name) =>
        type.Name == name && type.ContainingNamespace.ToDisplayString() == "System.Runtime.CompilerServices" &&
        type.ContainingAssembly.Identity.Name is "System.Runtime" or "System.Private.CoreLib";

    private bool HasConstantDuration(IInvocationOperation call) => call.Arguments.Any(argument =>
        argument.Parameter is { } parameter && IsDuration(parameter.Type) &&
        (argument.Value.ConstantValue.HasValue || IsConstantTimeSpan(argument.Value)));

    private bool IsDuration(ITypeSymbol type) =>
        type.SpecialType == SpecialType.System_Int32 || IsType(type, "System.TimeSpan");

    private bool IsConstantTimeSpan(IOperation value) => value switch
    {
        IFieldReferenceOperation field => field.Field.IsStatic && field.Field.Name == "Zero" &&
                                          IsType(field.Field.ContainingType, "System.TimeSpan"),
        IObjectCreationOperation creation => IsType(creation.Type, "System.TimeSpan") &&
                                             creation.Arguments.All(argument => argument.Value.ConstantValue.HasValue),
        IInvocationOperation call => IsType(call.TargetMethod.ContainingType, "System.TimeSpan") &&
                                     IsType(call.Type, "System.TimeSpan") &&
                                     (call.TargetMethod.Name.StartsWith("From", StringComparison.Ordinal) ||
                                      call.TargetMethod.Name is "Add" or "Subtract" or "Multiply" or "Divide" or "Negate" or "Duration") &&
                                     (call.Instance is null || IsConstantTimeSpan(call.Instance)) &&
                                     call.Arguments.All(argument => IsConstantOperand(argument.Value)),
        IBinaryOperation binary => IsType(binary.Type, "System.TimeSpan") &&
                                   IsConstantOperand(binary.LeftOperand) && IsConstantOperand(binary.RightOperand),
        IUnaryOperation unary => IsType(unary.Type, "System.TimeSpan") && IsConstantTimeSpan(unary.Operand),
        IConversionOperation conversion => IsConstantTimeSpan(conversion.Operand),
        IDefaultValueOperation operation => IsType(operation.Type, "System.TimeSpan"),
        _ => false
    };

    private bool IsConstantOperand(IOperation value) => value.ConstantValue.HasValue || IsConstantTimeSpan(value);

    private bool IsType(ITypeSymbol? type, string metadataName) =>
        SymbolEqualityComparer.Default.Equals(type, types[metadataName]);
}

[Flags]
internal enum ClockValue
{
    None = 0,
    Instant = 1,
    Duration = 2
}
