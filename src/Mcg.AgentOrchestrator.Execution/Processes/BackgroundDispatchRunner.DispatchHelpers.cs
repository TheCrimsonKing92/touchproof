using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed partial class BackgroundDispatchRunner
{
    // The detached dispatch host is the App's __dispatch-run subcommand. The App assembly sits next
    // to this Infrastructure assembly in every run context, so resolve it from the base directory.
    private static string ResolveDispatchHostAssembly() =>
        Path.Combine(AppContext.BaseDirectory, "Mcg.AgentOrchestrator.App.dll");

    internal static bool IsLocalDispatch(TaskDispatchRecord dispatch) =>
        dispatch.WorkerName.Equals("local", StringComparison.OrdinalIgnoreCase);

    private static DispatchSpawnReceipt BuildDispatchSpawnReceipt(TaskDispatchRecord dispatch, IWorkerProvider provider)
    {
        var command = dispatch.Command;
        string? providerSessionId = null;

        if (provider.Identity.Kind == ProviderKind.AnthropicClaudeCli)
        {
            providerSessionId = TryReadClaudeSessionId(command) ?? Guid.NewGuid().ToString();
            if (!ContainsClaudeSessionIdOption(command))
            {
                command = $"{command} --session-id {providerSessionId}";
            }
        }

        return new DispatchSpawnReceipt(
            command,
            providerSessionId,
            TryGetWorktreeHead(dispatch.WorkingDirectory),
            TryGetDirtyStateHash(dispatch.WorkingDirectory));
    }

    private static bool ContainsClaudeSessionIdOption(string command) =>
        Regex.IsMatch(command, @"(?<!\S)--session-id(?!\S)", RegexOptions.CultureInvariant);

    private static string? TryReadClaudeSessionId(string command)
    {
        var match = Regex.Match(
            command,
            @"(?<!\S)--session-id\s+(?:""(?<id>[^""]+)""|'(?<id>[^']+)'|(?<id>\S+))",
            RegexOptions.CultureInvariant);
        return match.Success && match.Groups["id"].Value is { Length: > 0 } value
            ? value
            : null;
    }

    private sealed record DispatchSpawnReceipt(
        string Command,
        string? ProviderSessionId,
        string? WorktreeHeadSha,
        string? DirtyStateHash);
}
