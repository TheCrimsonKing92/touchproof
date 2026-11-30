using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

if (Environment.GetEnvironmentVariable("MCG_ISOLATED_DOTNET_LAUNCHER_ECHO_ROOT") is { Length: > 0 } launcherRoot)
{
    return EchoLauncherArguments(launcherRoot, args);
}

if (Environment.GetEnvironmentVariable("MCG_ISOLATED_DOTNET_REUSE_LOG") is { Length: > 0 } reuseLog)
{
    var commandLine = Environment.GetCommandLineArgs();
    File.AppendAllText(reuseLog, $"args={string.Join(' ', commandLine)}{Environment.NewLine}");

    var delaySetting = Environment.GetEnvironmentVariable("MCG_ISOLATED_DOTNET_REUSE_DELAY_SECONDS");
    if (!string.IsNullOrEmpty(delaySetting))
    {
        var delaySeconds = int.Parse(delaySetting, CultureInfo.InvariantCulture);
        if (delaySeconds >= 0)
        {
            File.AppendAllText(reuseLog, $"delaySeconds={delaySeconds}{Environment.NewLine}");
        }

        File.WriteAllText(
            Environment.GetEnvironmentVariable("MCG_ISOLATED_DOTNET_REUSE_PID")!,
            Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        File.WriteAllText(Environment.GetEnvironmentVariable("MCG_ISOLATED_DOTNET_REUSE_READY")!, "ready");
        await Task.Delay(delaySeconds < 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(delaySeconds));
        return 0;
    }
}

if (args.Length > 0 && args[0] == "parse")
    return JunitEnvironmentParserProbe.Run(args);

if (args.Length == 2 && args[0].Equals("spawn-descendant", StringComparison.Ordinal))
{
    if (!OperatingSystem.IsWindows())
    {
        return 3;
    }

    var windowsDirectory = Environment.GetEnvironmentVariable("WINDIR");
    if (string.IsNullOrWhiteSpace(windowsDirectory))
    {
        return 4;
    }

    var startInfo = new ProcessStartInfo
    {
        FileName = Path.Combine(windowsDirectory, "System32", "ping.exe"),
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };
    startInfo.ArgumentList.Add("-n");
    startInfo.ArgumentList.Add("121");
    startInfo.ArgumentList.Add("127.0.0.1");
    using var child = Process.Start(startInfo);
    if (child is null)
    {
        return 5;
    }

    var pidTempPath = args[1] + $".{Environment.ProcessId}.tmp";
    File.WriteAllText(
        pidTempPath,
        child.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
    File.Move(pidTempPath, args[1], overwrite: true);
    var stdoutDrain = child.StandardOutput.ReadToEndAsync();
    var stderrDrain = child.StandardError.ReadToEndAsync();
    await child.WaitForExitAsync();
    await Task.WhenAll(stdoutDrain, stderrDrain);
    return child.ExitCode;
}

var receiptPath = Environment.GetEnvironmentVariable("MCG_ISOLATED_DOTNET_MTP_PROBE_PATH");
if (string.IsNullOrWhiteSpace(receiptPath))
{
    return 2;
}

File.WriteAllLines(receiptPath, args);
return int.TryParse(
    Environment.GetEnvironmentVariable("MCG_ISOLATED_DOTNET_MTP_PROBE_EXIT_CODE"),
    out var exitCode)
    ? exitCode
    : 0;

static int EchoLauncherArguments(string launcherRoot, string[] arguments)
{
    if (arguments.FirstOrDefault() == "__workspace-binding-check")
    {
        var repositoryRoot = GetBindingValue(arguments, "--repository-root") ?? launcherRoot;
        var stateDirectory = GetBindingValue(arguments, "--expected-state-directory")
            ?? Path.Combine(launcherRoot, ".orchestrator");
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            repositoryRoot,
            stateDirectory,
            executionDirectory = launcherRoot,
            stopFile = Path.Combine(repositoryRoot, ".conduct-stop")
        }));
        return 0;
    }

    var capturePath = Environment.GetEnvironmentVariable("MCG_ISOLATED_DOTNET_LAUNCHER_CAPTURE");
    if (capturePath is null)
    {
        Console.WriteLine(JsonSerializer.Serialize(arguments));
    }
    else
    {
        var temporaryPath = capturePath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(new
        {
            args = arguments,
            batch = Environment.GetEnvironmentVariable("MCG_ORCHESTRATOR_CONDUCT_BATCH_NAME")
        }));
        File.Move(temporaryPath, capturePath);
    }

    return 0;
}

static string? GetBindingValue(string[] arguments, string name)
{
    for (var index = 0; index < arguments.Length; index++)
    {
        if (arguments[index].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
        {
            return arguments[index][(name.Length + 1)..];
        }

        if (arguments[index].Equals(name, StringComparison.OrdinalIgnoreCase))
        {
            return index + 1 < arguments.Length ? arguments[index + 1] : null;
        }
    }

    return null;
}
