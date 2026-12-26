using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Infrastructure;
using static FixtureRepositoryWriter;
using static InProcessGitRepositoryStateCauses;
using static WorkerDispatchTestsSeededRepositoryFactory;

// The hand-written fixture funnel serves bounded show reads and clean merge and
// revert forms using the loose repository writer. Real Git parity tests pin the
// maintained forms, and the equivalence script covers every registered shape.
// Unsupported forms fall through to Git before any write.
// Test-host-only controls. No product component reads these variables or this mutable scope.
internal static class InProcessGitFunnel
{
    internal const string DisableVariable = "MCG_TEST_GIT_FUNNEL_REAL";
    internal const string RecorderVariable = "MCG_TEST_GIT_FUNNEL_RECORD";
    private static readonly bool Disabled = Environment.GetEnvironmentVariable(DisableVariable) == "1";
    private static readonly string? RecordingPath = Environment.GetEnvironmentVariable(RecorderVariable);
    private static readonly object RecordingLock = new();
    private static readonly AsyncLocal<Scope?> CurrentScope = new();
    private static readonly AsyncLocal<(string Cause, bool Checkout)?> RepositoryStateRefusal = new();
    private static string? EffectiveRecordingPath => CurrentScope.Value?.RecordingOverride ?? RecordingPath;
    internal static bool RealGitOnly => Disabled || CurrentScope.Value?.RealOnly == true;
    internal static bool PreservesCensusLaunches => CurrentScope.Value?.PreservesCensusLaunches == true;
    internal static readonly string[] ServedShapes = ["init", "config-set", "add-all", "add-paths", "commit-message", "commit-pathspec",
        "checkout-new", "switch-new", "branch-create", "update-ref", "rev-parse", "add-detached-path",
        "worktree-list-porcelain", "worktree-add", "status-porcelain", "diff-head-clean",
        "show-ref-verify", "show-blob", "show-commit-date", "merge-fast-forward", "merge-commit", "revert",
        "merge-base-is-ancestor", "merge-base", "rev-list-count", "rev-list-parents", "update-index-refresh",
        "symbolic-ref-head-read", "symbolic-ref-head-set"];
    private static readonly HashSet<string> EnvironmentKeys = new(StringComparer.Ordinal)
    {
        "GIT_AUTHOR_DATE", "GIT_COMMITTER_DATE", "GIT_AUTHOR_NAME", "GIT_AUTHOR_EMAIL",
        "GIT_COMMITTER_NAME", "GIT_COMMITTER_EMAIL", "GIT_PAGER"
    };
    private static readonly HashSet<string> RecordedOptions = new(StringComparer.Ordinal)
    {
        "-c", "-C", "-m", "-b", "-A", "-q", "--quiet", "--all", "--local", "--get", "--list",
        "--initial-branch", "--allow-empty", "--verify", "--porcelain", "--stage", "--format", "--name-only", "-r"
    };

    internal static DeclineReason? EligibilityDecline(bool hasSeamOrHook, bool hasCounter,
        IReadOnlyDictionary<string, string>? environment) =>
        RealGitOnly ? DeclineReason.RealOnly :
        hasSeamOrHook ? DeclineReason.SeamOrHook :
        hasCounter ? DeclineReason.LaunchCounter :
        environment is not null && (environment.Count == 0 || !environment.Keys.All(EnvironmentKeys.Contains))
            ? DeclineReason.Environment : null;

    internal static Scope Observe(bool realOnly = false) => new(realOnly);
    internal static IDisposable PreserveCensusLaunches() => new Scope(realOnly: false, preserveCensusLaunches: true);
    internal static IDisposable ServeAcceptanceHomeAdd() => new Scope(realOnly: false, preserveCensusLaunches: false);
    internal static IDisposable ServeAcceptanceFixtureSetup() => new Scope(realOnly: false, preserveCensusLaunches: false);
    internal static IDisposable RecordTo(string path) => new Scope(realOnly: false, recordingOverride: path);

    internal sealed class Scope : IDisposable
    {
        private readonly Scope? previous;
        private readonly object sync = new();
        private readonly List<string> served = [];
        private readonly List<LaunchRecord> launched = [];
        internal bool RealOnly { get; }
        internal bool PreservesCensusLaunches { get; }
        internal string? RecordingOverride { get; }
        internal string[] Served { get { lock (sync) return served.ToArray(); } }
        internal string[] Launched { get { lock (sync) return launched.Select(item => item.Command).ToArray(); } }
        internal LaunchRecord[] LaunchRecords { get { lock (sync) return launched.ToArray(); } }
        internal event Action? Launching;
        internal Scope(bool realOnly, bool? preserveCensusLaunches = null, string? recordingOverride = null)
        {
            previous = CurrentScope.Value;
            RealOnly = realOnly || previous?.RealOnly == true;
            PreservesCensusLaunches = preserveCensusLaunches ?? previous?.PreservesCensusLaunches ?? false;
            RecordingOverride = recordingOverride ?? previous?.RecordingOverride;
            CurrentScope.Value = this;
        }
        internal void Record(string shape) { lock (sync) served.Add(shape); previous?.Record(shape); }
        internal void RecordLaunch(LaunchRecord launch)
        {
            Launching?.Invoke();
            lock (sync) launched.Add(launch);
            previous?.RecordLaunch(launch);
        }
        public void Dispose()
        {
            if (ReferenceEquals(CurrentScope.Value, this)) CurrentScope.Value = previous;
        }
    }

    internal static void RecordLaunch(IReadOnlyList<string> arguments, DeclineReason reason, bool hasLaunchCounter) =>
        Record(arguments, reason, shape: null, hasLaunchCounter);

    internal static void RecordDirectLaunch(IReadOnlyList<string> arguments, DeclineReason reason, bool hasLaunchCounter) =>
        Record(arguments, reason, shape: null, hasLaunchCounter, observeFallback: false);

    private static void Record(IReadOnlyList<string> arguments, DeclineReason? reason, string? shape,
        bool hasLaunchCounter = false, bool observeFallback = true)
    {
        var repositoryStateRefusal = RepositoryStateRefusal.Value;
        if (repositoryStateRefusal is not null) RepositoryStateRefusal.Value = null;
        var launchScope = reason is not null && observeFallback ? CurrentScope.Value : null;
        var recordingPath = EffectiveRecordingPath;
        if (recordingPath is null && launchScope is null) return;
        var commandIndex = 0;
        while (commandIndex + 2 < arguments.Count && arguments[commandIndex] is "-c" or "-C") commandIndex += 2;
        var command = commandIndex < arguments.Count && Regex.IsMatch(arguments[commandIndex], "^[a-z][a-z-]*$")
            ? arguments[commandIndex] : "<other>";
        if (reason is { } decline)
        {
            shape = decline == DeclineReason.UnsupportedShape ? null : IdentifyShape(arguments.Skip(commandIndex).ToArray());
            launchScope?.RecordLaunch(new(command, ReasonName(decline), shape));
        }
        if (recordingPath is null) return;
        // Values following options remain masked even when a message happens to look like an option.
        var valueNext = false;
        var tokens = new List<string>();
        for (var index = 0; index < arguments.Count; index++)
        {
            var arg = arguments[index];
            var option = arg.Split('=')[0];
            if (index == commandIndex) { tokens.Add(command); valueNext = false; }
            else if (valueNext) { tokens.Add("<value>"); valueNext = false; }
            else if (RecordedOptions.Contains(option))
            {
                tokens.Add(option + (arg.Contains('=') ? "=<value>" : ""));
                valueNext = !arg.Contains('=') && option is "-c" or "-C" or "-m" or "-b" or "--initial-branch";
            }
            else tokens.Add("<value>");
        }
        var measured = hasLaunchCounter || PreservesCensusLaunches;
        var scope = measured ? "in-scope" : "outside-scope";
        var disposition = reason is null ? "served" : "launched";
        var declineName = reason is { } value ? ReasonName(value) : "-";
        var refusal = reason == DeclineReason.RepositoryState ? command switch
        {
            "checkout" => repositoryStateRefusal is { Checkout: true } checkoutRefusal ? checkoutRefusal.Cause : "other",
            "commit" or "worktree" or "show" => repositoryStateRefusal?.Cause
                ?? throw new InvalidOperationException($"Missing repository-state refusal cause for Git {command}."),
            _ => "-"
        } : "-";
        lock (RecordingLock)
            File.AppendAllText(recordingPath, $"{disposition}\t{command}\t{string.Join(' ', tokens)}\t{scope}\t{declineName}\t{shape ?? "-"}\t{refusal}\n");
    }

    internal static bool Refuse(string cause, bool checkout = false)
    {
        if (EffectiveRecordingPath is not null) RepositoryStateRefusal.Value = (cause, checkout);
        return false;
    }

    internal static bool TryServe(string root, IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string>? environment, Func<string> nativeGit, out GitProbeResult result) =>
        TryServe(root, args, environment, nativeGit, out result, out _);

    internal static bool TryServe(string root, IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string>? environment, Func<string> nativeGit, out GitProbeResult result,
        out DeclineReason? decline)
    {
        if (RepositoryStateRefusal.Value is not null) RepositoryStateRefusal.Value = null;
        result = null!;
        var candidateShape = IdentifyShape(args);
        // History and symbolic HEAD shapes are fixture operations. A caller outside a
        // Git repository keeps the generic unsupported-shape fallback.
        if (candidateShape is not null && args[0] is ("merge-base" or "rev-list" or "symbolic-ref") &&
            !Path.Exists(Path.Combine(root, ".git"))) candidateShape = null;
        decline = candidateShape is null ? DeclineReason.UnsupportedShape :
            ArgumentsRefused(args, candidateShape) ? DeclineReason.ParseRefused : DeclineReason.RepositoryState;
        if (decline != DeclineReason.RepositoryState) return false;

        Action? action;
        Func<string>? readOutput;
        string output, error, shape;
        int exit;
        try
        {
            if (!TryPlan(new(root), args, environment, nativeGit,
                out action, out output, out error, out shape, out readOutput, out exit, out var plannerDecline))
            {
                decline = plannerDecline;
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or FormatException or OverflowException)
        {
            if (ex is ArgumentException or FormatException or OverflowException)
            {
                decline = DeclineReason.ParseRefused;
                return false;
            }
            return Refuse(PlannerIoError); // Planning has performed no writes.
        }
        try { action!(); output = readOutput?.Invoke() ?? output; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            // A write may already be visible. Never retry a partially executed operation with git.
            exit = 128;
            output = "";
            error = "fatal: in-process fixture write failed: " + ex.Message + "\n";
        }
        decline = null;
        CurrentScope.Value?.Record(shape);
        Record(args, reason: null, shape);
        result = new("git " + string.Join(' ', args) + " [fixture writer]", true, exit, output, error, false, false,
            EnvironmentContract: "served=fixture-writer; repositorySelection=unset", Arguments: args,
            RepositoryDirectory: Path.GetFullPath(root), StandardOutputByteCount: Encoding.UTF8.GetByteCount(output),
            StandardErrorByteCount: Encoding.UTF8.GetByteCount(error),
            Classification: exit == 0 ? GitProbeClassification.Success : GitProbeClassification.NonZeroExit,
            Observations: new(new(), new(), new()));
        return true;
    }

    private static bool TryPlan(FixtureRepositoryWriter writer, IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string>? environment, Func<string> nativeGit,
        out Action? action, out string output, out string error, out string shape, out Func<string>? readOutput, out int exit,
        out DeclineReason decline)
    {
        action = null; readOutput = null; output = error = shape = ""; exit = 0;
        decline = DeclineReason.RepositoryState;
        if (args[0] == "init")
        {
            // The installed templates and config format are platform-specific. Other hosts use git.
            if (!OperatingSystem.IsWindows() || !Directory.Exists(writer.Root) ||
                Path.Exists(writer.DotGit) ||
                Directory.EnumerateFileSystemEntries(writer.Root).Any(path =>
                    (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)) return false;
            if (!TryReadInitArguments(args, out var quiet, out var branch, out var emptyTemplate)) return false;
            FixtureRepositoryWriter.ValidateRef("refs/heads/" + branch);
            if (!ValidBranch(branch)) return false;
            if (emptyTemplate)
            {
                action = () => writer.Initialize(branch);
            }
            else
            {
                var install = Path.GetDirectoryName(Path.GetDirectoryName(nativeGit()));
                var templates = Path.Combine(install ?? "", "mingw64", "share", "git-core", "templates");
                if (!Directory.Exists(templates) || File.Exists(Path.Combine(templates, "config"))) return false;
                action = () => writer.Initialize(branch, templates);
            }
            output = quiet ? "" : "Initialized empty Git repository in " + writer.DotGit.Replace('\\', '/') + "/\n";
            shape = "init";
            return true;
        }

        if (IsMetadataForm(args))
        {
            if (!TryReadMetadata(writer, args, out output)) return false;
            action = () => { };
            shape = "rev-parse-metadata";
            return true;
        }

        var preserveCensusLaunches = PreservesCensusLaunches;
        var censusShapeEligible = OperatingSystem.IsWindows() && !preserveCensusLaunches;
        var detached = writer.IsLinkedWorktree && writer.HeadReference() is null;
        var showRead = args[0] is "show-ref" or "show";
        var mergeOrRevert = args[0] is "merge" or "revert";
        var rankedRemainder = args[0] is "merge-base" or "rev-list" or "update-index" or "symbolic-ref";
        var censusCommand = showRead || mergeOrRevert || rankedRemainder ||
            args[0] is "worktree" or "status" or "diff" || detached && args[0] == "add";
        var censusWrite = SeparatedAddOffset(args) != 0 || args is
            ["checkout", _] or ["checkout", "-b", _, _] or ["branch", "-M", _];
        var historyLog = InProcessGitHistoryReadForms.MatchesLog(args);
        var historyParents = InProcessGitHistoryReadForms.IsParentsLimited(args);
        var treeListing = InProcessGitTreeListingForms.Matches(args);
        var quietHead = args is ["symbolic-ref", "-q", "HEAD"];
        if ((censusCommand || censusWrite || InProcessGitConfigReadForms.Matches(args) ||
            historyLog || args is ["rev-parse", "--abbrev-ref", "HEAD"] ||
            InProcessGitRemoteConfigForms.Matches(args) || treeListing || args is ["stash", "list"]) &&
            !censusShapeEligible)
        {
            if (!preserveCensusLaunches) return Refuse(UnsupportedHost);
            decline = DeclineReason.LaunchCounter;
            return false;
        }
        if (writer.IsLinkedWorktree && !showRead && !historyLog && !historyParents && !treeListing && !quietHead &&
            args[0] is not ("add" or "commit" or "rev-parse" or "worktree" or "status" or "diff"))
        {
            return Refuse(LinkedWorktreeCaller, checkout: args[0] == "checkout");
        }
        var allowAutoMergeTree = args[0] is "add" or "status" or "diff";
        var showBlob = args is ["show", var operand] && operand.Contains(':');
        var listWorktrees = args is ["worktree", "list", "--porcelain"] or ["worktree", "list", "--porcelain", "-z"];
        if (!SafeRepository(writer, out var config, allowDetached: censusCommand || historyLog || treeListing ||
                args is ["rev-parse", "--abbrev-ref", "HEAD"], allowAutoMergeTree: allowAutoMergeTree,
                allowDisabledReflogs: args[0] == "symbolic-ref", allowCommitInProgress: showBlob || listWorktrees,
                readsStagedCommit: args is ["commit", "-m", _]))
            return false;
        if (historyParents)
        {
            shape = "rev-list-parents-n";
            return InProcessGitHistoryReadForms.TryPlanParents(writer, args, config, out action, out output, out exit);
        }
        if (quietHead)
        {
            action = () => { }; shape = "symbolic-ref-head-quiet";
            return InProcessGitSymbolicHeadQuietForms.TryRead(writer, out output, out exit);
        }
        if (rankedRemainder)
            return InProcessGitRankedRemainderForms.TryPlan(writer, args, config, out action, out output, out shape, out exit);
        if (showRead)
        {
            var packedRefs = Path.Combine(writer.CommonDirectory, "packed-refs");
            // A revision:path read uses the selected tree and never consumes the active operation or index.
            if (!showBlob && HasCommitInProgress(writer.GitDirectory)) return Refuse(CommitInProgress);
            if (GitRevisionReader.WorkTreeMetadataEntryExists(packedRefs) ||
                GitRevisionReader.WorkTreeMetadataEntryExists(packedRefs + ".lock"))
                return Refuse(PackedRefs);
            action = () => { };
            if (args is ["show-ref"])
            {
                shape = "show-ref-list";
                return InProcessGitRefListingForms.TryRead(writer, out output, out exit);
            }
            return InProcessGitShowReadForms.TryPlan(writer, args, out output, out error, out shape, out exit);
        }
        if (args[0] == "worktree")
        {
            var doubleForce = InProcessGitWorktreeDoubleForceForms.Matches(args);
            return PlanWorktree(writer, doubleForce ? InProcessGitWorktreeDoubleForceForms.Normalize(args) : args,
                environment, config, listWorktrees, doubleForce, out action, out output, out error, out shape, out exit);
        }
        if (InProcessGitConfigReadForms.Matches(args))
        {
            action = () => { }; shape = "config-get";
            return InProcessGitConfigReadForms.TryRead(args, config, environment, out output);
        }
        if (historyLog)
        {
            action = () => { }; shape = IdentifyShape(args)!;
            return InProcessGitHistoryReadForms.TryReadLog(writer, args, out output);
        }
        if (args is ["rev-parse", "--abbrev-ref", "HEAD"])
        {
            action = () => { }; shape = "rev-parse-abbrev-head";
            return InProcessGitRevParseOptionForms.TryRead(writer, out output);
        }
        if (InProcessGitRemoteConfigForms.Matches(args))
        {
            shape = "remote-add";
            return InProcessGitRemoteConfigForms.TryPlan(writer, args, environment, out action);
        }
        if (treeListing)
        {
            action = () => { }; shape = "ls-tree-recursive";
            return InProcessGitTreeListingForms.TryRead(writer, args, out output);
        }
        if (args is ["stash", "list"])
        {
            action = () => { }; shape = "stash-list-empty";
            return InProcessGitEmptyStashForms.CanList(writer);
        }
        if (args[0] == "config")
        {
            var offset = args.Count > 1 && args[1] == "--local" ? 2 : 1;
            if (args.Count != offset + 2) return false;
            var key = args[offset];
            var value = args[offset + 1];
            if (!TryEncodeConfigValue(key, value, out var encoded) ||
                key.Equals("core.hookspath", StringComparison.OrdinalIgnoreCase) && !IsInertHooksDirectory(value)) return false;
            var bytes = SetConfig(File.ReadAllText(Path.Combine(writer.GitDirectory, "config")), key, encoded);
            action = () => FixtureRepositoryWriter.AtomicWrite(Path.Combine(writer.GitDirectory, "config"), Encoding.UTF8.GetBytes(bytes));
            shape = "config-set";
            return true;
        }
        if (args[0] == "rev-parse")
        {
            var index = RevisionOffset(args);
            if (index != args.Count - 1) return false;
            var revision = args[index];
            if (!GitRefFileResolver.TryResolve(writer.Root, revision, out var id, _ => null) &&
                (!TryReadFixtureRevision(writer, revision, out id) || Path.Exists(Path.Combine(writer.Root, revision)))) return false;
            action = () => { }; output = id + "\n"; shape = "rev-parse";
            return true;
        }
        if (!writer.TryReadIndex(out var staged))
        {
            if (args[0] == "checkout") return Refuse(DirtyOrUnreadableWorkingTree, checkout: true);
            return Refuse(UnreadableIndex);
        }
        if (mergeOrRevert)
            return InProcessGitMergeRevertForms.TryPlan(writer, args, environment, config, staged,
                out action, out shape, out readOutput);
        if (args[0] == "add")
        {
            var offset = SeparatedAddOffset(args);
            if (offset != 0)
                return PlanGeneralAdd(writer, args, staged, config, out action, out shape,
                    pathOffset: offset, force: offset == 3);
            if (detached)
            {
                if (HasCommitInProgress(writer.GitDirectory, allowAutoMergeTree: true) ||
                    writer.ReadHeadId() is not { } detachedId) return false;
                writer.ReadObject(detachedId, "commit");
                if (args.Count == 2 && !args[1].StartsWith('-') && SafeFixturePath(args[1]) &&
                    SafeFileLocation(writer.Root, args[1]) &&
                    PlanAdd(writer, args, staged, out action, out _))
                {
                    shape = "add-detached-path";
                    return true;
                }
            }
            else if (PlanAdd(writer, args, staged, out action, out shape)) return true;
            return censusShapeEligible && PlanGeneralAdd(writer, args, staged, config, out action, out shape);
        }
        if (args[0] is "status" or "diff")
            return PlanWorktreeRead(writer, args, staged, config, out action, out output, out shape);
        var reference = writer.HeadReference();
        if (reference is null) return Refuse(HeadNotBranch);
        var head = writer.ReadRef(reference);
        var previous = head is null ? new Dictionary<string, string>(StringComparer.Ordinal) : writer.ReadCommitFiles(head);

        if (args[0] == "commit")
            return PlanCommit(writer, args, environment, config, reference, head, previous, staged, out action, out output, out shape, out readOutput);
        if (args is ["checkout", _] or ["checkout", "-b", _, _])
        {
            if (head is null ||
                !PlanCheckout(writer, args, environment, config, reference, head, previous, staged, out action, out error))
                return false;
            shape = args.Count == 2 ? "checkout-existing" : "checkout-new";
            return true;
        }
        if (args is ["branch", "-M", var renamed])
        {
            if (!PlanBranchRename(writer, renamed, environment, config, reference, head, out action))
                return false;
            shape = "branch-rename";
            return true;
        }
        if (args.Count == 3 && (args[0] == "checkout" && args[1] == "-b" || args[0] == "switch" && args[1] == "-c"))
        {
            var branch = args[2];
            if (!ValidBranch(branch)) return false;
            var nextRef = "refs/heads/" + branch;
            FixtureRepositoryWriter.ValidateRef(nextRef);
            if (RefExists(writer, nextRef) || !EqualFiles(staged, previous) ||
                staged.Any(pair => !File.Exists(Path.Combine(writer.Root, pair.Key)) ||
                    !writer.ReadObject(pair.Value, "blob").SequenceEqual(File.ReadAllBytes(Path.Combine(writer.Root, pair.Key))))) return false;
            if (!TryIdentity("COMMITTER", environment, config, out var who)) return false;
            action = () =>
            {
                if (head is not null)
                {
                    writer.WriteRef(nextRef, head);
                    writer.AppendReflog(nextRef, null, head, who, "branch: Created from HEAD");
                    writer.AppendReflog("HEAD", head, head, who, $"checkout: moving from {reference[11..]} to {branch}");
                }
                writer.WriteHead(branch);
            };
            error = $"Switched to a new branch '{branch}'\n";
            shape = args[0] == "checkout" ? "checkout-new" : "switch-new";
            return true;
        }
        if (args[0] == "branch" && args.Count is 2 or 3 && !args[1].StartsWith('-') && head is not null)
        {
            if (!ValidBranch(args[1])) return false;
            var target = "refs/heads/" + args[1];
            FixtureRepositoryWriter.ValidateRef(target);
            if (RefExists(writer, target) || !GitRefFileResolver.TryResolve(writer.Root, args.Count == 3 ? args[2] : "HEAD", out var id, _ => null)) return false;
            // Validate type and support only branch starts backed by a loose commit.
            writer.ReadObject(id, "commit");
            if (!TryIdentity("COMMITTER", environment, config, out var who)) return false;
            action = () =>
            {
                writer.WriteRef(target, id);
                writer.AppendReflog(target, null, id, who, "branch: Created from " + (args.Count == 3 ? args[2] : reference[11..]));
            };
            shape = "branch-create";
            return true;
        }
        if (args[0] == "update-ref" && args.Count is 3 or 4 && args[1].StartsWith("refs/heads/", StringComparison.Ordinal))
        {
            var target = args[1];
            FixtureRepositoryWriter.ValidateRef(target);
            if (!SafeLocation(writer.CommonDirectory, target)) return false;
            var old = writer.ReadRef(target);
            if (File.Exists(Path.Combine(writer.GitDirectory, "packed-refs")) ||
                args.Count == 4 && args[3] != (old ?? new string('0', 40))) return false;
            writer.ReadObject(args[2], "commit");
            if (!TryIdentity("COMMITTER", environment, config, out var who)) return false;
            action = () =>
            {
                writer.WriteRef(target, args[2]);
                if (old != args[2])
                {
                    writer.AppendReflog(target, old, args[2], who, "");
                    if (target == reference) writer.AppendReflog("HEAD", old, args[2], who, "");
                }
            };
            shape = "update-ref";
            return true;
        }
        return false;
    }

    private static bool PlanWorktree(FixtureRepositoryWriter writer, IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string>? environment, Dictionary<string, string> config, bool list, bool doubleForce,
        out Action? action, out string output, out string error, out string shape, out int exit)
    {
        action = null; output = error = shape = ""; exit = 0;
        var remove = args is ["worktree", "remove", _] or ["worktree", "remove", "--force", _];
        if (!list && writer.IsLinkedWorktree) return Refuse(LinkedWorktreeCaller);
        if (!list && !remove && (args.Count < 2 || args[1] != "add")) return Refuse(WorktreeArguments);
        if (!TryReadWorktrees(writer, allowAnnotations: list, out var worktrees, allowCommitInProgress: list || doubleForce))
            return false;
        if (list)
        {
            var separator = args.Count == 4 ? '\0' : '\n';
            // Entries have ASCII paths. Git sorts linked worktrees by slash-form path with ASCII case folding.
            var orderedWorktrees = worktrees.Skip(1)
                .OrderBy(entry => entry.Root.Replace('\\', '/').ToLowerInvariant(), StringComparer.Ordinal)
                .Prepend(worktrees[0]);
            output = string.Concat(orderedWorktrees.Select(entry =>
                $"worktree {entry.Root.Replace('\\', '/')}{separator}HEAD {entry.Id}{separator}" +
                (entry.Reference is null ? "detached" : "branch " + entry.Reference) + separator +
                (entry.LockReason is null ? "" : (entry.LockReason.Length == 0 ? "locked" : "locked " + entry.LockReason) + separator) +
                (entry.Prunable ? "prunable gitdir file points to non-existent location" + separator : "") + separator));
            action = () => { }; shape = "worktree-list-porcelain";
            return true;
        }
        if (remove)
        {
            if (!PlanWorktreeRemoval(args[^1], config, worktrees, doubleForce, out action)) return false;
            shape = doubleForce ? "worktree-remove-double-force" : "worktree-remove";
            return true;
        }

        var createBranch = args.Count == 6 && args[2] == "-b";
        var detach = args.Count == 5 && args[2] == "--detach";
        if (!createBranch && !detach && args.Count != 4) return Refuse(WorktreeArguments);
        var target = args[^2];
        var start = args[^1];
        if (target.Length == 0 || target.StartsWith('-') || start.StartsWith('-') ||
            Path.IsPathRooted(target) && !Path.IsPathFullyQualified(target)) return Refuse(WorktreeArguments);
        var ambiguous = !GitRefFileResolver.TryResolve(writer.Root, start, out var id, _ => null) &&
            !(createBranch && TryResolveValidatedWorktreeStart(writer, start, out id));
        if (ambiguous && (!detach || !TryResolveAmbiguousWorktreeStart(writer, start, out id)))
            return RefuseUnresolvedWorktreeStart(start);
        target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target, writer.Root));
        var volume = Path.GetPathRoot(target)!;
        var name = Path.GetFileName(target);
        if (!SafeFixturePath(name) || !SafeLocation(volume, Path.GetRelativePath(volume, target)) ||
            target.Any(c => c is < ' ' or > '~' or '"') ||
            target.StartsWith(writer.CommonDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return Refuse(UnsafeWorktreeTarget);
        var registration = Path.Combine(writer.CommonDirectory, "worktrees", name);
        if (Path.Exists(registration)) return Refuse(WorktreeRegistrationExists);
        if (!SafeLocation(writer.CommonDirectory, Path.GetRelativePath(writer.CommonDirectory, registration)))
            return Refuse(UnsafeWorktreeRegistration);

        var branch = createBranch ? args[3] : start;
        var reference = detach ? null : "refs/heads/" + branch;
        if (reference is not null)
        {
            if (!ValidBranch(branch)) return Refuse(InvalidWorktreeBranch);
            FixtureRepositoryWriter.ValidateRef(reference);
            if (worktrees.Any(entry => string.Equals(entry.Reference, reference, StringComparison.OrdinalIgnoreCase)))
                return Refuse(WorktreeBranchCheckedOut);
            if (!SafeFileLocation(writer.CommonDirectory, reference) || !SafeFileLocation(writer.CommonDirectory, "logs/" + reference))
                return Refuse(UnsafeMetadata);
            if (createBranch ? RefExists(writer, reference) : writer.ReadRef(reference) != id)
                return createBranch ? Refuse(WorktreeBranchExists) : RefuseUnresolvedWorktreeStart(start);
        }
        var abbreviation = Abbreviate(writer, id);
        error = detach ? $"Preparing worktree (detached HEAD {abbreviation})\n" :
            createBranch ? $"Preparing worktree (new branch '{branch}')\n" : $"Preparing worktree (checking out '{branch}')\n";
        if (File.Exists(target) || Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
        {
            // Git creates the branch before checking the destination for -b.
            var slashTarget = target.Replace('\\', '/');
            if (createBranch || ambiguous || args[^2].Replace('\\', '/') != slashTarget) return Refuse(OccupiedWorktreeTarget);
            writer.ReadObject(id, "commit");
            error += $"fatal: '{slashTarget}' already exists\n";
            action = () => { };
            shape = "worktree-add-occupied";
            exit = 128;
            return true;
        }
        if (!TryIdentity("COMMITTER", environment, config, out var identity)) return Refuse(UnsupportedIdentity);
        var blobs = writer.ReadCommitFiles(id);
        foreach (var path in blobs.Keys)
        {
            if (IsAttributesFile(path)) return Refuse(AttributesFile);
            if (!SafeFixturePath(path)) return Refuse(UnsupportedTreePath);
        }
        if (blobs.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != blobs.Count)
            return Refuse(CaseCollidingTreePaths);
        var contents = blobs.ToDictionary(pair => pair.Key, pair => writer.ReadObject(pair.Value, "blob"), StringComparer.Ordinal);
        var commit = new UTF8Encoding(false, true).GetString(writer.ReadObject(id, "commit"));
        var messageStart = commit.IndexOf("\n\n", StringComparison.Ordinal);
        if (messageStart < 0) return Refuse(UnsupportedWorktreeCommitMessage);
        var message = commit[(messageStart + 2)..];
        var subject = message.Split('\n')[0];
        if (!SimpleValue(subject) || message.Length > subject.Length + 1 && message[subject.Length + 1] != '\n')
            return Refuse(UnsupportedWorktreeCommitMessage);
        output = $"HEAD is now at {abbreviation} {subject}\n";
        if (ambiguous)
        {
            var warning = $"warning: refname '{start}' is ambiguous.\n";
            error = warning + warning + error + warning;
        }
        action = () =>
        {
            if (createBranch)
            {
                writer.WriteRef(reference!, id);
                writer.AppendReflog(reference!, null, id, identity, "branch: Created from " + start);
            }
            writer.CreateLinkedWorktree(target, registration, reference, id, contents, blobs, identity);
        };
        shape = ambiguous ? "worktree-add-ambiguous" : "worktree-add";
        return true;
    }

    private static bool RefuseUnresolvedWorktreeStart(string start)
    {
        if (EffectiveRecordingPath is null) return false;

        // Classify the operand by syntax without recording any part of it.
        var kind = start switch
        {
            "" => "empty",
            "HEAD" => "head",
            _ when start.StartsWith("refs/heads/", StringComparison.Ordinal) => "qualified-branch",
            _ when start.StartsWith("refs/tags/", StringComparison.Ordinal) => "qualified-tag",
            _ when start.StartsWith("refs/remotes/", StringComparison.Ordinal) => "qualified-remote",
            _ when start.StartsWith("refs/", StringComparison.Ordinal) => "other-qualified-ref",
            _ when start.Length is 40 or 64 && start.All(char.IsAsciiHexDigit) => "full-object-id",
            _ when start.Length is >= 4 and < 40 && start.All(char.IsAsciiHexDigit) => "hex-prefix",
            _ when ValidBranchArgument(start) => "ref-name",
            _ => "revision-expression-or-invalid"
        };
        return Refuse(UnresolvedWorktreeStart + ":" + kind);
    }

    private static bool TryResolveAmbiguousWorktreeStart(FixtureRepositoryWriter writer, string start, out string id)
    {
        id = "";
        if (!SafeFixturePath(start) || !ValidBranch(start) || start.All(char.IsAsciiHexDigit)) return false;
        var tag = "refs/tags/" + start;
        var branch = "refs/heads/" + start;
        var common = writer.CommonDirectory;
        if (!SafeFileLocation(common, tag) || !SafeFileLocation(common, branch) ||
            new[] { start, "refs/" + start, "refs/remotes/" + start, "refs/remotes/" + start + "/HEAD" }
                .Any(path => File.Exists(Path.Combine(common, path)) || Path.Exists(Path.Combine(common, path + ".lock"))))
            return false;
        var tagId = writer.ReadRef(tag);
        var branchId = writer.ReadRef(branch);
        if (tagId is null || branchId is null || tagId == branchId) return false;
        writer.ReadObject(tagId, "commit");
        writer.ReadObject(branchId, "commit");
        id = tagId;
        return true;
    }

    private static bool TryResolveValidatedWorktreeStart(FixtureRepositoryWriter writer, string start, out string id)
    {
        id = "";
        // SafeRepository has already validated the fixture config, including its inert hooks path and
        // stat settings. The general ref reader conservatively declines some of those settings.
        if (start != "HEAD" && (!SafeFixturePath(start) || !ValidBranchArgument(start))) return false;
        string[] candidates = [start, "refs/" + start, "refs/tags/" + start, "refs/heads/" + start,
            "refs/remotes/" + start, "refs/remotes/" + start + "/HEAD"];
        if (candidates.Any(candidate => !SafeLocation(writer.CommonDirectory, candidate))) return false;
        try { return TryReadFixtureRevision(writer, start, out id); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return false; }
    }

    private static bool PlanWorktreeRemoval(string target, Dictionary<string, string> config,
        List<WorktreeEntry> worktrees, bool doubleForce, out Action? action)
    {
        action = null;
        if (!Path.IsPathFullyQualified(target)) return Refuse(WorktreeArguments);
        target = target.Replace('/', '\\');
        var entry = worktrees.Skip(1).SingleOrDefault(entry => entry.Root == target);
        if (entry is null) return Refuse(UnregisteredWorktreeTarget);
        if (!SafeLocation(Path.GetPathRoot(target)!, target)) return Refuse(UnsafeWorktreeTarget);
        if (worktrees.Any(other => other != entry &&
                other.Root.StartsWith(target + "\\", StringComparison.OrdinalIgnoreCase))) return Refuse(NestedWorktreeTarget);
        var linked = new FixtureRepositoryWriter(target);
        if (!SafeFileLocation(linked.GitDirectory, "index")) return Refuse(UnsafeMetadata);
        if (!linked.TryReadIndex(out var index)) return Refuse(UnreadableIndex);
        // Double force discards the checkout contents. Registration and deletion guards still apply.
        if (!doubleForce && (!EqualFiles(index, linked.ReadCommitFiles(entry.Id)) ||
            !linked.TryScanWorktree(index, config.GetValueOrDefault("core.ignorecase") == "true", out var scan) ||
            scan.HasIgnoreFiles || scan.Ignored.Count != 0 || scan.NestedWorktrees.Count != 0 ||
            !scan.Directories.IsSubsetOf(scan.TrackedDirectories) || !scan.Files.SetEquals(index.Keys) ||
            !linked.TryReadTracked(index.Keys, out var contents) ||
            contents.Any(pair => HashBlob(pair.Value) != index[pair.Key])))
            return Refuse(DirtyOrUnreadableWorkingTree);
        if (!IsDeletableTree(linked.Root) || !IsDeletableTree(linked.GitDirectory))
            return Refuse(UnsafeWorktreeDeletion);
        action = linked.RemoveLinkedWorktree;
        return true;
    }

    private static bool IsDeletableTree(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.ReadOnly)) != 0) return false;
        return (attributes & FileAttributes.Directory) == 0 ||
            Directory.EnumerateFileSystemEntries(path).All(IsDeletableTree);
    }

    private sealed record WorktreeEntry(string Root, string Id, string? Reference, string? LockReason, bool Prunable);

    private static bool TryReadWorktrees(FixtureRepositoryWriter writer, bool allowAnnotations, out List<WorktreeEntry> entries,
        bool allowCommitInProgress = false)
    {
        entries = [];
        var common = writer.CommonDirectory;
        if (Path.Exists(Path.Combine(common, "packed-refs"))) return Refuse(PackedRefs);
        if (!SafeLocation(common, "worktrees")) return Refuse(UnsafeWorktreeRegistration);
        var main = new FixtureRepositoryWriter(Path.GetDirectoryName(common)!);
        if (main.GitDirectory != common) return Refuse(InvalidLinkedWorktreePointers);
        if (!TryAddWorktreeEntry(main, main.Root, common, entries)) return false;
        var registrations = Path.Combine(common, "worktrees");
        if (!Directory.Exists(registrations)) return true;
        foreach (var registration in Directory.EnumerateDirectories(registrations))
        {
            var lockedPath = Path.Combine(registration, "locked");
            if (!SafeLocation(common, Path.GetRelativePath(common, registration)) ||
                !SafeFileLocation(registration, "locked") ||
                !SafeFileLocation(registration, "gitdir")) return Refuse(UnsafeWorktreeRegistration);
            string? lockReason = null;
            if (File.Exists(lockedPath))
            {
                if (!allowAnnotations) return Refuse(LockedWorktreeRegistration);
                lockReason = new UTF8Encoding(false, true).GetString(File.ReadAllBytes(lockedPath)).Trim(' ', '\t', '\r', '\n', '\v', '\f');
                if (lockReason.Any(c => c is < ' ' or > '~' or '"' or '\\')) return Refuse(UnsupportedWorktreeLockReason);
            }
            var gitdir = Path.Combine(registration, "gitdir");
            var pointer = FixtureRepositoryWriter.ReadDirectoryPointer(gitdir);
            var root = Path.GetDirectoryName(pointer)!;
            if (!Path.Exists(root))
            {
                if (!allowAnnotations || Path.GetFileName(pointer) != ".git" ||
                    File.ReadAllText(gitdir) != pointer.Replace('\\', '/') + "\n" ||
                    !SafeLocation(Path.GetPathRoot(root)!, root) ||
                    !SafeFileLocation(registration, "commondir") ||
                    !string.Equals(FixtureRepositoryWriter.ReadDirectoryPointer(Path.Combine(registration, "commondir")),
                        common, StringComparison.OrdinalIgnoreCase) ||
                    !File.Exists(Path.Combine(registration, "index")) || Path.Exists(Path.Combine(registration, "link")))
                    return Refuse(MissingRegisteredWorktree);
                if (!TryAddWorktreeEntry(writer, root, registration, entries, lockReason, prunable: lockReason is null)) return false;
                continue;
            }
            var linked = new FixtureRepositoryWriter(root);
            if (!string.Equals(pointer, linked.DotGit, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(linked.GitDirectory, registration, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(linked.CommonDirectory, common, StringComparison.OrdinalIgnoreCase) ||
                !SafeLocation(linked.Root, ".git")) return Refuse(InvalidLinkedWorktreePointers);
            if (!SafeLinkedWorktree(linked, allowCommitInProgress: allowCommitInProgress) ||
                !TryAddWorktreeEntry(linked, linked.Root, registration, entries, lockReason)) return false;
        }
        return true;
    }

    private static bool TryAddWorktreeEntry(FixtureRepositoryWriter writer, string root, string gitDirectory,
        List<WorktreeEntry> entries, string? lockReason = null, bool prunable = false)
    {
        if (root.Any(c => c is < ' ' or > '~' or '"')) return Refuse(UnsafeWorktreeTarget);
        if (!SafeFileLocation(gitDirectory, "HEAD")) return Refuse(UnsafeMetadata);
        var head = File.ReadAllText(Path.Combine(gitDirectory, "HEAD")).Trim();
        var reference = head.StartsWith("ref: refs/heads/", StringComparison.Ordinal) ? head[5..] : null;
        if (reference is not null && !SafeFileLocation(writer.CommonDirectory, reference)) return Refuse(UnsafeMetadata);
        var id = reference is null ? head : writer.ReadRef(reference);
        if (id is null || !Regex.IsMatch(id, "^[0-9a-f]{40}$")) return Refuse(UnreadableHead);
        entries.Add(new(root, id, reference, lockReason, prunable));
        return true;
    }

    private static bool PlanWorktreeRead(FixtureRepositoryWriter writer, IReadOnlyList<string> args,
        Dictionary<string, string> staged, Dictionary<string, string> config,
        out Action? action, out string output, out string shape)
    {
        action = null; output = shape = "";
        var branchHeader = args is ["status", "--porcelain=v2", "--branch"];
        var explicitUntrackedMode = IsExplicitStatusForm(args);
        var status = branchHeader || explicitUntrackedMode || args is ["status", "--porcelain"];
        var porcelainV2 = status && args[1] == "--porcelain=v2";
        if (!status && args is not ["diff", "HEAD"]) return false;
        if (!status && (Path.Exists(Path.Combine(writer.Root, "HEAD")) ||
            new[] { "refs/HEAD", "refs/heads/HEAD", "refs/tags/HEAD", "refs/remotes/HEAD" }
                .Any(path => Path.Exists(Path.Combine(writer.CommonDirectory, path))))) return false;
        if (HasCommitInProgress(writer.GitDirectory, allowAutoMergeTree: true) ||
            HasCommitInProgress(writer.CommonDirectory, allowAutoMergeTree: true) ||
            Path.Exists(Path.Combine(writer.CommonDirectory, "packed-refs"))) return false;
        var head = writer.ReadHeadId();
        if (head is null && !explicitUntrackedMode) return false;
        var committed = head is null ? new Dictionary<string, string>(StringComparer.Ordinal) : writer.ReadCommitFiles(head);
        if (staged.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != staged.Count ||
            !writer.TryReadTracked(staged.Keys, out var content)) return false;
        var indexMatchesHead = EqualFiles(staged, committed);
        if (status)
        {
            if (!writer.TryScanWorktree(staged, config.GetValueOrDefault("core.ignorecase") == "true", out var scan) ||
                !TryFormatStatus(writer, head ?? "(initial)", writer.HeadReference()?[11..], porcelainV2, branchHeader, committed, staged,
                    content, explicitUntrackedMode && args[2] == "--untracked-files=no" ? [] :
                        UntrackedPaths(scan.Files, scan.NestedWorktrees, scan.TrackedDirectories, staged,
                            all: explicitUntrackedMode && args[2] == "--untracked-files=all"), out output)) return false;
            shape = !explicitUntrackedMode && indexMatchesHead && content.Count == staged.Count && !scan.HasIgnoreFiles
                ? "status-porcelain" : "status-porcelain-general";
        }
        else
        {
            if (!TryFormatDiff(writer, committed, content, out output)) return false;
            shape = output.Length == 0 ? "diff-head-clean" : "diff-head-patch";
        }
        action = () => { };
        return true;
    }

    private static string[] UntrackedPaths(HashSet<string> files, HashSet<string> nestedWorktrees, HashSet<string> trackedDirectories,
        Dictionary<string, string> staged, bool all) =>
        files.Where(path => !staged.ContainsKey(path)).Concat(nestedWorktrees.Select(path => path + "/"))
            .Select(path =>
            {
                if (all) return path;
                for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
                    if (!trackedDirectories.Contains(path[..slash])) return path[..(slash + 1)];
                return path;
            })
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    private const string MissingId = "0000000000000000000000000000000000000000";

    private static bool TryFormatStatus(FixtureRepositoryWriter writer, string head, string? branch, bool porcelainV2, bool branchHeader,
        Dictionary<string, string> committed, Dictionary<string, string> staged,
        Dictionary<string, byte[]> working, string[] untracked, out string output)
    {
        output = "";
        // Git's default 50% similarity threshold rules out pairs whose sizes differ
        // by more than a factor of two. Other add/delete pairs may become renames.
        var additions = staged.Where(pair => !committed.ContainsKey(pair.Key)).Select(pair => pair.Value).ToArray();
        var deletions = committed.Where(pair => !staged.ContainsKey(pair.Key)).Select(pair => pair.Value).ToArray();
        if (additions.Length > 0 && deletions.Length > 0)
        {
            var addedSizes = additions.Select(id => writer.ReadObject(id, "blob").LongLength).ToArray();
            foreach (var id in deletions)
            {
                var removedSize = writer.ReadObject(id, "blob").LongLength;
                if (addedSizes.Any(size => Math.Min(size, removedSize) * 2 >= Math.Max(size, removedSize))) return false;
            }
        }

        var result = new StringBuilder();
        if (branchHeader)
            result.Append("# branch.oid ").Append(head).Append('\n')
                .Append("# branch.head ").Append(branch ?? "(detached)").Append('\n');
        foreach (var path in committed.Keys.Union(staged.Keys).Order(StringComparer.Ordinal))
        {
            if (!SafeFixturePath(path)) return false;
            var headId = committed.GetValueOrDefault(path);
            var indexId = staged.GetValueOrDefault(path);
            var hasWorktreeFile = working.TryGetValue(path, out var bytes);
            var indexChange = headId == indexId ? '.' : headId is null ? 'A' : indexId is null ? 'D' : 'M';
            var worktreeChange = indexId is null ? '.' : !hasWorktreeFile ? 'D' :
                FixtureRepositoryWriter.HashBlob(bytes!) == indexId ? '.' : 'M';
            if (indexChange == '.' && worktreeChange == '.') continue;

            if (porcelainV2)
                result.Append("1 ").Append(indexChange).Append(worktreeChange).Append(" N... ")
                    .Append(Mode(headId is not null)).Append(' ').Append(Mode(indexId is not null)).Append(' ')
                    .Append(Mode(hasWorktreeFile)).Append(' ').Append(headId ?? MissingId).Append(' ')
                    .Append(indexId ?? MissingId).Append(' ').Append(path).Append('\n');
            else
                result.Append(indexChange == '.' ? ' ' : indexChange)
                    .Append(worktreeChange == '.' ? ' ' : worktreeChange).Append(' ').Append(path).Append('\n');
        }
        foreach (var path in untracked) result.Append(porcelainV2 ? "? " : "?? ").Append(path).Append('\n');
        output = result.ToString();
        return true;
    }

    private static string Mode(bool present) => present ? "100644" : "000000";

    private const int ContextLines = 3;
    private const string MissingAbbreviation = "0000000";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static bool TryFormatDiff(FixtureRepositoryWriter writer, Dictionary<string, string> committed,
        Dictionary<string, byte[]> working, out string output)
    {
        output = "";
        if (committed.Keys.Any(path => !SafeFixturePath(path) ||
                IsAttributesFile(path) || writer.HasWorkingAttributes(path)))
            return false;
        if (working.Keys.Any(path => !committed.ContainsKey(path)) &&
            committed.Keys.Any(path => !working.ContainsKey(path))) return false; // Possible rename.

        var patch = new StringBuilder();
        foreach (var path in committed.Keys.Union(working.Keys).Order(StringComparer.Ordinal))
        {
            var oldId = committed.GetValueOrDefault(path);
            var newBytes = working.GetValueOrDefault(path);
            var newId = newBytes is null ? null : FixtureRepositoryWriter.HashBlob(newBytes);
            if (oldId == newId) continue;
            byte[] oldBytes = oldId is null ? [] : writer.ReadObject(oldId, "blob");
            if (!TryReadLines(oldBytes, out var oldLines) || !TryReadLines(newBytes ?? [], out var newLines)) return false;

            patch.Append("diff --git a/").Append(path).Append(" b/").Append(path).Append('\n');
            if (oldId is null) patch.Append("new file mode 100644\n");
            if (newId is null) patch.Append("deleted file mode 100644\n");
            patch.Append("index ").Append(oldId is null ? MissingAbbreviation : Abbreviate(writer, oldId))
                .Append("..").Append(newId is null ? MissingAbbreviation : Abbreviate(writer, newId))
                .Append(oldId is not null && newId is not null ? " 100644\n" : "\n");
            if (oldLines.Length == 0 && newLines.Length == 0) continue;
            patch.Append("--- ").Append(oldId is null ? "/dev/null" : "a/" + path).Append('\n')
                .Append("+++ ").Append(newId is null ? "/dev/null" : "b/" + path).Append('\n');
            if (!TryAppendHunk(patch, oldLines, newLines)) return false;
        }
        output = patch.ToString();
        return true;
    }

    private static bool TryReadLines(byte[] bytes, out string[] lines)
    {
        lines = [];
        if (bytes.Contains((byte)0)) return false;
        var text = StrictUtf8.GetString(bytes);
        if (text.Length == 0) return true;
        lines = text.Split('\n');
        for (var i = 0; i < lines.Length - 1; i++) lines[i] += "\n";
        if (lines[^1].Length == 0) lines = lines[..^1];
        return true;
    }

    private static bool TryAppendHunk(StringBuilder patch, string[] before, string[] after)
    {
        var common = Math.Min(before.Length, after.Length);
        var prefix = 0;
        while (prefix < common && before[prefix] == after[prefix]) prefix++;
        var suffix = 0;
        while (suffix < common - prefix && before[^(suffix + 1)] == after[^(suffix + 1)]) suffix++;
        var oldEnd = before.Length - suffix;
        var newEnd = after.Length - suffix;
        var removed = before[prefix..oldEnd];
        var added = after[prefix..newEnd];
        // A single unambiguous replacement needs neither Myers tie-breaking nor xdiff's
        // change-group shifting. Repeated context in a change can shift its boundaries.
        var context = before.Take(prefix).Concat(before.Skip(oldEnd)).ToHashSet(StringComparer.Ordinal);
        if (removed.Intersect(added, StringComparer.Ordinal).Any() || removed.Any(context.Contains) ||
            added.Any(context.Contains)) return false;

        var start = Math.Max(0, prefix - ContextLines);
        var trailing = Math.Min(suffix, ContextLines);
        patch.Append("@@ -").Append(Range(start, oldEnd + trailing - start))
            .Append(" +").Append(Range(start, newEnd + trailing - start)).Append(" @@");
        for (var i = start - 1; i >= 0; i--)
        {
            var line = before[i];
            if (line[0] is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or '_' or '$')) continue;
            var label = line.TrimEnd(' ', '\t', '\r', '\n');
            // The native formatter truncates this label at 80 bytes.
            if (Encoding.UTF8.GetByteCount(label) > 80) return false;
            patch.Append(' ').Append(label);
            break;
        }
        patch.Append('\n');
        AppendLines(patch, ' ', before.AsSpan(start, prefix - start));
        AppendLines(patch, '-', removed);
        AppendLines(patch, '+', added);
        AppendLines(patch, ' ', before.AsSpan(oldEnd, trailing));
        return true;
    }

    private static string Range(int start, int count) => count switch
    {
        0 => FormattableString.Invariant($"{start},0"),
        1 => FormattableString.Invariant($"{start + 1}"),
        _ => FormattableString.Invariant($"{start + 1},{count}")
    };

    private static void AppendLines(StringBuilder patch, char prefix, ReadOnlySpan<string> lines)
    {
        foreach (var line in lines)
        {
            patch.Append(prefix).Append(line);
            if (!line.EndsWith('\n')) patch.Append("\n\\ No newline at end of file\n");
        }
    }

    private static bool SafeRepository(FixtureRepositoryWriter writer, out Dictionary<string, string> config,
        bool allowDetached, bool allowAutoMergeTree, bool allowDisabledReflogs, bool allowCommitInProgress,
        bool readsStagedCommit)
    {
        config = new(StringComparer.OrdinalIgnoreCase);
        var git = writer.GitDirectory;
        var common = writer.CommonDirectory;
        if (!Directory.Exists(git) || !Directory.Exists(common)) return Refuse(MissingRepositoryDirectories);
        if (!SafeLocation(writer.Root, ".git")) return Refuse(UnsafeMetadata);
        if (!Directory.Exists(Path.Combine(common, "objects")) || !Directory.Exists(Path.Combine(common, "refs")))
            return Refuse(MissingRepositoryDirectories);
        if (Path.Exists(Path.Combine(common, "objects/info/alternates")) ||
            Path.Exists(Path.Combine(common, "objects/info/http-alternates"))) return Refuse(ObjectAlternates);
        if (Path.Exists(Path.Combine(common, "info/attributes"))) return Refuse(AttributesFile);
        if (Path.Exists(Path.Combine(common, "info/grafts"))) return Refuse(Grafts);
        if (Path.Exists(Path.Combine(common, "info/sparse-checkout"))) return Refuse(SparseCheckout);
        if (Path.Exists(Path.Combine(common, "shallow"))) return Refuse(ShallowRepository);
        if (Path.Exists(Path.Combine(common, "refs/replace"))) return Refuse(ReplacementRefs);
        if (writer.IsLinkedWorktree && !SafeLinkedWorktree(writer, allowAutoMergeTree, allowCommitInProgress)) return false;
        // Check the metadata we consume, not every historical loose object on every call.
        foreach (var name in new[] { "HEAD", "index" })
            if (!SafeLocation(git, name)) return Refuse(UnsafeMetadata);
        foreach (var name in new[] { "config", "objects", "objects/pack", "refs", "refs/heads", "hooks", "info/exclude" })
            if (!SafeLocation(common, name)) return Refuse(UnsafeMetadata);
        var packs = Path.Combine(common, "objects", "pack");
        if (Directory.Exists(packs) && Directory.EnumerateFiles(packs, "*.pack").Any()) return Refuse(PackedObjects);
        var head = GitRevisionReader.ReadBranchMetadataLine(Path.Combine(git, "HEAD"));
        if (head is null) return Refuse(UnreadableHead);
        var currentRef = head.StartsWith("ref: refs/heads/", StringComparison.Ordinal) ? head[5..] : null;
        if (currentRef is null)
        {
            if (head.Length != 40 || !GitRevisionReader.IsBranchObjectId(head)) return Refuse(UnreadableHead);
        }
        else
        {
            ValidateRef(currentRef);
            if (!SafeLocation(common, currentRef)) return Refuse(UnsafeMetadata);
        }
        if (writer.IsLinkedWorktree && currentRef is null && !allowDetached) return Refuse(HeadNotBranch);
        if (writer.IsLinkedWorktree && currentRef is not null && !File.Exists(Path.Combine(common, currentRef)))
            return Refuse(MissingLinkedWorktreeBranch);
        var hooks = Path.Combine(common, "hooks");
        if (Directory.Exists(hooks) && Directory.EnumerateFiles(hooks).Any(path => !path.EndsWith(".sample", StringComparison.Ordinal)))
            return Refuse(HookFiles);
        var section = "";
        foreach (var line in File.ReadAllLines(Path.Combine(common, "config")))
        {
            var text = line.Trim();
            if (text.Length == 0 || text[0] is '#' or ';') continue;
            if (Regex.IsMatch(text, @"^\[[A-Za-z0-9-]+\]$")) { section = text[1..^1].ToLowerInvariant(); continue; }
            var equals = text.IndexOf('=');
            if (equals <= 0 || section.Length == 0)
                return Refuse(text.StartsWith('[') ? UnsupportedConfigSection : UnsupportedConfigSyntax);
            var key = section + "." + text[..equals].Trim();
            var value = text[(equals + 1)..].Trim();
            if (key.Equals("core.hookspath", StringComparison.OrdinalIgnoreCase))
            {
                var decoded = value.Replace("\\\\", "\\");
                if (decoded.Replace("\\", "\\\\") != value || !IsInertHooksDirectory(decoded)) return Refuse(UnsupportedHooksPath);
                value = decoded;
            }
            else if (!SimpleValue(value)) return Refuse(UnsupportedConfigValue);
            if (!config.TryAdd(key, value)) return Refuse(DuplicateConfigKey);
        }
        foreach (var (key, value) in config)
        {
            // Explicitly bound the semantics whose implementation this fixture owns.
            var rule = key.ToLowerInvariant();
            var rejectedRule = rule switch
            {
                "core.repositoryformatversion" => value != "0" ? rule : null,
                "core.bare" or "core.filemode" or "core.symlinks" or "core.trustctime" or "commit.gpgsign" =>
                    value != "false" ? rule : null,
                // Plain commits obtain file bytes from the index, where Git has already applied EOL conversion.
                "core.autocrlf" => value switch
                {
                    "false" => null,
                    "true" or "input" => readsStagedCommit ? null : rule,
                    _ => "core.autocrlf-other"
                },
                "core.logallrefupdates" => value != "true" && !(allowDisabledReflogs && value == "false") ? rule : null,
                "core.ignorecase" => value != "true" ? rule : null,
                "user.name" or "user.email" or "core.hookspath" => null,
                // An unrecognized key may contain repository-specific text.
                _ => "unknown-rule"
            };
            if (rejectedRule is not null)
                return Refuse(UnsupportedConfigSemantics + ":" + rejectedRule);
        }
        return true;
    }

    private static bool SafeLinkedWorktree(FixtureRepositoryWriter writer, bool allowAutoMergeTree = false,
        bool allowCommitInProgress = false)
    {
        var git = writer.GitDirectory;
        var common = writer.CommonDirectory;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var worktrees = Path.Combine(common, "worktrees");
        if (!File.Exists(writer.DotGit) || !string.Equals(Path.GetDirectoryName(git), worktrees, comparison) ||
            !SafeLocation(common, Path.GetRelativePath(common, git)) ||
            !SafeLocation(git, "gitdir") || !SafeLocation(git, "commondir") ||
            !string.Equals(FixtureRepositoryWriter.ReadDirectoryPointer(Path.Combine(git, "gitdir")), writer.DotGit, comparison))
            return Refuse(InvalidLinkedWorktreePointers);
        if (Path.Exists(Path.Combine(git, "config.worktree"))) return Refuse(WorktreeConfig);
        if (Path.Exists(Path.Combine(git, "info/sparse-checkout"))) return Refuse(SparseCheckout);
        if (new[] { "refs/bisect", "refs/worktree", "refs/rewritten", "logs/refs" }
            .Any(name => Path.Exists(Path.Combine(git, name)))) return Refuse(WorktreeLocalRefs);
        if (Path.Exists(Path.Combine(git, "hooks"))) return Refuse(HookFiles);
        if (Path.Exists(Path.Combine(git, "packed-refs"))) return Refuse(PackedRefs);
        if (Path.Exists(Path.Combine(git, "objects"))) return Refuse(WorktreeLocalObjects);
        if (Path.Exists(Path.Combine(common, "packed-refs"))) return Refuse(PackedRefs);
        if (!allowCommitInProgress &&
            (HasCommitInProgress(git, allowAutoMergeTree) || HasCommitInProgress(common, allowAutoMergeTree)))
            return Refuse(CommitInProgress);
        return true;
    }

    internal static bool HasCommitInProgress(string git, bool allowAutoMergeTree = false) =>
        // A successful revert can leave AUTO_MERGE. Index operations and comparisons
        // against HEAD do not use that tree, and still refuse active operation markers.
        (!allowAutoMergeTree && Path.Exists(Path.Combine(git, "AUTO_MERGE"))) ||
        new[] { "MERGE_HEAD", "MERGE_MODE", "MERGE_AUTOSTASH", "CHERRY_PICK_HEAD", "REVERT_HEAD",
            "SQUASH_MSG", "REBASE_HEAD", "rebase-merge", "rebase-apply", "sequencer", "BISECT_START" }
            .Any(name => Path.Exists(Path.Combine(git, name)));

    private static bool PlanAdd(FixtureRepositoryWriter writer, IReadOnlyList<string> args, Dictionary<string, string> staged,
        out Action? action, out string shape)
    {
        action = null; shape = "";
        if (args.Count < 2) return false;
        var all = args.Count == 2 && args[1] is "-A" or "--all" or ".";
        var explicitPaths = args.Skip(1).ToArray();
        if (!all && explicitPaths.All(staged.ContainsKey))
        {
            if (staged.Keys.Any(IsAttributesFile) || !TryReadTrackedPaths(writer, explicitPaths, out var trackedContent))
                return false;
            action = () =>
            {
                foreach (var (path, bytes) in trackedContent) staged[path] = writer.WriteBlob(bytes);
                writer.WriteIndex(staged, trackedContent);
            };
            shape = "add-paths";
            return true;
        }
        if (Path.Exists(Path.Combine(writer.Root, ".gitignore"))) return false;
        var exclude = Path.Combine(writer.CommonDirectory, "info", "exclude");
        if (File.Exists(exclude) && File.ReadAllLines(exclude).Any(line => line.TrimEnd(' ').Length > 0 && !line.StartsWith('#'))) return false;
        var paths = new List<string>();
        var pending = new Stack<string>();
        pending.Push(writer.Root);
        while (pending.TryPop(out var directory))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                if (path == writer.DotGit) continue;
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
                var relative = Path.GetRelativePath(writer.Root, path).Replace('\\', '/');
                var name = Path.GetFileName(path);
                if (name.Equals(".gitignore", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(".git", StringComparison.OrdinalIgnoreCase) || IsAttributesFile(name)) return false;
                FixtureRepositoryWriter.ValidatePath(relative);
                if (Directory.Exists(path)) pending.Push(path); else paths.Add(relative);
            }
        }
        if (paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Count) return false;
        var chosen = all ? paths.ToArray() : explicitPaths;
        if (!all && chosen.Any(path => path.StartsWith('-') || !paths.Contains(path, StringComparer.Ordinal))) return false;
        var content = chosen.ToDictionary(path => path, path => File.ReadAllBytes(Path.Combine(writer.Root, path)), StringComparer.Ordinal);
        action = () =>
        {
            if (all) staged.Clear();
            foreach (var (path, bytes) in content) staged[path] = writer.WriteBlob(bytes);
            writer.WriteIndex(staged);
        };
        shape = all ? "add-all" : "add-paths";
        return true;
    }

    private static bool PlanGeneralAdd(FixtureRepositoryWriter writer, IReadOnlyList<string> args,
        Dictionary<string, string> staged, Dictionary<string, string> config, out Action? action, out string shape,
        int pathOffset = 1, bool force = false)
    {
        action = null; shape = "";
        if (args.Count <= pathOffset || HasCommitInProgress(writer.GitDirectory, allowAutoMergeTree: true) ||
            HasCommitInProgress(writer.CommonDirectory, allowAutoMergeTree: true))
            return false;
        var all = args is ["add", "-A" or "--all" or "."];
        (string Path, bool RequiresDirectory)[] operands = all ? [] : args.Skip(pathOffset)
            .Select(path => path.EndsWith('/') ? (path[..^1], true) : (path, false)).ToArray();
        if (operands.Any(operand => pathOffset == 1 && operand.Path.StartsWith('-') || !SafeFixturePath(operand.Path)) ||
            !writer.TryScanWorktree(staged, config.GetValueOrDefault("core.ignorecase") == "true", out var scan))
            return false;
        bool Contains(string directory, string path) => path.StartsWith(directory + "/", StringComparison.Ordinal);
        var forcedFiles = new List<string>();
        foreach (var (path, requiresDirectory) in operands)
        {
            if (scan.Ignored.Any(ignored => path == ignored || Contains(ignored, path)))
            {
                if (!force || requiresDirectory || !SafeFileLocation(writer.Root, path) ||
                    !File.Exists(Path.Combine(writer.Root, path)) || writer.HasWorkingAttributes(path)) return false;
                forcedFiles.Add(path);
                continue;
            }
            // The scanner leaves ignored directory contents opaque.
            if (force && scan.Ignored.Any(ignored => Contains(path, ignored))) return false;
            if (scan.Directories.Contains(path) || scan.TrackedDirectories.Contains(path)) continue;
            if (requiresDirectory || !scan.Files.Contains(path) && !staged.ContainsKey(path)) return false;
        }

        bool Selected(string path) => all || operands.Any(operand => path == operand.Path || Contains(operand.Path, path));
        // Selecting a nested checkout may stage a gitlink. Only disjoint pathspecs
        // can use this regular-file staging plan.
        if (scan.NestedWorktrees.Any(nested => Selected(nested) ||
            operands.Any(operand => Contains(nested, operand.Path)))) return false;
        var tracked = staged.Keys.Where(Selected).ToArray();
        if (!writer.TryReadTracked(staged.Keys, out var content)) return false;
        foreach (var path in scan.Files.Where(path => Selected(path) && !staged.ContainsKey(path))
                     .Concat(forcedFiles).Distinct(StringComparer.Ordinal))
            content.Add(path, File.ReadAllBytes(Path.Combine(writer.Root, path)));
        action = () =>
        {
            foreach (var path in tracked) staged.Remove(path);
            foreach (var (path, bytes) in content.Where(entry => Selected(entry.Key)))
                staged[path] = writer.WriteBlob(bytes);
            // Refresh clean entries outside the pathspec so Git's read-tree can update them later.
            writer.WriteIndex(staged, content);
        };
        shape = "add-ignore-aware";
        return true;
    }

    private static bool TryReadTrackedPaths(FixtureRepositoryWriter writer, IEnumerable<string> paths,
        out Dictionary<string, byte[]> content)
    {
        content = new(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            FixtureRepositoryWriter.ValidatePath(path);
            if (path.StartsWith('-') || path.IndexOfAny(['*', '?', '[']) >= 0 || content.ContainsKey(path) ||
                !SafeFileLocation(writer.Root, path)) return false;
            var file = Path.Combine(writer.Root, path);
            if (!File.Exists(file) || IsAttributesFile(path) || writer.HasWorkingAttributes(path)) return false;
            content.Add(path, File.ReadAllBytes(file));
        }
        return true;
    }

    private static bool TryReadCommitArguments(IReadOnlyList<string> args, out List<string> messages,
        out bool allowEmpty, out bool quiet, out int pathOffset)
    {
        messages = new List<string>();
        allowEmpty = quiet = false;
        pathOffset = args.Count;
        for (var i = 1; i < args.Count; i++)
        {
            if (args[i] == "-m" && i + 1 < args.Count) messages.Add(args[++i]);
            else if (args[i] == "--allow-empty") allowEmpty = true;
            else if (args[i] is "-q" or "--quiet") quiet = true;
            else if (args[i] == "--" && i + 1 < args.Count) { pathOffset = i + 1; break; }
            else return false;
        }
        return messages.Count > 0;
    }

    private static bool PlanCommit(FixtureRepositoryWriter writer, IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string>? env, Dictionary<string, string> config, string reference, string? head,
        Dictionary<string, string> previous, Dictionary<string, string> staged,
        out Action? action, out string output, out string shape, out Func<string>? readOutput)
    {
        action = null; readOutput = null; output = shape = "";
        if (!TryReadCommitArguments(args, out var messages, out var allowEmpty, out var quiet, out var pathOffset))
            return Refuse(CommitArguments);
        if (HasCommitInProgress(writer.GitDirectory)) return Refuse(CommitInProgress);
        if (previous.Keys.Concat(staged.Keys).Any(IsAttributesFile)) return Refuse(AttributesFile);
        if (Path.Exists(Path.Combine(writer.CommonDirectory, "packed-refs"))) return Refuse(PackedRefs);
        var commitFiles = staged;
        var selected = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (pathOffset < args.Count)
        {
            var paths = args.Skip(pathOffset).ToArray();
            if (head is null || allowEmpty ||
                paths.Any(path => !previous.ContainsKey(path) || !staged.ContainsKey(path)) ||
                !TryReadTrackedPaths(writer, paths, out selected)) return Refuse(UnsupportedCommitPathspec);
            commitFiles = new(previous, StringComparer.Ordinal);
            foreach (var (path, bytes) in selected) commitFiles[path] = FixtureRepositoryWriter.HashBlob(bytes);
        }
        if ((writer.IsLinkedWorktree || selected.Count > 0) &&
            (!SafeFileLocation(writer.GitDirectory, "COMMIT_EDITMSG") || !SafeFileLocation(writer.GitDirectory, "logs/HEAD") ||
                !SafeFileLocation(writer.CommonDirectory, "logs/" + reference))) return Refuse(UnsafeMetadata);
        var message = string.Join("\n\n", messages.Select(CleanMessage)).Trim('\n');
        if (message.Length == 0) return Refuse(EmptyCommitMessage);
        if (!allowEmpty && EqualFiles(previous, commitFiles)) return Refuse(NothingToCommit);
        if (!TryIdentity("AUTHOR", env, config, out var author) || !TryIdentity("COMMITTER", env, config, out var committer))
            return Refuse(UnsupportedIdentity);
        var added = commitFiles.Keys.Except(previous.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var removed = previous.Keys.Except(commitFiles.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (added.Length > 0 && removed.Length > 0) return Refuse(CommitRenameDetection);
        var changed = previous.Keys.Union(commitFiles.Keys, StringComparer.Ordinal)
            .Where(path => !previous.TryGetValue(path, out var old) || !commitFiles.TryGetValue(path, out var next) || old != next).ToArray();
        var insertions = 0; var deletions = 0;
        foreach (var path in changed)
        {
            if (path.Any(c => c < 32 || c > 126 || c is '"' or '\\')) return Refuse(UnsupportedTreePath);
            if (writer.HasWorkingAttributes(path)) return Refuse(AttributesFile);
            var old = previous.TryGetValue(path, out var before) ? writer.ReadObject(before, "blob") : [];
            commitFiles.TryGetValue(path, out var after);
            var next = selected.TryGetValue(path, out var bytes) ? bytes : after is null ? [] : writer.ReadObject(after, "blob");
            int plus, minus;
            try
            {
                if (!TryLineChange(old, next, out plus, out minus)) return Refuse(UnsupportedCommitLineDiff);
            }
            catch (DecoderFallbackException)
            {
                return Refuse(UnsupportedCommitLineDiff);
            }
            // Git's break detection can report a rewrite instead of this line summary.
            if (before is not null && after is not null && Math.Max(old.Length, next.Length) >= 400 && minus > 0)
                return Refuse(CommitBreakDetection);
            insertions += plus; deletions += minus;
        }
        var summary = "";
        if (changed.Length > 0)
        {
            summary = $" {changed.Length} file{(changed.Length == 1 ? "" : "s")} changed";
            if (insertions > 0) summary += $", {insertions} insertion{(insertions == 1 ? "" : "s")}(+)";
            if (deletions > 0) summary += $", {deletions} deletion{(deletions == 1 ? "" : "s")}(-)";
            if (insertions == 0 && deletions == 0) summary += ", 0 insertions(+), 0 deletions(-)";
            summary += "\n";
            foreach (var path in added) summary += $" create mode 100644 {path}\n";
            foreach (var path in removed) summary += $" delete mode 100644 {path}\n";
        }
        // The invocation owns its output buffer; object creation supplies the final abbreviation.
        var branch = reference[11..];
        var plannedSummary = summary;
        var captured = new StringBuilder();
        action = () =>
        {
            foreach (var (path, bytes) in selected) staged[path] = writer.WriteBlob(bytes);
            var tree = writer.WriteTree(commitFiles);
            var id = writer.WriteCommit(tree, head is null ? [] : [head], message, author, committer);
            FixtureRepositoryWriter.AtomicWrite(Path.Combine(writer.GitDirectory, "COMMIT_EDITMSG"), Encoding.UTF8.GetBytes(message + "\n"));
            writer.WriteRef(reference, id);
            writer.AppendReflog(reference, head, id, committer, $"commit{(head is null ? " (initial)" : "")}: {message.Split('\n')[0]}");
            writer.AppendReflog("HEAD", head, id, committer, $"commit{(head is null ? " (initial)" : "")}: {message.Split('\n')[0]}");
            if (selected.Count > 0) writer.WriteIndex(staged, selected);
            if (!quiet)
            {
                captured.Append($"[{branch}{(head is null ? " (root-commit)" : "")} {Abbreviate(writer, id)}] {message.Split('\n')[0]}\n");
                if (author.Name != committer.Name || author.Email != committer.Email)
                    captured.Append($" Author: {author.Name} <{author.Email}>\n");
                captured.Append(plannedSummary);
            }
        };
        readOutput = captured.ToString;
        shape = selected.Count == 0 ? "commit-message" : "commit-pathspec";
        return true;
    }

    internal static string Abbreviate(FixtureRepositoryWriter writer, string id)
    {
        var directory = Path.Combine(writer.CommonDirectory, "objects", id[..2]);
        if (!Directory.Exists(directory)) return id[..7];
        var names = Directory.EnumerateFiles(directory).Select(Path.GetFileName)
            .Where(name => name is { Length: 38 } && name != id[2..]).Select(name => id[..2] + name).ToArray();
        var length = 7;
        while (length < 40 && names.Any(name => name.StartsWith(id[..length], StringComparison.Ordinal))) length++;
        return id[..length];
    }
    internal static bool TryIdentity(string kind, IReadOnlyDictionary<string, string>? env,
        Dictionary<string, string> config, out FixtureRepositoryWriter.Identity identity)
    {
        identity = null!;
        string? Read(string key) => env is not null && env.TryGetValue(key, out var value) ? value : null;
        var name = Read($"GIT_{kind}_NAME") ?? config.GetValueOrDefault("user.name");
        var email = Read($"GIT_{kind}_EMAIL") ?? config.GetValueOrDefault("user.email");
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(email) ||
            name != name.Trim() || email != email.Trim() || (name + email).Any(c => c < 32 || c > 126 || c is '<' or '>')) return false;
        var date = Read($"GIT_{kind}_DATE");
        var time = DateTimeOffset.Now;
        if (date is not null)
        {
            if (Regex.IsMatch(date, @"^@?\d+ [+-]\d{4}$"))
            {
                var parts = date.TrimStart('@').Split(' ');
                var offset = TimeSpan.FromMinutes(int.Parse(parts[1][1..3], CultureInfo.InvariantCulture) * 60 + int.Parse(parts[1][3..], CultureInfo.InvariantCulture));
                time = DateTimeOffset.FromUnixTimeSeconds(long.Parse(parts[0], CultureInfo.InvariantCulture)).ToOffset(parts[1][0] == '-' ? -offset : offset);
            }
            else if (!Regex.IsMatch(date, @"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?([+-]\d\d:\d\d|Z)$") ||
                     !DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.None, out time)) return false;
        }
        identity = new(name, email, time);
        return true;
    }
    private static string CleanMessage(string message) => Regex.Replace(
        string.Join('\n', message.Split('\n').Select(line => line.TrimEnd(' ', '\t'))).Trim('\n'), "\n{3,}", "\n\n");
    internal static bool EqualFiles(Dictionary<string, string> a, Dictionary<string, string> b) =>
        a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out var id) && id == pair.Value);
    private static bool RefExists(FixtureRepositoryWriter writer, string reference) =>
        !SafeLocation(writer.CommonDirectory, reference) || File.Exists(Path.Combine(writer.CommonDirectory, reference)) ||
        File.Exists(Path.Combine(writer.CommonDirectory, "packed-refs"));

    internal static bool SafeFileLocation(string directory, string relative) =>
        !Directory.Exists(Path.Combine(directory, relative)) && SafeLocation(directory, relative);

    private static bool SafeLocation(string directory, string relative)
    {
        var path = Path.GetFullPath(Path.Combine(directory, relative));
        if (!path.StartsWith(Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return false;
        while (true)
        {
            if (Path.Exists(path + ".lock") || Path.Exists(path) &&
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
            if (path == directory) return true;
            path = Path.GetDirectoryName(path)!;
            if (File.Exists(path)) return false;
        }
    }
    private static bool SimpleValue(string value) => value.Length > 0 && value == value.Trim() &&
        value.All(c => c >= 32 && c < 127 && c is not ('"' or '\\' or '#' or ';'));
    private static bool ValidBranch(string branch) => branch.Length > 0 && !branch.StartsWith('-') && branch != "HEAD";
    private static string SetConfig(string text, string key, string value)
    {
        var parts = key.Split('.');
        var lines = text.TrimEnd('\r', '\n').Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        var section = lines.FindIndex(line => line.Equals($"[{parts[0]}]", StringComparison.OrdinalIgnoreCase));
        if (section < 0) { lines.Add($"[{parts[0]}]"); lines.Add($"\t{parts[1]} = {value}"); }
        else
        {
            var end = section + 1;
            while (end < lines.Count && !lines[end].StartsWith('[')) end++;
            var existing = lines.FindIndex(section + 1, end - section - 1,
                line => line.TrimStart().StartsWith(parts[1] + " ", StringComparison.OrdinalIgnoreCase) || line.TrimStart().StartsWith(parts[1] + "=", StringComparison.OrdinalIgnoreCase));
            if (existing >= 0) lines[existing] = $"\t{parts[1]} = {value}";
            else lines.Insert(end, $"\t{parts[1]} = {value}");
        }
        return string.Join('\n', lines) + "\n";
    }
    internal static bool TryLineChange(byte[] before, byte[] after, out int plus, out int minus)
    {
        plus = minus = 0;
        if (before.Contains((byte)0) || after.Contains((byte)0)) return false;
        string[] Lines(byte[] bytes)
        {
            var decoder = new UTF8Encoding(false, true);
            var lines = new List<string>();
            var start = 0;
            for (var i = 0; i < bytes.Length; i++)
                if (bytes[i] == (byte)'\n')
                {
                    lines.Add(decoder.GetString(bytes, start, i - start + 1));
                    start = i + 1;
                }
            if (start < bytes.Length) lines.Add(decoder.GetString(bytes, start, bytes.Length - start));
            return lines.ToArray();
        }
        var a = Lines(before); var b = Lines(after);
        var prefix = 0;
        while (prefix < a.Length && prefix < b.Length && a[prefix] == b[prefix]) prefix++;
        var suffix = 0;
        while (suffix < a.Length - prefix && suffix < b.Length - prefix && a[^(suffix + 1)] == b[^(suffix + 1)]) suffix++;
        plus = b.Length - prefix - suffix; minus = a.Length - prefix - suffix;
        // A single replacement hunk has an unambiguous shortstat, too.
        return plus == 0 || minus == 0 || plus == 1 && minus == 1;
    }

    internal enum DeclineReason
    {
        RealOnly,
        SeamOrHook,
        LaunchCounter,
        Environment,
        UnsupportedShape,
        ParseRefused,
        RepositoryState
    }

    internal sealed record LaunchRecord(string Command, string Reason, string? Shape);

    private static string ReasonName(DeclineReason reason) => reason switch
    {
        DeclineReason.RealOnly => "real-only",
        DeclineReason.SeamOrHook => "seam-or-hook",
        DeclineReason.LaunchCounter => "launch-counter",
        DeclineReason.Environment => "environment",
        DeclineReason.UnsupportedShape => "unsupported-shape",
        DeclineReason.ParseRefused => "parse-refused",
        DeclineReason.RepositoryState => "repository-state",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "Unknown fixture Git decline reason.")
    };

    private static string? IdentifyShape(IReadOnlyList<string> args) => args switch
    {
        _ when InProcessGitWorktreeDoubleForceForms.Matches(args) => "worktree-remove-double-force",
        ["show-ref"] => "show-ref-list",
        _ when InProcessGitConfigReadForms.Matches(args) => "config-get",
        _ when InProcessGitHistoryReadForms.IsParentsLimited(args) => "rev-list-parents-n",
        ["log", _] when InProcessGitHistoryReadForms.MatchesLog(args) => "log-format",
        ["log", _, _] when InProcessGitHistoryReadForms.MatchesLog(args) => "log-operand-format",
        ["log", _, _, _] when InProcessGitHistoryReadForms.MatchesLog(args) => "log-revision-limited-format",
        ["rev-parse", "--abbrev-ref", "HEAD"] => "rev-parse-abbrev-head",
        _ when InProcessGitRemoteConfigForms.Matches(args) => "remote-add",
        _ when InProcessGitTreeListingForms.Matches(args) => "ls-tree-recursive",
        ["stash", "list"] => "stash-list-empty",
        ["symbolic-ref", "-q", "HEAD"] => "symbolic-ref-head-quiet",
        ["init", ..] when TryReadInitArguments(args, out _, out _, out _) => "init",
        ["config", "--local", var localKey, _] when IsConfigKey(localKey) => "config-set",
        ["config", var key, _] when IsConfigKey(key) => "config-set",
        _ when IsMetadataForm(args) => "rev-parse-metadata",
        ["rev-parse", ..] when RevisionOffset(args) == args.Count - 1 &&
            !args[^1].StartsWith('-') => "rev-parse",
        ["add", "-A" or "--all" or "."] => "add-all",
        ["add", ..] when SeparatedAddOffset(args) != 0 => "add-ignore-aware",
        ["add", ..] when args.Count > 1 && args.Skip(1).All(path => !path.StartsWith('-')) => "add-paths",
        ["commit", ..] when TryReadCommitArguments(args, out _, out _, out _, out var offset) =>
            offset == args.Count ? "commit-message" : "commit-pathspec",
        ["checkout", "-b", _] or ["checkout", "-b", _, _] => "checkout-new",
        ["checkout", var branch] when !branch.StartsWith('-') => "checkout-existing",
        ["switch", "-c", _] => "switch-new",
        ["branch", "-M", _] => "branch-rename",
        ["branch", _, ..] when args.Count is 2 or 3 && !args[1].StartsWith('-') => "branch-create",
        ["update-ref", _, ..] when args.Count is 3 or 4 &&
            args[1].StartsWith("refs/heads/", StringComparison.Ordinal) => "update-ref",
        ["worktree", "list", "--porcelain"] or ["worktree", "list", "--porcelain", "-z"] => "worktree-list-porcelain",
        ["worktree", "add", _, _] or ["worktree", "add", "--detach", _, _] or ["worktree", "add", "-b", _, _, _] => "worktree-add",
        ["worktree", "remove", _] or ["worktree", "remove", "--force", _] => "worktree-remove",
        ["status", "--porcelain"] or ["status", "--porcelain=v2", "--branch"] => "status-porcelain",
        _ when IsExplicitStatusForm(args) => "status-porcelain-general",
        ["diff", "HEAD"] => "diff-head-clean",
        ["show-ref", "--verify", _] or ["show-ref", "--verify", "--quiet", _] => "show-ref-verify",
        ["show", var spec] when spec.Contains(':') => "show-blob",
        ["show", "-s", "--format=%cI", _, "--"] => "show-commit-date",
        ["merge", "--ff-only", _] => "merge-fast-forward",
        ["merge", "--no-ff", "-m", _, _] or ["merge", "--no-ff", "--no-edit", _] => "merge-commit",
        ["merge", "--no-edit", _] => "merge-commit",
        ["revert", "--no-edit", _] or ["revert", "--no-edit", "-m", "1", _] => "revert",
        _ => InProcessGitRankedRemainderForms.IdentifyShape(args)
    };

    private static bool ArgumentsRefused(IReadOnlyList<string> args, string shape) => shape switch
    {
        "init" => TryReadInitArguments(args, out _, out var branch, out _) && !ValidBranchArgument(branch),
        "config-set" => !TryEncodeConfigValue(args[^2], args[^1], out _),
        "checkout-new" or "switch-new" or "checkout-existing" or "branch-rename" or "branch-create" =>
            !ValidBranchArgument(args[shape == "checkout-existing" || shape == "branch-create" ? 1 : 2]) ||
            args is ["checkout", "-b", _, var start] && (start.Length == 0 || start.StartsWith('-')),
        "add-ignore-aware" => args.Skip(SeparatedAddOffset(args)).Any(path =>
            !SafeFixturePath(path.EndsWith('/') ? path[..^1] : path)),
        "rev-parse" => string.IsNullOrWhiteSpace(args[^1]) || args[^1].Contains('\0'),
        "commit-message" or "commit-pathspec" =>
            TryReadCommitArguments(args, out var messages, out _, out _, out _) &&
            messages.Any(message => message.Any(c => c < 32 || c > 126)),
        _ => false
    };

    private static bool ValidBranchArgument(string branch)
    {
        if (!ValidBranch(branch)) return false;
        try { ValidateRef("refs/heads/" + branch); }
        catch (InvalidDataException) { return false; }
        return true;
    }

    private static bool IsConfigKey(string key) => key.ToLowerInvariant() is
        "user.name" or "user.email" or "commit.gpgsign" or "core.autocrlf" or "core.hookspath";

    private static bool TryReadInitArguments(IReadOnlyList<string> args, out bool quiet, out string branch,
        out bool emptyTemplate)
    {
        quiet = emptyTemplate = false;
        branch = "master";
        for (var i = 1; i < args.Count; i++)
        {
            if (args[i] is "-q" or "--quiet") quiet = true;
            else if (args[i] is "-b" or "--initial-branch" && i + 1 < args.Count) branch = args[++i];
            else if (args[i].StartsWith("--initial-branch=", StringComparison.Ordinal)) branch = args[i][17..];
            else if (args[i] == "--template=") emptyTemplate = true;
            else return false;
        }
        return true;
    }

    private static bool TryEncodeConfigValue(string key, string value, out string encoded)
    {
        encoded = value;
        switch (key.ToLowerInvariant())
        {
            case "commit.gpgsign":
            case "core.autocrlf":
                return value == "false";
            case "core.hookspath":
                if (!Path.IsPathFullyQualified(value) || !SimpleValue(value.Replace('\\', '/'))) return false;
                encoded = value.Replace("\\", "\\\\");
                return true;
            default:
                return SimpleValue(value);
        }
    }

    private static bool IsInertHooksDirectory(string value)
    {
        if (!TryEncodeConfigValue("core.hooksPath", value, out _)) return false;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        var volume = Path.GetPathRoot(full)!;
        if (full == volume || !SafeLocation(volume, Path.GetRelativePath(volume, full))) return false;
        return !Path.Exists(full) || Directory.Exists(full) &&
            Directory.EnumerateFileSystemEntries(full).All(path => path.EndsWith(".sample", StringComparison.Ordinal) &&
                (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0);
    }

    private static bool IsExplicitStatusForm(IReadOnlyList<string> args) =>
        args is ["status", "--porcelain=v1" or "--porcelain=v2",
            "--untracked-files=no" or "--untracked-files=normal" or "--untracked-files=all"];

    private static int SeparatedAddOffset(IReadOnlyList<string> args) => args switch
    {
        ["add", "--", _, ..] => 2,
        ["add", "-f", "--", _, ..] => 3,
        _ => 0
    };

    private static int RevisionOffset(IReadOnlyList<string> args)
    {
        var offset = 1;
        while (offset < args.Count && args[offset] is "--verify" or "-q" or "--quiet") offset++;
        return offset;
    }

    private static bool IsMetadataForm(IReadOnlyList<string> args) =>
        args is ["rev-parse", _, ..] && args.Count <= 4 &&
        args.Skip(1).All(flag => flag is "--is-inside-work-tree" or "--show-toplevel" or "--git-dir") &&
        args.Skip(1).Distinct(StringComparer.Ordinal).Count() == args.Count - 1;

    private static bool TryReadMetadata(FixtureRepositoryWriter writer, IReadOnlyList<string> args, out string output)
    {
        output = "";
        var result = new StringBuilder();
        foreach (var flag in args.Skip(1))
        {
            if (!GitMetadataLookup.TryAnswer(writer.Root, ["rev-parse", flag], GitProbeRefFileFastPath.ReadEnvironment,
                    out var answer)) return false;
            result.Append(answer);
        }
        output = result.ToString();
        return true;
    }

    // SafeRepository has already validated the fixture's config and ref store layout.
    // Resolve only unambiguous local branches and loose commit IDs beyond the product reader's allowlist.
    internal static bool TryReadFixtureRevision(FixtureRepositoryWriter writer, string revision, out string id)
    {
        id = "";
        if (Path.Exists(Path.Combine(writer.CommonDirectory, "packed-refs")) ||
            Path.Exists(Path.Combine(writer.CommonDirectory, "packed-refs.lock"))) return false;

        string? resolved = revision;
        string? reference = null;
        if (revision == "HEAD")
        {
            if (HasConflictingRevision(writer, revision, "HEAD"))
                return false;
            resolved = GitRevisionReader.ReadBranchMetadataLine(Path.Combine(writer.GitDirectory, "HEAD"));
            if (resolved is not null && resolved.StartsWith("ref: refs/heads/", StringComparison.Ordinal))
                reference = resolved[5..];
        }
        else if (revision.Length == 40 && revision.All(char.IsAsciiHexDigit))
        {
            if (HasConflictingRevision(writer, revision, primary: null))
                return false;
            resolved = revision.ToLowerInvariant();
        }
        else
        {
            var qualified = revision.StartsWith("refs/heads/", StringComparison.Ordinal);
            var branch = qualified ? revision[11..] : revision;
            if (!SafeFixturePath(branch) || !ValidBranchArgument(branch)) return false;
            reference = "refs/heads/" + branch;
            if (HasConflictingRevision(writer, revision, reference)) return false;
        }

        if (reference is not null)
        {
            ValidateRef(reference);
            if (!SafeFileLocation(writer.CommonDirectory, reference) ||
                !GitRevisionReader.TryProbeLooseRef(writer.CommonDirectory, reference, out var exists, out var path) ||
                !exists)
                return false;
            resolved = GitRevisionReader.ReadBranchMetadataLine(path);
        }

        if (resolved is null) return false;
        writer.ReadObject(resolved, "commit");
        id = resolved;
        return true;
    }

    private static bool HasConflictingRevision(FixtureRepositoryWriter writer, string revision, string? primary)
    {
        string[] candidates = [revision, "refs/" + revision, "refs/tags/" + revision, "refs/heads/" + revision,
            "refs/remotes/" + revision, "refs/remotes/" + revision + "/HEAD"];
        return candidates.Any(candidate => candidate != primary &&
            Path.Exists(Path.Combine(writer.CommonDirectory, candidate)));
    }

    private static bool TryReadCleanTracked(FixtureRepositoryWriter writer, Dictionary<string, string> staged,
        out Dictionary<string, byte[]> working)
    {
        if (!writer.TryReadTracked(staged.Keys, out working) ||
            staged.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != staged.Count) return false;
        foreach (var (path, id) in staged)
            if (!working.TryGetValue(path, out var bytes) || HashBlob(bytes) != id) return false;
        return true;
    }

    private static bool PlanCheckout(FixtureRepositoryWriter writer, IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string>? environment, Dictionary<string, string> config, string reference, string head,
        Dictionary<string, string> committed, Dictionary<string, string> staged, out Action? action, out string error)
    {
        action = null;
        error = "";
        var create = args.Count == 4;
        var branch = args[create ? 2 : 1];
        var start = create ? args[3] : branch;
        var nextRef = "refs/heads/" + branch;
        if (!SafeFixturePath(branch) || !SafeFileLocation(writer.CommonDirectory, nextRef) ||
            !SafeFileLocation(writer.GitDirectory, "logs/HEAD") ||
            HasCommitInProgress(writer.GitDirectory) || Path.Exists(Path.Combine(writer.GitDirectory, "MERGE_MSG")) ||
            Path.Exists(Path.Combine(writer.GitDirectory, "MERGE_RR"))) return false;
        if (Path.Exists(Path.Combine(writer.CommonDirectory, "packed-refs")))
            return Refuse(PackedRefs, checkout: true);
        var registrations = Path.Combine(writer.CommonDirectory, "worktrees");
        if (Path.Exists(registrations) &&
            (!Directory.Exists(registrations) || !TryReadWorktrees(writer, allowAnnotations: false, out var worktrees) ||
                worktrees.Count == 1 || worktrees.Skip(1).Any(entry =>
                    string.Equals(entry.Reference, nextRef, StringComparison.OrdinalIgnoreCase))))
            return Refuse(RegisteredLinkedWorktrees, checkout: true);
        if (!EqualFiles(committed, staged) || !TryReadCleanTracked(writer, staged, out var working))
            return Refuse(DirtyOrUnreadableWorkingTree, checkout: true);
        if (!TryIdentity("COMMITTER", environment, config, out var who)) return false;

        string target;
        if (create)
        {
            if (RefExists(writer, nextRef) || !SafeFileLocation(writer.CommonDirectory, "logs/" + nextRef) ||
                !TryReadFixtureRevision(writer, start, out target)) return false;
        }
        else
        {
            if (Path.Exists(Path.Combine(writer.Root, branch)) || writer.ReadRef(nextRef) is not { } existing ||
                !TryReadFixtureRevision(writer, branch, out target) || target != existing) return false;
        }

        var targetFiles = target == head ? committed : writer.ReadCommitFiles(target);
        if (!TryPlanCheckoutFiles(writer, committed, targetFiles, out var deleted, out var written)) return false;
        // CRLF checkouts without an explicit conversion policy can depend on Git's config outside the fixture.
        if ((deleted.Length != 0 || written.Count != 0) && config.GetValueOrDefault("core.autocrlf") != "false" &&
            working.Values.Concat(written.Values).Any(bytes => bytes.Contains((byte)'\r'))) return false;

        action = () =>
        {
            if (deleted.Length != 0 || written.Count != 0)
                writer.ApplyCheckoutFiles(targetFiles, deleted, written);
            if (create)
            {
                writer.WriteRef(nextRef, target);
                writer.AppendReflog(nextRef, null, target, who, $"branch: Created from {start}");
            }
            writer.WriteHead(branch);
            writer.AppendReflog("HEAD", head, target, who, $"checkout: moving from {reference[11..]} to {branch}");
        };
        error = create ? $"Switched to a new branch '{branch}'\n" :
            nextRef == reference ? $"Already on '{branch}'\n" : $"Switched to branch '{branch}'\n";
        return true;
    }

    private static bool TryPlanCheckoutFiles(FixtureRepositoryWriter writer, Dictionary<string, string> current,
        Dictionary<string, string> target, out string[] deleted, out Dictionary<string, byte[]> written)
    {
        deleted = current.Keys.Except(target.Keys, StringComparer.Ordinal).ToArray();
        written = new(StringComparer.Ordinal);
        if (current.Keys.Union(target.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Count() !=
            current.Keys.Union(target.Keys).Count()) return false;

        foreach (var (path, id) in target)
        {
            if (!SafeFixturePath(path) || IsAttributesFile(path) || writer.HasWorkingAttributes(path) ||
                !SafeFileLocation(writer.Root, path)) return false;
            var tracked = current.TryGetValue(path, out var previousId);
            if (!tracked && Path.Exists(Path.Combine(writer.Root, path))) return false;
            if (previousId == id) continue;
            written.Add(path, writer.ReadObject(id, "blob"));
        }
        return true;
    }

    private static bool PlanBranchRename(FixtureRepositoryWriter writer, string branch,
        IReadOnlyDictionary<string, string>? environment, Dictionary<string, string> config, string reference,
        string? head, out Action? action)
    {
        action = null;
        var nextRef = "refs/heads/" + branch;
        var oldLog = "logs/" + reference;
        var nextLog = "logs/" + nextRef;
        if (!SafeFixturePath(branch) || !SafeFixturePath(reference) ||
            reference.Equals(nextRef, StringComparison.OrdinalIgnoreCase) ||
            !SafeFileLocation(writer.CommonDirectory, reference) || !SafeFileLocation(writer.CommonDirectory, nextRef) ||
            !SafeFileLocation(writer.CommonDirectory, oldLog) || !SafeFileLocation(writer.CommonDirectory, nextLog) ||
            !SafeFileLocation(writer.GitDirectory, "logs/HEAD") ||
            Path.Exists(Path.Combine(writer.CommonDirectory, "packed-refs")) ||
            Path.Exists(Path.Combine(writer.CommonDirectory, "packed-refs.lock")) ||
            Path.Exists(Path.Combine(writer.CommonDirectory, "worktrees")) ||
            HasCommitInProgress(writer.GitDirectory)) return false;

        var target = writer.ReadRef(nextRef);
        var nextLogPath = Path.Combine(writer.CommonDirectory, nextLog);
        if (target is null && File.Exists(nextLogPath)) return false;
        if (head is null)
        {
            if (target is not null) return false;
            action = () => writer.WriteHead(branch);
            return true;
        }
        if (!TryIdentity("COMMITTER", environment, config, out var who)) return false;

        var oldLogPath = Path.Combine(writer.CommonDirectory, oldLog);
        var history = File.Exists(oldLogPath) ? File.ReadAllBytes(oldLogPath) : [];
        var subject = $"Branch: renamed {reference} to {nextRef}";
        action = () =>
        {
            writer.WriteRef(nextRef, head);
            if (history.Length > 0) AtomicWrite(nextLogPath, history);
            else if (target is not null) File.Delete(nextLogPath);
            writer.AppendReflog(nextRef, head, head, who, subject);
            // Git logs the removal of HEAD's old target, then the retargeting of HEAD.
            writer.AppendReflog("HEAD", head, MissingId, who, subject);
            File.Delete(Path.Combine(writer.CommonDirectory, reference));
            File.Delete(oldLogPath);
            writer.WriteHead(branch);
            writer.AppendReflog("HEAD", null, head, who, subject);
        };
        return true;
    }
}
