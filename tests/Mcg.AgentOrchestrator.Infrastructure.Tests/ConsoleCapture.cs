using System.Runtime.CompilerServices;

internal static class ConsoleCaptureInitializer
{
    [ModuleInitializer]
    internal static void Install()
    {
        AsyncLocalConsoleRouter.Out.SetFallback(Console.Out);
        AsyncLocalConsoleRouter.Error.SetFallback(Console.Error);
        Console.SetOut(AsyncLocalConsoleRouter.Out);
        Console.SetError(AsyncLocalConsoleRouter.Error);
    }
}
