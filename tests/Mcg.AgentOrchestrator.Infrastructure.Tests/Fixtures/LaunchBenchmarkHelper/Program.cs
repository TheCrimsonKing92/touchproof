using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

internal static class Program
{
    private static int Main(string[] args)
    {
        switch (args)
        {
            case ["echo", var value]:
                Console.WriteLine(value);
                break;
            case ["parent"]:
                Console.WriteLine("ready");
                // The host alone owns the writer. Its exit also signals EOF.
                Console.In.ReadToEnd();
                break;
            case ["creator"]:
                Console.WriteLine("ready");
                while (Console.ReadLine() is { } line)
                {
                    var request = JsonSerializer.Deserialize<LaunchBenchmarkNative.Request>(line)
                        ?? throw new InvalidDataException("Creator received an empty request.");
                    var result = LaunchBenchmarkNative.Run(request, parent: null, CancellationToken.None);
                    Console.WriteLine(JsonSerializer.Serialize(result));
                }
                break;
            case ["measure", var assemblyPath, var receiptPath, var commit]:
                // Load the benchmark from the built test closure without running the test host.
                var resolver = new AssemblyDependencyResolver(assemblyPath);
                AssemblyLoadContext.Default.Resolving += (_, name) =>
                    resolver.ResolveAssemblyToPath(name) is { } path
                        ? AssemblyLoadContext.Default.LoadFromAssemblyPath(path)
                        : null;
                var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(assemblyPath);
                const string benchmarkAssemblyName = "Mcg.AgentOrchestrator.Infrastructure.Tests";
                if (assembly.GetName().Name != benchmarkAssemblyName)
                    throw new InvalidDataException($"Expected benchmark test assembly '{benchmarkAssemblyName}'.");

                var benchmark = assembly.GetType("Mcg.AgentOrchestrator.Infrastructure.Tests.LaunchStrategyBenchmark", throwOnError: true)!;
                var writer = benchmark.GetMethod("WriteReceipt", BindingFlags.Public | BindingFlags.Static,
                    [typeof(string), typeof(string)]) ?? throw new MissingMethodException(benchmark.FullName, "WriteReceipt");
                writer.CreateDelegate<Action<string, string>>()(receiptPath, commit);
                break;
            default:
                Console.Error.WriteLine("Expected echo <value>, parent, creator, or measure <test assembly> <receipt path> <commit>.");
                return 2;
        }
        return 0;
    }
}
