using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed class ProviderConnectionStatusAdapters(
    string workingDirectory,
    Func<WorkerProcessDirectRunRequest, CancellationToken, Task<WorkerProcessRunResult>>? run = null,
    Func<string, string?>? locate = null,
    TimeProvider? time = null)
{
    public const int MaximumCaptureBytes = 64 * 1024;
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    public static string Provider(WorkerProfile profile) => WorkerProviderCatalog.Default().ResolveProfile(profile.Name).ProviderName;

    internal static string? StatusCli(ProviderKind kind) => kind switch
    {
        ProviderKind.OpenAICodexCli or ProviderKind.OpenAICodexLuna => "codex",
        ProviderKind.AnthropicClaudeCli => "claude",
        _ => null
    };

    private static ProviderConnectionSource StatusSource(string? cli) => cli switch
    {
        "codex" => ProviderConnectionSource.CodexLoginStatus,
        "claude" => ProviderConnectionSource.ClaudeAuthStatus,
        _ => ProviderConnectionSource.None
    };

    internal static bool IsUnavailable(ProviderConnectionResult result) =>
        result is ProviderConnectionResult.ToolMissing or ProviderConnectionResult.SignedOut or ProviderConnectionResult.Expired;

    internal static ProviderConnectionSource ApplicableHostStatusSource(WorkerProfile profile, string cli) =>
        TryGetHostExecutable(profile, cli, out _) ? StatusSource(cli) : ProviderConnectionSource.None;

    public async Task<ProviderConnectionObservation> CheckAsync(WorkerProfile profile, CancellationToken cancellationToken = default)
    {
        var kind = WorkerProviderCatalog.Default().ResolveProfile(profile.Name).Identity.Kind;
        var cli = StatusCli(kind);
        var source = StatusSource(cli);
        ProviderConnectionObservation Observation(ProviderConnectionResult result,
            ProviderConnectionAuthMode mode = ProviderConnectionAuthMode.Unknown) =>
            new(ProviderConnectionContext.Host, source, result, mode, (time ?? TimeProvider.System).GetUtcNow());

        if (cli is null || !TryGetHostExecutable(profile, cli, out var executable))
            return Observation(ProviderConnectionResult.Unsupported);
        if (run is null) ProviderCliTestHostGuard.ThrowIfTestHost(cli);

        cancellationToken.ThrowIfCancellationRequested();
        Task<WorkerProcessRunResult> Execute(WorkerProcessDirectRunRequest request) =>
            run is null ? RunAsync(request, kind, cancellationToken) : run(request, cancellationToken);

        try
        {
            string[] arguments = cli == "codex" ? ["login", "status"] : ["auth", "status", "--json"];
            var timeout = Deadline;
            string? path;
            string? nodeOnPath = null;
            if (OperatingSystem.IsWindows() && locate is null)
            {
                var started = Stopwatch.GetTimestamp();
                var discovery = await Execute(CreateWindowsDiscoveryRequest(executable, workingDirectory));
                if (ProbeFailure(discovery) is { } failure) return Observation(failure);
                if (discovery.ExitCode != 0) return Observation(ProviderConnectionResult.Unknown);

                using var lines = new StringReader(discovery.StandardOutput);
                switch (lines.ReadLine())
                {
                    case "missing": return Observation(ProviderConnectionResult.ToolMissing);
                    case "unsupported": return Observation(ReportUnsupportedLauncher(cli));
                    case "native":
                    case "script":
                        path = lines.ReadLine();
                        if (path is null || !Path.IsPathFullyQualified(path))
                            return Observation(ProviderConnectionResult.Unknown);
                        nodeOnPath = lines.ReadLine();
                        break;
                    default: return Observation(ProviderConnectionResult.Unknown);
                }
                timeout -= Stopwatch.GetElapsedTime(started);
            }
            else
            {
                path = (locate ?? LocateOnPath)(executable);
            }

            if (path is null) return Observation(ProviderConnectionResult.ToolMissing);
            var launcherResolutionStarted = Stopwatch.GetTimestamp();
            if (OperatingSystem.IsWindows() &&
                !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            {
                if (cli != "codex" || !Path.GetFileName(path).Equals("codex.ps1", StringComparison.OrdinalIgnoreCase) ||
                    ReadNpmCodexEntryPoint(path) is not { } entryPoint)
                    return Observation(ReportUnsupportedLauncher(cli));

                var localNode = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "node.exe");
                path = File.Exists(localNode) ? localNode : nodeOnPath ?? (locate is null ? null : locate("node.exe"));
                if (path is null) return Observation(ProviderConnectionResult.ToolMissing);
                if (!Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                    return Observation(ReportUnsupportedLauncher(cli));
                arguments = [entryPoint, .. arguments];
                timeout -= Stopwatch.GetElapsedTime(launcherResolutionStarted);
            }
            if (timeout <= TimeSpan.Zero) return Observation(ProviderConnectionResult.TimedOut);
            var result = await Execute(CreateRequest(path, arguments, workingDirectory, timeout));
            if (ProbeFailure(result) is { } launchFailure) return Observation(launchFailure);
            var parsed = Parse(cli, result);
            return Observation(parsed.Result, parsed.Mode);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3)
        {
            return Observation(ProviderConnectionResult.ToolMissing);
        }
    }

    private static bool TryGetHostExecutable(WorkerProfile profile, string cli, out string executable)
    {
        executable = WorkerProfileDiagnostics.ExtractExecutable(profile.CommandTemplate);
        var windows = OperatingSystem.IsWindows();
        var comparison = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return (executable.Equals(cli, comparison) || windows &&
            (executable.Equals(cli + ".exe", comparison) || executable.Equals(cli + ".cmd", comparison))) &&
            MatchesHostLauncher(profile.CommandTemplate, executable, cli, comparison);
    }

    internal static bool MatchesHostLauncher(string template, string executable, string cli, StringComparison comparison) =>
        MatchesNativeLauncher(template, executable, cli, comparison, allowGrokTurnLimit: false);

    internal static bool MatchesNativeSignInLauncher(string template, string executable, string cli, StringComparison comparison) =>
        MatchesNativeLauncher(template, executable, cli, comparison, allowGrokTurnLimit: cli == "grok");

    private static bool MatchesNativeLauncher(string template, string executable, string cli, StringComparison comparison,
        bool allowGrokTurnLimit)
    {
        // Executable extraction skips shell setup. Only accept native commands whose full
        // template establishes the same launcher and credential environment as the host.
        var command = template.AsSpan().Trim();
        if (!command.StartsWith(executable, comparison)) return false;
        var arguments = command[executable.Length..].TrimStart(" \t");
        var defaultTemplate = WorkerProfileCatalog.Default().GetRequired(cli + "-cli").CommandTemplate;
        var defaultArguments = defaultTemplate.AsSpan(cli.Length + 1);
        return arguments.IsEmpty ||
            (cli == "codex" && arguments.SequenceEqual("exec")) ||
            (cli == "claude" && arguments.SequenceEqual("-p")) ||
            arguments.SequenceEqual(defaultArguments) ||
            (allowGrokTurnLimit && MatchesGrokTurnLimit(arguments, defaultArguments));
    }

    private static bool MatchesGrokTurnLimit(ReadOnlySpan<char> arguments, ReadOnlySpan<char> defaultArguments)
    {
        // The catalog ends with the turn limit. Every character before its value must match.
        var limitStart = defaultArguments.LastIndexOf(' ') + 1;
        var prefix = defaultArguments[..limitStart];
        if (!prefix.EndsWith(" --max-turns ", StringComparison.Ordinal) ||
            !arguments.StartsWith(prefix, StringComparison.Ordinal)) return false;

        var limit = arguments[limitStart..];
        // Grok accepts positive unsigned 32-bit turn counts.
        return !limit.IsEmpty && !limit.ContainsAnyExceptInRange('0', '9') &&
            uint.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out var maxTurns) && maxTurns > 0;
    }

    private static Task<WorkerProcessRunResult> RunAsync(WorkerProcessDirectRunRequest request,
        ProviderKind kind, CancellationToken token) =>
        WorkerProcessRunner.RunBoundedDirectAsync(request, MaximumCaptureBytes, token, TimeProvider.System, null, null,
            OperatingSystem.IsWindows() ? start => WorkerProviderHomeEnvironment.ApplyDesktopCredentialSource(start.Environment, kind) : null);

    private static WorkerProcessDirectRunRequest CreateRequest(string path, string[] arguments, string directory,
        TimeSpan timeout) =>
        new(path, arguments, directory, timeout, RequireOwnedProcessGroup: true, RequireWindowlessConsole: true);

    private static WorkerProcessDirectRunRequest CreateWindowsDiscoveryRequest(string executable, string directory)
    {
        // Resolve in the same command table as dispatch. The discovery shell never invokes a launcher.
        var command = $$"""
            $PSModuleAutoLoadingPreference = 'None'
            try {
                $launcher = Get-Command -Name '{{executable}}' -ErrorAction Stop
            }
            catch [System.Management.Automation.CommandNotFoundException] {
                [Console]::WriteLine('missing')
                exit 0
            }
            if ($launcher.CommandType -eq 'Application' -and [IO.Path]::GetExtension($launcher.Path) -eq '.exe') {
                [Console]::WriteLine('native')
                [Console]::WriteLine($launcher.Path)
                exit 0
            }
            if ('{{executable}}' -eq 'codex' -and $launcher.CommandType -eq 'ExternalScript' -and
                [IO.Path]::GetFileName($launcher.Path) -eq 'codex.ps1') {
                [Console]::WriteLine('script')
                [Console]::WriteLine($launcher.Path)
                $node = Get-Command -Name 'node.exe' -ErrorAction SilentlyContinue
                if ($node.CommandType -eq 'Application') { [Console]::WriteLine($node.Path) }
                exit 0
            }
            [Console]::WriteLine('unsupported')
            """;
        return CreateRequest(WorkerShell.Executable, [.. WorkerShell.BaseArguments(), command], directory, Deadline);
    }

    // The interactive sign-in launcher also accepts shell wrappers. Status probes use
    // discovery above because they must control the flags at native process creation.
    internal static string WindowsNativeLauncherCondition(string executable)
    {
        const string application = "($launcher.CommandType -eq 'Application' -and [IO.Path]::GetExtension($launcher.Path) -in @('.exe', '.cmd'))";
        return executable.Equals("codex", StringComparison.OrdinalIgnoreCase)
            ? application + " -or ($launcher.CommandType -eq 'ExternalScript' -and [IO.Path]::GetFileName($launcher.Path) -eq 'codex.ps1')"
            : application;
    }

    private static string? ReadNpmCodexEntryPoint(string shim)
    {
        try
        {
            if (new FileInfo(shim).Length > MaximumCaptureBytes) return null;
            var lines = File.ReadLines(shim).Select(line => line.Trim())
                .Where(line => line.Length != 0 && !line.StartsWith('#')).ToArray();
            // Accept npm's generated cmd-shim body. Comparing both branches avoids interpreting
            // arbitrary PowerShell or substituting a different command for a customized wrapper.
            var entry = lines.Select(line => Regex.Match(line,
                    """^& "\$basedir/node\$exe"\s+"\$basedir/(?<entry>[A-Za-z0-9_@./ -]+\.js)" \$args$"""))
                .FirstOrDefault(match => match.Success)?.Groups["entry"].Value;
            if (entry is null || Path.IsPathRooted(entry)) return null;
            string[] npmShim =
            [
                """$basedir=Split-Path $MyInvocation.MyCommand.Definition -Parent""",
                "$exe=\"\"",
                """if ($PSVersionTable.PSVersion -lt "6.0" -or $IsWindows) {""",
                "$exe=\".exe\"", "}", "$ret=0",
                """if (Test-Path "$basedir/node$exe") {""",
                "if ($MyInvocation.ExpectingInput) {",
                $$"""$input | & "$basedir/node$exe" "$basedir/{{entry}}" $args""", "} else {",
                $$"""& "$basedir/node$exe" "$basedir/{{entry}}" $args""", "}", "$ret=$LASTEXITCODE",
                "} else {", "if ($MyInvocation.ExpectingInput) {",
                $$"""$input | & "node$exe" "$basedir/{{entry}}" $args""", "} else {",
                $$"""& "node$exe" "$basedir/{{entry}}" $args""", "}", "$ret=$LASTEXITCODE", "}", "exit $ret"
            ];
            if (lines.Length != npmShim.Length) return null;
            for (var i = 0; i < lines.Length; i++)
            {
                // npm emits two spaces between arguments in some versions. Keep spaces within paths.
                if (!lines[i].Replace("\"  \"", "\" \"", StringComparison.Ordinal).Equals(npmShim[i], StringComparison.Ordinal))
                    return null;
            }
            return Path.GetFullPath(entry, Path.GetDirectoryName(Path.GetFullPath(shim))!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static ProviderConnectionResult ReportUnsupportedLauncher(string cli)
    {
        Console.Error.WriteLine($"Unsupported {cli} status launcher. Use a native executable or, for Codex, a supported npm PowerShell shim.");
        return ProviderConnectionResult.Unsupported;
    }

    private static ProviderConnectionResult? ProbeFailure(WorkerProcessRunResult result) =>
        result.TimedOut ? ProviderConnectionResult.TimedOut :
        result.CaptureLimited ? ProviderConnectionResult.OutputLimited : null;

    private static string? LocateOnPath(string executable)
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var path = Path.Combine(directory.Trim('"'), executable);
            if (File.Exists(path)) return Path.GetFullPath(path);
        }
        return null;
    }

    internal static (ProviderConnectionResult Result, ProviderConnectionAuthMode Mode) Parse(string cli, WorkerProcessRunResult response)
    {
        var output = response.StandardOutput.Trim();
        var error = response.StandardError.Trim();
        bool Exact(string text) => output.Equals(text, StringComparison.OrdinalIgnoreCase) || error.Equals(text, StringComparison.OrdinalIgnoreCase);
        if (response.ExitCode != 0 && (ReportsUnsupportedCommand(cli, error) || ReportsUnsupportedCommand(cli, output)))
            return (ProviderConnectionResult.Unsupported, ProviderConnectionAuthMode.Unknown);
        if (cli == "codex")
        {
            var oauth = Exact("Logged in using ChatGPT");
            var apiKey = Exact("Logged in using an API key") || Exact("Logged in using API key");
            var signedIn = oauth || apiKey;
            var keyConfigured = ReportsCodexApiKeyConfiguration(output) || ReportsCodexApiKeyConfiguration(error);
            var signedOut = Exact("Not logged in");
            var expired = Exact("Credentials expired") || Exact("Token expired");
            if ((signedIn ? 1 : 0) + (keyConfigured ? 1 : 0) + (signedOut ? 1 : 0) + (expired ? 1 : 0) > 1)
                return (ProviderConnectionResult.Unknown, ProviderConnectionAuthMode.Unknown);
            if (response.ExitCode == 0 && keyConfigured)
                return (ProviderConnectionResult.MaterialPresent, ProviderConnectionAuthMode.ApiKey);
            if (response.ExitCode == 0 && signedIn)
                return (ProviderConnectionResult.SignedIn, (oauth, apiKey) switch
                {
                    (true, false) => ProviderConnectionAuthMode.OAuth,
                    (false, true) => ProviderConnectionAuthMode.ApiKey,
                    _ => ProviderConnectionAuthMode.Unknown
                });
            if (signedOut) return (ProviderConnectionResult.SignedOut, ProviderConnectionAuthMode.Unknown);
            if (expired) return (ProviderConnectionResult.Expired, ProviderConnectionAuthMode.Unknown);
        }
        if (cli == "claude") return ParseClaude(output, response.ExitCode);
        return (ProviderConnectionResult.Unknown, ProviderConnectionAuthMode.Unknown);
    }

    private static bool ReportsUnsupportedCommand(string cli, ReadOnlySpan<char> diagnostic)
    {
        var newline = diagnostic.IndexOf('\n');
        var firstLine = newline < 0 ? diagnostic : diagnostic[..newline].TrimEnd();
        var rejectsStatus = firstLine.Equals("error: unrecognized subcommand 'status'", StringComparison.OrdinalIgnoreCase) ||
            firstLine.Equals("error: unknown command 'status'", StringComparison.OrdinalIgnoreCase);
        var rejectsAuth = cli == "claude" &&
            (firstLine.Equals("error: unknown command 'auth'", StringComparison.OrdinalIgnoreCase) ||
             firstLine.Equals("error: unrecognized subcommand 'auth'", StringComparison.OrdinalIgnoreCase));
        return (rejectsStatus || rejectsAuth) && (newline < 0 ||
            diagnostic[(newline + 1)..].TrimStart().StartsWith("Usage:", StringComparison.OrdinalIgnoreCase));
    }

    private static (ProviderConnectionResult Result, ProviderConnectionAuthMode Mode) ParseClaude(string output, int exitCode)
    {
        var unknown = (ProviderConnectionResult.Unknown, ProviderConnectionAuthMode.Unknown);
        try
        {
            using var doc = JsonDocument.Parse(output);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return unknown;

            bool? signedIn = null;
            string? failure = null;
            var failureSeen = false;
            ProviderConnectionAuthMode? mode = null;
            foreach (var field in doc.RootElement.EnumerateObject())
            {
                switch (field.Name)
                {
                    case "loggedIn":
                        if (field.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return unknown;
                        var reportedSignIn = field.Value.GetBoolean();
                        if (signedIn is not null && signedIn != reportedSignIn) return unknown;
                        signedIn = reportedSignIn;
                        break;
                    case "error":
                        var reportedFailure = field.Value.ValueKind == JsonValueKind.String ? field.Value.GetString() : null;
                        if (failureSeen && failure != reportedFailure) return unknown;
                        failureSeen = true;
                        failure = reportedFailure;
                        break;
                    case "authMethod":
                        var reportedMode = field.Value.ValueKind == JsonValueKind.String ? field.Value.GetString() switch
                        {
                            "claude.ai" or "oauth" => ProviderConnectionAuthMode.OAuth,
                            "api_key" or "apiKey" => ProviderConnectionAuthMode.ApiKey,
                            _ => ProviderConnectionAuthMode.Unknown
                        } : ProviderConnectionAuthMode.Unknown;
                        mode = mode is null || mode == reportedMode ? reportedMode : ProviderConnectionAuthMode.Unknown;
                        break;
                }
            }
            if (failure is "token_expired" or "credentials_expired")
                return signedIn == true ? unknown : (ProviderConnectionResult.Expired, ProviderConnectionAuthMode.Unknown);
            return signedIn switch
            {
                false => (ProviderConnectionResult.SignedOut, mode ?? ProviderConnectionAuthMode.Unknown),
                true when exitCode == 0 => (ProviderConnectionResult.SignedIn, mode ?? ProviderConnectionAuthMode.Unknown),
                _ => unknown
            };
        }
        catch (JsonException)
        {
            return unknown;
        }
    }

    private static bool ReportsCodexApiKeyConfiguration(ReadOnlySpan<char> status)
    {
        const string prefix = "API key configured - ";
        var newline = status.IndexOf('\n');
        if (newline < 0 || !status[(newline + 1)..].SequenceEqual("Authentication is checked when you send a request."))
            return false;

        var line = status[..newline].TrimEnd('\r');
        // Match the released status format and discard the masked key.
        if (!line.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var maskedKey = line[prefix.Length..];
        return maskedKey.SequenceEqual("***") || (maskedKey.Length == 16 && maskedKey[8..11].SequenceEqual("***"));
    }
}
