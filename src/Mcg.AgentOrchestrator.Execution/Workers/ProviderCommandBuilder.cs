using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

public static class ProviderCommandBuilder
{
    public const string ClaudeReadOnlyPermissionMode = "dontAsk";
    public const string ClaudeReadOnlyTools = "Read,Glob,Grep,Bash,WebFetch,WebSearch,TodoWrite";
    public const string ClaudeReadOnlyAllowedTools = "Read,Glob,Grep,Bash(git log *),Bash(git diff *),Bash(git show *),Bash(git status *),Bash(git merge-base *),Bash(git rev-parse *),Bash(git blame *),Bash(git ls-files *),Bash(git branch *),Bash(git cat-file *),Bash(rg *),WebFetch,WebSearch,TodoWrite";
    public const string ClaudeReadOnlyDisallowedTools = "Edit,Write,NotebookEdit";

    public static IReadOnlyList<string> Build(
        ProviderKind providerKind,
        string modelAlias,
        string? reasoningEffort,
        string resolvedPermissionMode,
        string resolvedSandboxMode,
        string? workingDirectory,
        string? sessionId = null,
        string? openaiBaseUrl = null,
        string? openaiApiKey = null,
        string? approvalMode = null,
        int repositoryPolicyMaxBytes = 0,
        ClaudeBashAvailability claudeBashAvailability = ClaudeBashAvailability.Available,
        bool allowClaudePlannerWorkerTools = false)
    {
        return providerKind switch
        {
            ProviderKind.OpenAICodexCli or ProviderKind.OpenAICodexLuna => BuildCodex(
                modelAlias,
                reasoningEffort,
                resolvedSandboxMode,
                workingDirectory,
                repositoryPolicyMaxBytes > 0 ? repositoryPolicyMaxBytes : null),
            ProviderKind.OpenAICodexOssCli => BuildCodexOss(
                modelAlias,
                resolvedSandboxMode,
                workingDirectory),
            ProviderKind.AnthropicClaudeCli => BuildClaude(
                modelAlias,
                reasoningEffort,
                resolvedPermissionMode,
                sessionId,
                claudeBashAvailability,
                allowClaudePlannerWorkerTools),
            ProviderKind.OllamaQwenCodeCli => BuildQwen(modelAlias, workingDirectory, openaiBaseUrl, openaiApiKey, approvalMode),
            _ => throw new ArgumentOutOfRangeException(
                nameof(providerKind),
                providerKind,
                "Provider command building is supported only for built-in worker providers.")
        };
    }

    public static bool IsBuiltIn(ProviderKind providerKind) =>
        providerKind is ProviderKind.OpenAICodexCli
            or ProviderKind.OpenAICodexLuna
            or ProviderKind.OpenAICodexOssCli
            or ProviderKind.AnthropicClaudeCli
            or ProviderKind.OllamaQwenCodeCli;

    internal static string BuildDispatchCommandTemplate(
        WorkerProfile profile,
        ProviderKind providerKind,
        IReadOnlyDictionary<string, string?> dispatchVariables,
        Action<string>? diagnosticSink,
        bool allowClaudePlannerWorkerTools)
    {
        // Superseded built-in claude-cli commands are repaired at invocation time and in memory only: the
        // resolved profile drives this one command construction and is never handed to the profile store.
        // A custom template comes back unchanged and keeps taking the legacy path below.
        var resolved = ClaudeCliEffortPolicy.ResolveInvocationProfile(profile, providerKind, diagnosticSink);

        if (!ShouldUseTypedBuiltInCommand(resolved, providerKind) ||
            !HasRequiredBuiltInVariables(providerKind, dispatchVariables))
        {
            // Missing variables must remain as placeholders so the legacy preparation path
            // reports them before it writes the prompt or mutates dispatch state.
            return resolved.CommandTemplate;
        }

        var modelName = GetDispatchVariable(dispatchVariables, "subscriptionModelName");
        var reasoningEffort = GetDispatchVariable(dispatchVariables, "subscriptionReasoningEffort");
        var sandboxMode = GetDispatchVariable(dispatchVariables, "sandboxMode");
        var workingDirectory = GetDispatchVariable(dispatchVariables, "workingDirectory");
        if (providerKind is ProviderKind.OpenAICodexCli or ProviderKind.OpenAICodexLuna &&
            resolved.HasCompleteRepositoryPolicySuppressionContract)
        {
            return string.Join(' ', BuildCodex(
                modelName, reasoningEffort, sandboxMode, workingDirectory, repositoryPolicyMaxBytes: 0));
        }

        return string.Join(
            ' ',
            Build(
                providerKind,
                modelName,
                reasoningEffort,
                GetDispatchVariable(dispatchVariables, "permissionMode"),
                sandboxMode,
                workingDirectory,
                openaiBaseUrl: GetDispatchVariable(dispatchVariables, "openaiBaseUrl"),
                openaiApiKey: GetDispatchVariable(dispatchVariables, "openaiApiKey"),
                approvalMode: GetDispatchVariable(dispatchVariables, "approvalMode"),
                repositoryPolicyMaxBytes: resolved.RepositoryPolicyMaxBytes,
                allowClaudePlannerWorkerTools: allowClaudePlannerWorkerTools));
    }

    private static bool HasRequiredBuiltInVariables(
        ProviderKind providerKind,
        IReadOnlyDictionary<string, string?> variables)
    {
        return providerKind switch
        {
            ProviderKind.OpenAICodexCli or ProviderKind.OpenAICodexLuna =>
                HasKeys(
                    variables,
                    "subscriptionModelName",
                    "subscriptionReasoningEffort",
                    "sandboxMode",
                    "workingDirectory"),
            ProviderKind.OpenAICodexOssCli =>
                HasKeys(variables, "subscriptionModelName", "sandboxMode", "workingDirectory"),
            ProviderKind.AnthropicClaudeCli =>
                HasKeys(variables, "subscriptionModelName", "permissionMode"),
            ProviderKind.OllamaQwenCodeCli =>
                HasKeys(variables, "subscriptionModelName", "workingDirectory", "openaiBaseUrl", "openaiApiKey", "approvalMode"),
            _ => false
        };
    }

    private static bool HasKeys(
        IReadOnlyDictionary<string, string?> variables,
        params string[] names) =>
        names.All(variables.ContainsKey);

    private static bool ShouldUseTypedBuiltInCommand(
        WorkerProfile profile,
        ProviderKind providerKind)
    {
        // The legacy shim remains authoritative for user-persisted and test-local command overrides
        // until Slice 3 rejects custom templates that reuse a built-in profile name.
        return IsBuiltIn(providerKind) &&
            profile.CommandTemplate.Equals(
                WorkerProfileCatalog.Default().GetRequired(profile.Name).CommandTemplate,
                StringComparison.Ordinal);
    }

    private static string GetDispatchVariable(
        IReadOnlyDictionary<string, string?> variables,
        string name) =>
        variables.TryGetValue(name, out var value) ? value ?? string.Empty : string.Empty;

    private static IReadOnlyList<string> BuildCodex(
        string modelAlias,
        string? reasoningEffort,
        string resolvedSandboxMode,
        string? workingDirectory,
        int? repositoryPolicyMaxBytes)
    {
        var command = new List<string>
        {
            "codex",
            "exec",
            "--json",
            "--skip-git-repo-check",
            "--model",
            Expand(modelAlias)
        };
        command.Add("-c");
        command.Add($"model_reasoning_effort={Expand(reasoningEffort)}");
        if (repositoryPolicyMaxBytes is int policyBudget)
        {
            command.Add("-c");
            command.Add($"project_doc_max_bytes={policyBudget}");
        }
        command.Add("--sandbox");
        command.Add(Expand(resolvedSandboxMode));
        AddWorkingDirectory(command, workingDirectory);
        return command;
    }

    private static IReadOnlyList<string> BuildCodexOss(
        string modelAlias,
        string resolvedSandboxMode,
        string? workingDirectory)
    {
        var command = new List<string>
        {
            "codex",
            "exec",
            "--skip-git-repo-check",
            "--oss",
            "--local-provider",
            "ollama",
            "--model",
            Expand(modelAlias),
            "--sandbox",
            Expand(resolvedSandboxMode)
        };
        AddWorkingDirectory(command, workingDirectory);
        return command;
    }

    private static IReadOnlyList<string> BuildClaude(
        string modelAlias,
        string? reasoningEffort,
        string resolvedPermissionMode,
        string? sessionId,
        ClaudeBashAvailability claudeBashAvailability,
        bool allowPlannerWorkerTools)
    {
        var isReadOnly = string.Equals(resolvedPermissionMode, "plan", StringComparison.Ordinal);
        var command = new List<string>
        {
            "claude",
            "-p",
            "--model",
            Expand(modelAlias),
            "--permission-mode",
            Expand(isReadOnly ? ClaudeReadOnlyPermissionMode : resolvedPermissionMode)
        };
        // Same position the built-in template puts it in, so this stays byte-identical to the legacy
        // substitution path. An unset effort adds no tokens at all - never an empty operand.
        if (!string.IsNullOrWhiteSpace(reasoningEffort))
        {
            command.Add(ClaudeCliEffortPolicy.EffortFlag);
            command.Add(Expand(reasoningEffort));
        }

        var readOnlyAllowedTools = allowPlannerWorkerTools
            ? ClaudeReadOnlyAllowedTools + ",Bash(wt read *),Bash(wt find *),Bash(wt --help*)"
            : ClaudeReadOnlyAllowedTools;
        var toolLists = ClaudeBashToolLists.Apply(
            claudeBashAvailability,
            isReadOnly ? ClaudeReadOnlyTools : string.Empty,
            isReadOnly ? readOnlyAllowedTools : string.Empty,
            isReadOnly ? ClaudeReadOnlyDisallowedTools : string.Empty);
        if (isReadOnly)
        {
            command.Add("--restricted");
            command.Add("--tools");
            command.Add(Expand(toolLists.Tools));
            command.Add("--allowed-tools");
            command.Add(Expand(toolLists.AllowedTools));
            command.Add("--disallowed-tools");
            command.Add(Expand(toolLists.DisallowedTools));
        }
        else if (!string.IsNullOrEmpty(toolLists.DisallowedTools))
        {
            command.Add("--disallowed-tools");
            command.Add(Expand(toolLists.DisallowedTools));
        }
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            command.Add("--session-id");
            command.Add(sessionId);
        }

        return command;
    }

    private static IReadOnlyList<string> BuildQwen(
        string modelAlias,
        string? workingDirectory,
        string? openaiBaseUrl,
        string? openaiApiKey,
        string? approvalMode)
    {
        var command = new List<string>
        {
            $"$env:OPENAI_BASE_URL={Expand(openaiBaseUrl)};",
            $"$env:OPENAI_API_KEY={Expand(openaiApiKey)};",
            $"$env:OPENAI_MODEL={Expand(modelAlias)};"
        };
        command.Add("Set-Location");
        command.Add($"{Expand(workingDirectory)};");
        command.Add("qwen");
        command.Add("--bare");
        command.Add("--approval-mode");
        command.Add(Expand(approvalMode));
        command.Add("--input-format");
        command.Add("text");
        return command;
    }

    private static void AddWorkingDirectory(List<string> command, string? workingDirectory)
    {
        command.Add("--cd");
        command.Add(Expand(workingDirectory));
    }

    private static string Expand(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : Quote(value);

    private static string Quote(string value) => $"'{value.Replace("'", "''")}'";
}
