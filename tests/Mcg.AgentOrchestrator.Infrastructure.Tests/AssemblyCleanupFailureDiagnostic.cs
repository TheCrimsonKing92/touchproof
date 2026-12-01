using System.Text.Encodings.Web;
using System.Text.Json;

internal static class AssemblyCleanupFailureDiagnostic
{
    internal const string Prefix = "assembly-temp-cleanup-failure";

    private static readonly JsonSerializerOptions FieldEncoding = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static async ValueTask RunAsync(
        string fixture, Func<ValueTask> cleanup, TextWriter? diagnostics = null)
    {
        try
        {
            await cleanup();
        }
        catch (Exception exception)
        {
            TryWrite(diagnostics, () => Format(
                fixture, exception.GetType().FullName ?? exception.GetType().Name,
                exception.Message, exception.StackTrace ?? "unavailable"));
            throw;
        }
    }

    internal static void RunBestEffortStep(string fixture, string step, Action action, TextWriter? diagnostics)
    {
        try
        {
            action();
        }
        catch (Exception exception)
        {
            TryWrite(diagnostics, () => Format(
                fixture, exception.GetType().FullName ?? exception.GetType().Name,
                exception.Message, exception.StackTrace ?? "unavailable", step));
        }
    }

    internal static void TryWriteReleaseFailure(
        TextWriter? diagnostics, string fixture, TempRootDeleteOutcome outcome, string message) =>
        TryWriteReleaseFailure(diagnostics, fixture, outcome, () => message);

    internal static void TryWriteReleaseFailure(
        TextWriter? diagnostics, string fixture, TempRootDeleteOutcome outcome, Func<string> message) =>
        TryWrite(diagnostics, () => Format(fixture, outcome.ExceptionType ?? "unknown", message(), "unavailable"));

    internal static void TryWrite(TextWriter? diagnostics, Func<string> format)
    {
        try
        {
            (diagnostics ?? Console.Error).WriteLine(format());
        }
        catch
        {
            // Diagnostic failures must not replace the cleanup outcome.
        }
    }

    private static string Format(
        string fixture, string exceptionType, string message, string stackTrace, string? step = null) =>
        $"{Prefix} fixture={Encode(fixture)}" +
        (step is null ? string.Empty : $" step={Encode(step)}") +
        $" exceptionType={Encode(exceptionType)} message={Encode(message)} stackTrace={Encode(stackTrace)}";

    private static string Encode(string value) => JsonSerializer.Serialize(value, FieldEncoding);
}
