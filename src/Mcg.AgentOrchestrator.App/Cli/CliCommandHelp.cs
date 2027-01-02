using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliCommandHelp
{
    public const string ConductUsage = "Usage: conduct <goal-id-prefix> [--policy <Conservative|Permissive|Manual>] [--watch [--poll-seconds <n>]], or conduct --loop [--no-dispatch] [--max-iterations <n>] [--max-duration <seconds>] [--watch|--daemon] [--poll-seconds <n>] [--unscoped-stall-ticks <n>]";
    public const string GoalUsage = "Usage: goal <objective> [--pipeline <auto|scout|developer-reviewer|developer-only>] [--epic <id-or-title>] [--simple] [--from-backlog] [--run --confirm-batch-start] [--backlog-item <id-prefix> --backlog-coverage <full|slice>] [--request-key <key>] [--depends-on <goal-prefix>] [--repositories default,<key>[,<key>...]] | goal --text-file <path> [--override-draft-checks <reason>] [--pipeline <auto|scout|developer-reviewer|developer-only>] [--epic <id-or-title>] [--request-key <key>] [--depends-on <goal-prefix>] [--repositories default,<key>[,<key>...]] | goal --brief-file <path> [--override-draft-checks <reason>] [--pipeline <auto|scout|developer-reviewer|developer-only>] [--epic <id-or-title>] [--request-key <key>] [--depends-on <goal-prefix>] [--repositories default,<key>[,<key>...]] (--depends-on is repeatable, combines with --backlog-item and cannot be combined with --simple, --run or --from-backlog)";
    public const string SimpleGoalUsage = "Usage: simple-goal <objective> [--epic <id-or-title>] [--dispatch --confirm-dispatch-start] [--backlog-item <id-prefix> --backlog-coverage <full|slice>] [--request-key <key>] | simple-goal --text-file <path> | simple-goal --brief-file <path>";
    public const string BacklogIntakeUsage = "Usage: backlog-intake [filter...] [--create-goal|--create-simple-goal] [--epic <id-or-title>] [--force-reclaim] [--pipeline <auto|scout|developer-reviewer|developer-only>] [--backlog-item <id-prefix> --backlog-coverage <full|slice>] [--request-key <key>]";
    public const string AcceptanceUsage = "Usage: acceptance [goal-id-prefix] [--skip-verify] [--keep-workspace] [--no-record] [--autonomy <policy>]";
    public const string RunGoalUsage = "Usage: run-goal [goal-id-prefix] --confirm-batch-start [--confirm-large-paid-subscription-start] [--confirm-readiness-risk] [--autonomy <policy>]";
    public const string GoalIntakeStatusUsage = "Usage: goal-intake-status <request-key>";
    public const string OperatorIntentStatusUsage = "Usage: operator-intent-status <intent-id> [<intent-id> ...] [--json] [--wait [seconds]] (with --json: exactly one id, mcg.operator-intent envelope; default 300 seconds; with --wait: exit 0 all Applied, 2 any Rejected, 3 any Pending/Claimed at shared deadline; Rejected takes precedence; without --wait: one read per id, exit 0)";
    public const string GoalBoardUsage = GoalBoardOptions.Usage;
    public const string GoalReplaceUsage = "Usage: goal-replace <predecessor-goal-id> --brief-file <path> --reason-file <path> --request-id <guid> --disposition <zero-work-correction|abandon-failed-attempt|supersede-unlanded-attempt> --confirm-goal-replace [--epic <id-or-title>] [--pipeline <auto|scout|developer-reviewer|developer-only>] [--ideation <agent>|--researcher <agent>|--planner <agent>|--developer <agent>|--tester <agent>|--reviewer <agent>]";
    public const string AddTaskUsage = "Usage: add-task [--goal <goal-prefix>] <role> <description> [--before-role <role>] [--wait[=<seconds>]] | add-task [--goal <goal-prefix>] <role> --text-file <path> [--before-role <role>] [--wait[=<seconds>]]" +
        " [--idempotency-key <key>] [--operator-actor <actor>] [--actor-kind <human|agent>] [--json]";
    public const string RetryUsage = "Usage: retry [--goal <goal-prefix>] <task-number> <message> [--cause <cause>] [--goal <goal-prefix>] [--mechanical] [--json] | retry [--goal <goal-prefix>] <task-number> --text-file <path> [--cause <cause>] [--goal <goal-prefix>] [--mechanical] [--wait[=<seconds>]] [--json]";
    public const string NoteUsage = "Usage: note <task-number> <message> [--gate-deliverable <id>...] | note <goal-prefix> <task-number> <message> [--gate-deliverable <id>...] | note --goal <goal-prefix> <task-number> <message> [--gate-deliverable <id>...] | note <task-number> --text-file <path> [--gate-deliverable <id>...]";
    public const string ProgressUsage = "Usage: progress [--goal <goal-prefix>] <task-number> <status> <message> [--goal <goal-prefix>] [--json] | progress [--goal <goal-prefix>] <task-number> <status> --text-file <path> [--goal <goal-prefix>] [--wait[=<seconds>]] [--json]";
    public const string VerifyManualUsage = "Usage: verify-manual [--goal <goal-prefix>] <task-number> <passed|failed> <note> [--goal <goal-prefix>] [--json] | verify-manual [--goal <goal-prefix>] <task-number> <passed|failed> --text-file <path> [--goal <goal-prefix>] [--wait[=<seconds>]] [--json]";
    public const string AdjudicateUsage = "Usage: adjudicate [--goal <goal-prefix>] <task-number> <close|reopen-regate|route> --text-file <path> --evidence <ref>... [--cause <cause>] [--ruling-text-file <path> (route only)] [--reversibility <reversible|reversible-with-cost|irreversible>] [--precedent <decision-id|rule>] [--actor-kind <human|agent>] [--wait[=<seconds>]] [--json]";
    public const string ApprovePolicyChangeUsage = "Usage: approve-policy-change <goal-prefix> <full-candidate-sha> --text-file <reason-path> [--idempotency-key <key>] [--wait[=<seconds>]] [--json]";
    public const string RecoverUsage = "Usage: recover <goal-prefix> <note> | recover <goal-prefix> --text-file <path>";
    public const string AcceptanceRetryUsage = "Usage: acceptance-retry <goal-prefix> <reason> --confirm-acceptance-retry";
    public const string GoalAmendUsage = "Usage: goal-amend <goal-prefix> --waive <criterion-number|exact-text> --reason <reason> [--disposition <criterion-reference>=<prose>] [--disposition-file <criterion-reference>=<path>] [--actor <name>] | goal-amend <goal-prefix> --waive <criterion-number|exact-text> --reason-file <path> [--disposition <criterion-reference>=<prose>] [--disposition-file <criterion-reference>=<path>] [--actor <name>]";
    public const string ReviseUsage = "Usage: revise <goal-prefix> <new-brief> [--reason <reason>] [--supersede-answer <clarification-id>=<replacement>...] [--correct-ruling <ruling-id>=<replacement>...] | revise <goal-prefix> --brief-file <path|-> [--reason <reason>|--reason-file <path|->] [--supersede-answer <clarification-id>=<replacement>...] [--correct-ruling <ruling-id>=<replacement>...] | revise <goal-prefix> --history (- reads stdin for revise file flags)";
    public const string AnswerUsage = "Usage: " + AnswerHumanInputCommand.Usage;
    public const string SupersedeUsage = "Usage: supersede <goal-id> <clarification-id> <answer> | supersede <goal-id> <clarification-id> --text-file <path>";
    public const string GateSatisfiedUsage = "Usage: gate-satisfied <request-id|task-note-record-id> <deliverable-id> <evidence> | gate-satisfied <request-id|task-note-record-id> <deliverable-id> --text-file <path>";
    private const string AttentionHistorySyntax = "attention show [--all|--include-parked]";
    private const string AttentionShowTargetSyntax = "[[--goal] <goal-id-prefix>]";
    private const string AttentionShowSyntax = AttentionHistorySyntax + " [--limit <n>] " + AttentionShowTargetSyntax;
    private const string AttentionDismissSyntax = "attention dismiss --item <item-id or full human-input request id> | attention dismiss [--goal] <goal-id-prefix> (collaboration items and human-input requests)";
    private const string AttentionInlineAnswerSyntax = "attention answer [<goal-id-prefix>] <clarification-id|human-wait-request-id> <answer> [--amendment accept|decline]";
    private const string AttentionFileAnswerSyntax = "attention answer [<goal-id-prefix>] <clarification-id|human-wait-request-id> --text-file <path> [--operator-actor <id>] [--actor-kind Human|Agent] [--evidence <ref>] [--precedent <ref>] [--amendment accept|decline] (--amendment may precede or follow --text-file)";
    private const string AttentionVerdictSyntax = " [--verdict passed|failed]";
    private const string AttentionGrantSyntax = " [--grant-file <path> --grant-purpose <text> [--grant-new] | --grant-all-listed --grant-purpose <text>]";
    private const string AttentionMapSyntax = " [--map-criterion <number> --map-owner <acceptance|operator>]";
    private const string AttentionRoutingSyntax = " [--route developer [--cause <RetryCause>]] [--idempotency-key <key>]";
    private const string AttentionSupersedeSyntax = " [--supersede (--reason <text> | --reason-file <path>)]";
    private const string AttentionHoldSyntax = " [--override-author-hold]";
    private const string AttentionWaitSyntax = " [--wait[=<seconds>]]";
    private const string AttentionTextActionSyntax = AttentionDismissSyntax + " | " +
        AttentionInlineAnswerSyntax + AttentionHoldSyntax + " | " + AttentionFileAnswerSyntax + AttentionHoldSyntax + AttentionRoutingSyntax;
    private const string AttentionTextUsage = "Usage: " + AttentionHistorySyntax + " " + AttentionShowTargetSyntax +
        " | " + AttentionTextActionSyntax;

    internal const string AttentionShowUsage = "Usage: " + AttentionShowSyntax;
    public const string AttentionUsage = "Usage: attention [list] --json | attention list --summary --json | attention list --json --summary | attention show [--goal] [<goal-id-prefix>] --json | " +
        AttentionShowSyntax + " | " + AttentionDismissSyntax + " | " + AttentionInlineAnswerSyntax + AttentionHoldSyntax + AttentionVerdictSyntax + AttentionGrantSyntax + AttentionMapSyntax + AttentionSupersedeSyntax + AttentionWaitSyntax + " [--json] | " +
        AttentionFileAnswerSyntax + AttentionHoldSyntax + AttentionVerdictSyntax + AttentionGrantSyntax + AttentionMapSyntax + AttentionRoutingSyntax + AttentionSupersedeSyntax + AttentionWaitSyntax + " [--json]";
    public const string AbandonGoalUsage = "Usage: abandon-goal <goal-id-prefix> <reason> [--confirm-goal-abandon] | abandon-goal <goal-id-prefix> --text-file <path> [--confirm-goal-abandon]";
    public const string CancelGoalUsage = "Usage: cancel-goal <goal-id-prefix> <reason> [--confirm-goal-stop] | cancel-goal <goal-id-prefix> --text-file <path> [--confirm-goal-stop]";
    public const string SupersedeGoalUsage = "Usage: supersede-goal <goal-id-prefix> <reason> [--confirm-goal-stop] | supersede-goal <goal-id-prefix> --text-file <path> [--confirm-goal-stop]";
    public const string ParkGoalUsage = "Usage: park-goal <goal-id-prefix> <reason> [--confirm-goal-park] | park-goal <goal-id-prefix> --text-file <path> [--confirm-goal-park]";
    public const string UnparkGoalUsage = "Usage: unpark-goal <goal-id-prefix> <reason> [--confirm-goal-unpark] | unpark-goal <goal-id-prefix> --text-file <path> [--confirm-goal-unpark]";
    public const string StopUsage = "Usage: stop <goal-id-prefix> <reason> --as cancel|park|abandon|supersede | stop <goal-id-prefix> --text-file <path> --as cancel|park|abandon|supersede";
    public const string SubscriptionDispatchUsage = "Usage: subscription-dispatch <task-number>|<goal-prefix> <task-number>|--goal <goal-prefix> <task-number> [--confirm-limit-review <note>|--confirm-limit-review --text-file <path>] [--subscription-model <model>] [--subscription <profile>] [--subscription-reasoning <effort>] [--allow-git-reference]";
    public const string RefreshDispatchSyntax = "refresh-dispatch <task-number>|<goal-prefix> <task-number>|--goal <goal-prefix> <task-number> [--history] [--history-limit <n>]";
    public const string RefreshDispatchUsage = "Usage: " + RefreshDispatchSyntax;
    public const string InquiryUsage = "Usage: inquiry <goal-prefix> <task-number> --text-file <question>";
    public const string AgentUsage = "Usage: agent <role> <provider> <model> [name] [--complex-model <model>] [--subscription-model <model>] [--subscription-reasoning <effort>]";
    public const string AgentAddUsage = "Usage: agent-add <role> <provider> <model> [name] [--complex-model <model>] [--subscription-model <model>] [--subscription-reasoning <effort>] [--allow-unlisted]";
    public const string WorkspaceUsage = "Usage: workspace [create|merge|rebase|remove] [goal-id-prefix] [--force-terminal-cleanup]";
    public const string WorkspaceCreateUsage = "Usage: workspace create [goal-id-prefix]";
    public const string ReassignAgentUsage = "Usage: reassign-agent [--goal <goal-prefix>|<goal-prefix>] <task-number> <agent-id>|--model <provider>/<model> [--effort <level>] [--profile <name>]";
    public const string BacklogListUsage = "Usage: backlog-list [--all] [--limit <n>] [--status <value>] [--text <pattern>|--text=<leading-dash-pattern>] [--json] [--newest-first] [--no-epic]";
    public const string GoalsUsage = "Usage: goals [--epic <id-or-title>] [--json] [--no-epic] [--active]";
    public const string BriefExportUsage = "Usage: brief-export <goal-prefix> --file <path>";
    public const string PlannerEvidenceUsage = "Usage: planner-evidence <goal-prefix>";
    public const string BacklogTriageUsage = "Usage: backlog-triage [--limit <n>] [--stale-days <n>]";
    public const string BacklogPremiseCheckUsage = "Usage: backlog-premise-check [--min-age-days <n>]";
    public const string BacklogPremiseCloseUsage = "Usage: backlog-premise-close <id-prefix> [<id-prefix> ...] --confirm-backlog-premise-close [--min-age-days <n>]";
    public const string BacklogAddUsage = "Usage: backlog-add <title> [body] [--bundled-reason <text>] [--epic <id-or-title>] [--depends-on <id-prefix>] [--no-similar] | backlog-add --title <title> [--text-file <path>|--body-file <path>] [--bundled-reason <text>] [--epic <id-or-title>] [--depends-on <id-prefix>] [--no-similar] | backlog-add <title> --text-file <path> [--bundled-reason <text>] [--epic <id-or-title>] [--depends-on <id-prefix>] [--no-similar] | backlog-add <title> --body-file <path> [--bundled-reason <text>] [--epic <id-or-title>] [--depends-on <id-prefix>] [--no-similar]";
    public const string BacklogUpdateUsage = "Usage: backlog-update <id-prefix> [--title <text>] [--description <text> | --text-file <path> | --body-file <path>] [--bundled-reason <text>] [--priority <" + BacklogPriorityLevels.UsageLevels + ">] [--tags <csv>] [--status <open|done|superseded>] [--next | --no-next]";
    public const string BacklogShowUsage = "Usage: backlog-show <id-prefix> [--summary] [--json]";
    public const string BacklogAnnotateUsage = "Usage: backlog-annotate <id-prefix> <note> | backlog-annotate <id-prefix> --text-file <path>";
    public const string BacklogCloseUsage = "Usage: backlog-close <id-prefix> [reason] | backlog-close <id-prefix> --reason-file <path> | backlog-close <id-prefix> --text-file <path>";
    public const string BacklogSupersedeUsage = "Usage: backlog-supersede <old-id-prefix> <new-id-prefix>";
    public const string BacklogUnsupersedeUsage = "Usage: backlog-unsupersede <id-prefix>";
    public const string BacklogLinkUsage = "Usage: backlog-link <canonical-id-prefix> <duplicate-id-prefix> [--related | --related-cause]";
    public const string BacklogDependsUsage = "Usage: backlog-depends <item-prefix> --on <prerequisite-prefix> | backlog-depends <item-prefix> --remove <prerequisite-prefix> | backlog-depends <item-prefix> --clear";
    public const string BacklogReopenUsage = "Usage: backlog-reopen <id-prefix> [reason]";
    public const string BacklogViewUsage = "Usage: backlog-view";
    public const string BacklogSimilarUsage = "Usage: backlog-similar <query text> [--limit <n>] [--status <value>] [--excerpt] | backlog-similar --id <backlog-id> [--limit <n>] [--status <value>] [--excerpt]";
    public const string EpicAddUsage = "Usage: epic-add <title> [description] | epic-add --title <title> [--body-file <path>|--text-file <path>] | epic-add --text-file <path>";
    public const string EpicShowUsage = "Usage: epic-show <epic>";
    public const string ExperimentAddUsage = "Usage: experiment-add --spec <path>";
    public const string ExperimentShowUsage = "Usage: experiment-show <experiment> [--as-of <timestamp-with-offset>]";
    public const string ExperimentDecideUsage = "Usage: experiment-decide <experiment> --outcome <confirmed|refuted|inconclusive> --evidence <reference> --action <text>";
    public const string ExperimentExtendUsage = "Usage: experiment-extend <experiment> --count <n> --reason <text>";
    public const string ExperimentAddPairUsage = "Usage: experiment-add-pair <experiment> --baseline <goal-prefix> --comparison <goal-prefix> --reason-file <path>";
    public const string ExperimentTrainBacktestUsage = "Usage: experiment-train-backtest --since <timestamp with offset> [--training-count <n>]";
    public const string ExperimentApplyFlagUsage = "Usage: experiment-apply-flag <experiment> [--operator-actor <actor>] [--actor-kind <human|agent>] [--idempotency-key <key>] [--wait[=<seconds>]] [--json]";
    public const string EpicRenameUsage = "Usage: epic-rename <epic> <new-title>";
    internal const string EpicDescribeSyntax = "epic-describe <epic> <text> | epic-describe <epic> --text-file <path> | epic-describe <epic> --program <on|off>";
    public const string EpicDescribeUsage = "Usage: " + EpicDescribeSyntax;
    public const string EpicPlanUsage = "Usage: epic-plan <epic>";
    public const string EpicPlanAddUsage = "Usage: epic-plan-add <epic> --backlog <id> [--at <n>] | epic-plan-add <epic> --step-file <path> [--at <n>]";
    public const string EpicPlanMoveUsage = "Usage: epic-plan-move <epic> <n> <m>";
    public const string EpicPlanRemoveUsage = "Usage: epic-plan-remove <epic> <n>";
    public const string EpicPlanDoneUsage = "Usage: epic-plan-done <epic> <n>";
    public const string EpicDecideUsage = "Usage: epic-decide <epic> --text-file <path> [--by <name>]";
    public const string EpicBarUsage = "Usage: epic-bar <epic> --text-file <path>";
    public const string EpicAssignUsage = "Usage: epic-assign <goal-or-backlog-id> <epic> [--plan-at <n>]";
    public const string EpicAssignManyUsage = "Usage: epic-assign-many <epic> [<id>...] [--ids-file <path>] [--dry-run]";
    public const string EpicListUsage = "Usage: epic-list [--since <Nh|Nd|timestamp>]";
    public const string EpicMembersUsage = "Usage: epic-members <epic>";
    public const string EpicSuggestUsage = "Usage: epic-suggest | epic-suggestions";
    public const string ProjectAddUsage = "Usage: project-add <title> | project-add --text-file <path>";
    private static readonly CommandHelpEntry ProjectEventSources = new(
        ProjectEventSourcesCommand.Usage,
        "Export registered fleet conduct-tail sources as UTF-8 label=absolute-path records. Read-only; independent of project selection. Missing log files are valid.");
    public const string ProjectAssignUsage = "Usage: project-assign <epic> <project>";
    public const string PortfolioUsage = "Usage: portfolio | portfolio-view";
    public const string DogfoodLogUsage = "Usage: dogfood-log list [--limit <n>] | dogfood-log add [goal-prefix]";
    public const string OperatorCommandsUsage = "Usage: operator-commands [--help]";
    public const string GateStatusUsage = "Usage: gate-status [--json]";
    public const string TrialCompareUsage = "Usage: trial-compare --spec <path> [--receipts <directory>] [--timeout-seconds <seconds>] [--format text|json]. Spec source: explicit baseCommit + canonical workload, or historical goal/task/dispatch selector (mutually exclusive).";
    public const string AcceptanceEngineUsage = "Usage: acceptance-engine status | acceptance-engine clear <repair-or-operator-note>";
    public const string RunEventsMaintenanceUsage = "Usage: run-events-maintenance [--tick-max-age-days <days>] [--keep-tick-rows <count>] [--payload-max-bytes <bytes>] [--batch-size <rows>] [--legacy-purge-oversized-ticks] [--vacuum]";
    public const string SelectedExecutionBackstopPruneUsage = "Usage: selected-execution-backstop-prune [--confirm-prune]";
    public const string StateDatabaseMaintenanceUsage = "Usage: state-db-maintenance plan | state-db-maintenance execute --confirm-offline | state-db-maintenance convert-copy --output <path> --confirm-offline | state-db-maintenance convert-live --confirm-offline --confirm-live-replacement";
    public const string RunEventUsage = "Usage: run-event show <sequence> [--format text|json]";
    public const string FlakeCensusUsage = "Usage: flake-census [--min-goals <n>] [--since <yyyy-MM-dd|ISO-8601-with-offset>]";
    public const string OwnerDigestUsage = "Usage: owner-digest [--since <ISO-8601-with-offset>] [--until <ISO-8601-with-offset>] [--json] [--rounds] [--relaunch]";
    public const string FailureClustersUsage = "Usage: failure-clusters [--since <ISO-8601>] [--until <ISO-8601>] [--top <n>] [--json]";
    public const string StorageHealthUsage = "Usage: storage-health [--json]";
    public const string GateStatsUsage = "Usage: gate-stats lanes [--last <n>] [--json] | gate-stats classes [--last <n>] [--lane <name>] [--top <k>] [--json] | gate-stats compare --before <iso-time> --after <iso-time> [--last <n>] [--json] | gate-stats flakes [--last <n>] [--top <k>] [--json] | gate-stats waits [--last <n>] [--top <k>] [--json] | gate-stats slot-waits --since <iso-time> --until <iso-time> [--json] | gate-stats failures [--last <n>] [--json] | gate-stats failure --attempt <id> [--json] | gate-stats replay --gate <manifest.json> [--gate <manifest.json> ...] | gate-stats launches [--last <n>] [--top <k>] [--by-site [--class <name>]] [--by-shape [--class <name>]] [--by-image] [--by-method [--class <name>]] [--scanner-declines] | gate-stats builds [--last-hours <n>] | gate-stats cpu [--last <n>] [--top <k>] | gate-stats git [--last <n>] [--top <k>] | gate-stats memory [--last <n>] [--top <k>] | gate-stats host [--last <n>] [--json] | gate-stats trend [--since <iso-time>] [--window <n>] [--json] | gate-stats lane-prediction [--last <n>] [--json] | gate-stats prior-failure-replay [--days <n>] [--json] | gate-stats flake-landing-replay [--days <n>] [--json] | gate-stats landings [--last <n>] [--json]";
    public const string BuildAttributionUsage = "Usage: build-attribution [--since <ISO-8601>] [--until <ISO-8601>] [--json]";
    public const string IntentCoverageUsage = "Usage: intent-coverage [--since <ISO-8601>] [--until <ISO-8601>] [--min-cases <n>] [--json]";
    public const string RemoteExecutorsUsage = "Usage: remote-executors [--since <ISO-8601>] [--last <N>] [--json]";
    public const string RemoteLaneSelfTestUsage = "Usage: remote-lane-selftest --executor <id> [--timeout-minutes <n>]";
    public const string ExecutorScreenUsage = "Usage: executor-screen [--max-candidates <n>] [--executor <id>] [--wait <minutes>] [--whole-gate [--goal <prefix>] [--max-lanes <n>]]";
    public const string ImpactReplayStatusUsage = "Usage: impact-replay --status --checkpoint-file <path>";
    public const string ImpactReplayUsage = "Usage: impact-replay [--since <yyyy-mm-dd>] [--limit <n>] [--attempts-file <path>] --out <directory> [--floor <name> ...]";
    public const string ExecutorSetSlotsUsage = "Usage: executor-set-slots <executor-id> <slots> [--operator-actor <actor>] [--actor-kind <human|agent>] [--idempotency-key <key>] [--wait[=<seconds>]] [--json]";
    public const string ExecutorSetEnabledUsage = "Usage: executor-set-enabled <executor-id> <true|false> [--operator-actor <actor>] [--actor-kind <human|agent>] [--idempotency-key <key>] [--wait[=<seconds>]] [--json]";
    public const string FocusedEvidenceSetUsage = "Usage: focused-evidence-set [--mode off|shadow|remote-first] [--sample-every <n>] [--operator-actor <actor>] [--actor-kind <human|agent>] [--idempotency-key <key>] [--wait[=<seconds>]] [--json]";
    public const string RoundValueUsage = "Usage: round-value [--since <ISO-8601-with-offset>] [--until <ISO-8601-with-offset>] [--json] [--by-skill] [--by-check] [--by-goal [--goal <goal-id-prefix>]] [--baseline-since <ISO-8601-with-offset> --baseline-until <ISO-8601-with-offset>]";
    public const string LessonUsage = "Usage: lesson record --situation <text> --rule <text> --evidence <ref>... [--applies-to <tag>...] [--goal <goal-prefix>] [--until-goal <goal-prefix>] [--actor-kind human|agent] [--wait[=<seconds>]] [--json] | lesson retire <lesson-id> --reason <text> [--evidence <ref>...] [--wait[=<seconds>]] [--json]" +
        " [--operator-actor <actor>] [--idempotency-key <key>]";
    public const string LessonsUsage = "Usage: lessons [--all] [--applies-to <tag>] [--json]";
    private const string StandingRulingsSyntax =
        "standing-rulings [--all] [--json] | standing-rulings --activity [--all] [--json]";
    public const string StandingRulingsUsage = "Usage: " + StandingRulingsSyntax;
    public const string StandingRulingUsage =
        "Usage: standing-ruling record --question-pattern <text> --decision <text> --scope <description> " +
        "--fork-kind <kind> [--fork-kind <kind> ...] [--topic-key <key> ...] --source-answer <id> " +
        "--source-goal <id> --decider <name> [--id <ruling-id>]" +
        " | standing-ruling supersede <ruling-id> --by <replacement-id> --reason <text>" +
        " | standing-ruling retire <ruling-id> --reason <text>" +
        " | standing-ruling seed" +
        " | " + StandingRulingsSyntax;
    public const string DirectiveUsage = "Usage: directive record --kind intake|pacing|scope --text-file <path> [--expires-at <utc> | --until-handoff] [--actor-kind human|agent] [--operator-actor <actor>] [--idempotency-key <key>] [--wait[=<seconds>]] [--json] | directive retire <id> --reason <text> [--wait[=<seconds>]] [--json] | directive handoff [--note <text>] [--wait[=<seconds>]] [--json]";
    public const string DirectivesUsage = "Usage: directives [--json]";
    public const string EscapeUsage = "Usage: escape record --goal <landed-goal-prefix> --reason <text> --evidence <ref>... [--found-by-goal <goal-prefix>] [--actor-kind human|agent] [--wait[=<seconds>]] [--json]" +
        " [--operator-actor <actor>] [--idempotency-key <key>]";
    public const string ContextUsageUsage = "Usage: context-usage [--since <ISO-8601-with-offset>] [--role <role>] [--json] [--sections | [--until <ISO-8601-with-offset>] [--rework [--top <positive-int>] | --usage-exceptions]]";
    public const string ClaudeUsageBackfillUsage = "Usage: claude-usage-backfill [--since <ISO-8601-with-offset>] [--goal <goal-prefix>] [--apply] [--wait[=<seconds>]] [--json]";
    public const string DriverUsageUsage = """
        Usage: driver-usage register --context <context> --driver-session <label> --surface <claude-code|codex-desktop|codex-cli> --source-session <id> --source-file <path> --from <timestamp> --to <timestamp> [--model <model>] [--parent-source-session <id>] [--mixed] [--operator-actor <actor>] [--actor-kind <human|agent>]
               driver-usage collect --association <registration-intent-id> [--apply] [--operator-actor <actor>] [--actor-kind <human|agent>]
               driver-usage report --context <context> --from <timestamp> --to <timestamp> [--context-target <positive-integer>]
        """;
    public const string PromotionFactsBackfillUsage = "Usage: promotion-facts-backfill [--apply] [--json]";
    public const string AuthorDraftUsage = "Usage: author-draft <backlog-id-prefix>";
    public const string HostExclusionsUsage = "Usage: host-exclusions [--apply]";
    public const string UserPathSweepUsage = "Usage: " + CliUserPathSweepCommand.Name + " [--apply]";
    private const string ConductorStartSyntax = "conductor start [--clear-stop]";
    private const string ConductorOperationsSyntax = "conductor stop [--drain [--drain-timeout-seconds <n>]] | conductor setup [--plan] | conductor apply-intents <goal-prefix|--workspace>";
    public const string ConductorUsage = "Usage: " + ConductorStartSyntax + " | conductor status [--json] | " + ConductorOperationsSyntax;

    private static readonly CommandHelpEntry Conduct = new(
        ConductUsage +
        " [--watch-interval <seconds>] [--quiet] [--stall-warning-seconds <seconds>] [--stall-warning-minutes <minutes>]" +
        $" [--home-build-blocked-commit <sha>] [{ConductorContinuitySupervisor.ChildFlag}]" +
        $" [{ConductorContinuitySupervisor.ExitArtifactFlag} <path>] [{ConductorContinuitySupervisor.ResolverObservationHandoffPrefix}<checkpoint>]",
        "Drive one goal or run the autonomous conductor loop.");

    private static readonly CommandHelpEntry ShadowStart = new(
        CliShadowStartCommandHelp.Usage, CliShadowStartCommandHelp.Description, CliShadowStartCommandHelp.DetailLines);

    private static readonly CommandHelpEntry SimpleGoal = new(
        SimpleGoalUsage +
        " [--ideation <agent>] [--researcher <agent>] [--planner <agent>] [--developer <agent>] [--tester <agent>] [--reviewer <agent>] [--profile <name>]" +
        " (--pipeline is invalid for simple goals)",
        "Create a developer-only goal. Supply an epic id or title or link a source backlog item assigned to an epic.");

    private static readonly CommandHelpEntry BacklogIntake = new(
        BacklogIntakeUsage,
        "Plan or create goals from matching backlog items.");

    private static readonly CommandHelpEntry Acceptance = new(
        AcceptanceUsage +
        " [--autonomy-policy <policy>]",
        "Run acceptance evidence and merge for a verified goal.");

    private static readonly CommandHelpEntry RunGoal = new(
        RunGoalUsage +
        " [--autonomy-policy <policy>]",
        "Drive an existing goal through subscription dispatch until it is verified or blocked.");

    private static readonly CommandHelpEntry Goal = new(
        GoalUsage +
        " [--summary] [--ideation <agent>] [--researcher <agent>] [--planner <agent>] [--developer <agent>] [--tester <agent>] [--reviewer <agent>] [--profile <name>]" +
        " [--dispatch] [--confirm-dispatch-start] [--create-goal] [--create-simple-goal] [--force-reclaim]" +
        " [--confirm-large-paid-subscription-start] [--confirm-readiness-risk] [--autonomy <policy>] [--autonomy-policy <policy>]",
        "Create a goal. --summary prints a compact receipt for standalone creation; it cannot accompany --simple, --run or --from-backlog. Before authoring criteria, assign evidence owners using docs/role-capability-matrix.md.");

    private static readonly CommandHelpEntry GoalIntakeStatus = new(
        GoalIntakeStatusUsage,
        "Poll a keyed goal-intake request without starting or retrying work.");

    private static readonly CommandHelpEntry OperatorIntentStatus = new(
        OperatorIntentStatusUsage,
        "Read an operator intent once, or wait silently for Applied, Rejected or the deadline. Accepts --wait=seconds.");

    private static readonly CommandHelpEntry GoalReplace = new(
        GoalReplaceUsage +
        " [--profile <name>]",
        "Atomically replace an eligible terminal goal while preserving source history.");

    private static readonly CommandHelpEntry GoalsSubscribe = new(
        GoalMonitoringSubscriptionCommand.GoalsSubscribeUsage,
        "Monitor goal lifecycle events. Example: goals subscribe --goal-prefix abc123 --event-kind conductor:dispatch --wait-terminal --once --timeout 5m");

    private static readonly CommandHelpEntry GoalsBoard = new(
        GoalBoardUsage,
        "Show the read-only operational goal board for takeover and loop supervision.");

    private static readonly CommandHelpEntry Goals = new(
        GoalsUsage,
        "List goals, optionally restricted to members of an epic. --json emits the mcg.goals agent envelope for the bare form and the --epic <ref> form. --no-epic lists only goals without an epic and cannot be combined with --epic. --active lists only non-terminal goals and can be combined with --json and --no-epic.");

    private static readonly CommandHelpEntry Tasks = new(
        CliArgumentParser.TaskQueryUsage(),
        "List tasks for a selected goal or the current or newest goal.");

    private static readonly CommandHelpEntry BriefExport = new(
        BriefExportUsage,
        "Export the current goal brief to a new file for reuse with revise.");

    private static readonly CommandHelpEntry PlannerEvidence = new(
        PlannerEvidenceUsage,
        "Print stored Planner evidence as re-emittable request lines.");

    private static readonly CommandHelpEntry AddTask = new(
        AddTaskUsage,
        "Enqueue a task insertion; poll the returned intent identity for application. Bare replay returns the same operation; a fresh --idempotency-key requests a distinct insertion.");

    private static readonly CommandHelpEntry TaskGraphRepair = new(
        CliTaskGraphRepairCommand.Usage,
        "Enqueue one atomic ordered plan. The conductor validates and applies it; expectedFinalRoleOrder is optional. Poll the intent id. Bare replay is stable across restart; use a fresh --idempotency-key for a distinct operation.");

    private static readonly CommandHelpEntry Retry = new(
        RetryUsage +
        " [--autonomy <policy>] [--autonomy-policy <policy>] [--idempotency-key <key>] [--operator-actor <actor>] [--actor-kind <human|agent>] [--driver-session <label>]",
        "Retry a task with operator feedback.");

    private static readonly CommandHelpEntry Note = new(
        NoteUsage,
        "Record a status-neutral task note.");

    private static readonly CommandHelpEntry Progress = new(
        ProgressUsage +
        " [--idempotency-key <key>] [--operator-actor <actor>] [--actor-kind <human|agent>] [--driver-session <label>]",
        "Record task progress.");

    private static readonly CommandHelpEntry VerifyManual = new(
        VerifyManualUsage +
        " [--idempotency-key <key>] [--operator-actor <actor>] [--actor-kind <human|agent>] [--driver-session <label>]",
        "Record manual verification evidence for a task.");

    private static readonly CommandHelpEntry Adjudicate = new(
        AdjudicateUsage +
        " [--idempotency-key <key>] [--operator-actor <actor>] [--driver-session <label>]",
        "Atomically close, reopen for a gate, or route a task with decision evidence. Evidence may be ref or id=hash.");

    private static readonly CommandHelpEntry RecordControlReceipt = CommandHelpEntry.WithoutFlagValidation(
        RecordControlReceiptCommand.Usage,
        "Record an operator control result and print its receipt id.",
        new HashSet<string>(["--goal", "--obligation", "--kind", "--command", "--exit-status", "--passed", "--failed", "--candidate-sha", "--trx", "--json", "--help", "-h"], StringComparer.OrdinalIgnoreCase));

    public const string IntegrationScopeUsage = "Usage: integration-scope <goal-prefix> <round-id> <full-original-sha> <full-main-sha> <approve|original-only|revoke> --text-file <reason-path> --idempotency-key <key> [--path <exact-file> ...] [--approval <intent-id>] [--wait[=<seconds>]] [--json]" +
        " [--operator-actor <actor>] [--actor-kind <human|agent>]";
    private static readonly CommandHelpEntry IntegrationScope = new(IntegrationScopeUsage,
        "Confirm exact integration scope for one open round; revoke names an approval intent id.");

    private static readonly CommandHelpEntry ApprovePolicyChange = new(
        ApprovePolicyChangeUsage +
        " [--operator-actor <actor>] [--actor-kind <human|agent>]",
        "Record a human candidate-bound approval for acceptance policy changes.");

    public const string CriterionEvidenceMapUsage = "Usage: criterion-evidence-map --goal <goal-prefix> --criterion <brief-number>[,<brief-number>...] [--version <criterion-version>] <acceptance|operator> <required-scope> <finding-stable-id> <candidate-sha> [--idempotency-key <key>] [--operator-actor <actor>] [--wait[=<seconds>]] [--json]" +
        " [--driver-session <label>]";
    public const string CriterionEvidenceRecordUsage = "Usage: criterion-evidence-record --goal <goal-prefix> <obligation-id> operator <candidate-sha> <receipt-id> <scope> <passed|failed> <detail> [--idempotency-key <key>] [--operator-actor <actor>] [--wait[=<seconds>]] [--json]" +
        " [--actor-kind <human|agent>] [--driver-session <label>] [--observation-json <json>]";
    public const string CriterionEvidenceSupersedeUsage = "Usage: criterion-evidence-supersede --goal <goal-prefix> <obligation-id> --reason-file <path> [--idempotency-key <key>] [--operator-actor <actor>] [--wait[=<seconds>]] [--json]" +
        " [--actor-kind <human|agent>] [--driver-session <label>]";
    public const string CriterionEvidenceRepairUsage = "Usage: criterion-evidence-repair --goal <goal-prefix> <malformed-obligation-id> --criterion <brief-number> [--version <criterion-version>] <acceptance|operator> <required-scope> <finding-stable-id> <candidate-sha> <reason> [--idempotency-key <key>] [--operator-actor <actor>] [--wait[=<seconds>]] [--json]" +
        " [--driver-session <label>]";

    public const string CriterionEvidenceRephaseUsage = "Usage: criterion-evidence-rephase --goal <goal-prefix> <obligation-id> <repositorystate|runtime> <condition> <target> <reason> [--idempotency-key <key>] [--operator-actor <actor>] [--json]";
    public const string CriterionEvidenceBindPublicationUsage = "Usage: criterion-evidence-bind-publication --goal <goal-prefix> <obligation-id> <reason> [--idempotency-key <key>] [--operator-actor <actor>] [--json]";

    private static readonly CommandHelpEntry CriterionEvidenceMap = new(
        CriterionEvidenceMapUsage,
        "Queue a candidate-bound criterion ownership mapping for the conductor.");

    private static readonly CommandHelpEntry CriterionEvidenceRecord = new(
        CriterionEvidenceRecordUsage,
        "Queue operator evidence for a mapped criterion. Acceptance evidence comes from the acceptance executor. For a post-landing duty add --observation-json with GoalId, ObligationId, PromotedMainRevision, Scope (Kind, Condition, Target), ActivationIdentity, ActivationEvidence, ActivatedAt, ObservedAt and ActivationAttested. Scope.Kind accepts Runtime (1) or RepositoryState (0), with names in any letter case. For Runtime activation, the recording actor (human or agent) attests verified activation with ActivationAttested=true. The observation records the actor kind and identity.");

    private static readonly CommandHelpEntry CriterionEvidenceRepair = new(
        CriterionEvidenceRepairUsage,
        "Queue an attributed repair that rebinds one malformed Unknown claim; the replacement remains pending until valid evidence arrives.");

    private static readonly CommandHelpEntry CriterionEvidenceSupersede = new(
        CriterionEvidenceSupersedeUsage,
        "Queue an attributed retirement of a pending Operator-owned post-landing duty on a completed or cleaned-up goal.");

    private static readonly CommandHelpEntry CriterionEvidenceRephase = new(
        CriterionEvidenceRephaseUsage + " [--wait[=<seconds>]] [--actor-kind <human|agent>] [--driver-session <label>]",
        "Queue an attributed decision to move one pending Operator obligation to PostLanding with an explicit observation scope.");

    private static readonly CommandHelpEntry CriterionEvidenceBindPublication = new(
        CriterionEvidenceBindPublicationUsage + " [--wait[=<seconds>]] [--actor-kind <human|agent>] [--driver-session <label>]",
        "Queue a request to bind one pending, receipt-free post-landing duty on a completed goal to its stored landing publication.");

    private static readonly CommandHelpEntry Recover = new(
        RecoverUsage +
        " [--autonomy <policy>] [--autonomy-policy <policy>]",
        "Recover stuck goal/task state with an operator note.");

    private static readonly CommandHelpEntry AcceptanceRetry = new(
        AcceptanceRetryUsage,
        "Re-run an environmentally failed acceptance gate without retrying worker tasks.");

    private static readonly CommandHelpEntry GoalAmend = new(
        GoalAmendUsage +
        " [--text-file <path>]",
        "Waive one acceptance criterion on an in-flight goal with durable audit provenance.");

    private static readonly CommandHelpEntry Revise = new(
        ReviseUsage +
        " [--text-file <path>]",
        "Replace an active goal's authoritative brief while retaining its version history.");

    public const string AskGoalUsage = "Usage: ask-goal [--goal <goal-prefix>] <question>";

    private static readonly CommandHelpEntry AskGoal = new(
        AskGoalUsage,
        "Request human input for the selected goal, or the current goal when --goal is omitted.");

    private static readonly CommandHelpEntry Answer = new(
        AnswerUsage,
        "Submit an answer to a human-input request.");

    private static readonly CommandHelpEntry Supersede = new(
        SupersedeUsage,
        "Replace a closed clarification answer while retaining its retracted audit history.");

    private static readonly CommandHelpEntry GateSatisfied = new(
        GateSatisfiedUsage,
        "Explicitly lift a structured operator gate with durable evidence.");

    private static readonly CommandHelpEntry Attention = new(
        AttentionUsage + " | attention fleet [--json] [--limit N]",
        $"Show, dismiss, or answer operator attention items. Both dismiss forms cover collaboration items and human-input requests. Use top-level `answer` when supplying --gate-deliverable evidence. --json on the bare and list forms emits the mcg.attention agent envelope; on show (no-goal or goal-scoped) it emits the mcg.attention-show agent envelope; --all history has no JSON form yet. For show, --limit <n> requires --all or --include-parked and keeps the newest n rows per history section (default {AttentionHistoryLimit.DefaultRows}). list --summary --json (either flag order) emits mcg.attention-summary with gateEvidence explicitly omitted. " +
        "Bare and list JSON omit completed-goal gate evidence and open post-landing follow-up waits and report their counts in payload.omitted when rows are omitted. Use attention show <goal> --json to read those rows.");

    // The combined help includes forms routed before text flag validation.
    private static readonly CommandHelpEntry AttentionText = new(AttentionTextUsage, Attention.Description);

    private static readonly CommandHelpEntry AttentionShow = new(
        AttentionShowUsage + " | " + AttentionTextActionSyntax, Attention.Description);

    private static readonly CommandHelpEntry AttentionAnswer = new(
        AttentionTextUsage + AttentionVerdictSyntax + AttentionGrantSyntax + AttentionMapSyntax + AttentionSupersedeSyntax + AttentionWaitSyntax + " [--json]", Attention.Description);

    private static readonly CommandHelpEntry FleetCapacity = new(
        CliFleetCapacityQueryCommand.Usage,
        "Report recorded task-worker occupancy and configured local limits across the fleet.");

    private static readonly CommandHelpEntry AbandonGoal = new(
        AbandonGoalUsage,
        "Abandon a goal after preview or confirmation.");

    private static readonly CommandHelpEntry CancelGoal = new(
        CancelGoalUsage,
        "Cancel a goal.");

    private static readonly CommandHelpEntry SupersedeGoal = new(
        SupersedeGoalUsage,
        "Supersede a goal.");

    private static readonly CommandHelpEntry ParkGoal = new(
        ParkGoalUsage,
        "Park a goal. Use unpark-goal to resume it later.");

    private static readonly CommandHelpEntry UnparkGoal = new(
        UnparkGoalUsage,
        "Resume a Parked goal.");

    private static readonly CommandHelpEntry Stop = new(
        StopUsage +
        " [--confirm-goal-stop] [--confirm-goal-park] [--confirm-goal-abandon]",
        "Route a goal stop disposition to cancel, park, abandon, or supersede.");

    private static readonly CommandHelpEntry SubscriptionDispatch = new(
        SubscriptionDispatchUsage +
        " [--confirm-dispatch-start] [--confirm-large-paid-subscription-start] [--autonomy <policy>] [--autonomy-policy <policy>] [--confirm-readiness-risk]",
        "Prepare a subscription-backed task dispatch.");

    private static readonly CommandHelpEntry RefreshDispatch = new(
        RefreshDispatchUsage +
        " [--autonomy <policy>] [--autonomy-policy <policy>]",
        "Reconcile one dispatch and print a compact decision surface; request durable task history explicitly.");

    private static readonly CommandHelpEntry Inquiry = new(
        InquiryUsage,
        "Ask a post-hoc question of a completed worker dispatch and write an advisory inquiry receipt.");

    private static readonly CommandHelpEntry Agent = new(
        AgentUsage,
        "Replace the primary worker agent for a role.");

    private static readonly CommandHelpEntry AgentAdd = new(
        AgentAddUsage,
        "Add or replace a same-role alternate worker agent by id.");

    private static readonly CommandHelpEntry Models = new(
        CliModelsCommand.Usage,
        "Show the model inventory, refresh provider listings, or manage probe declarations.");

    private static readonly CommandHelpEntry Workspace = new(
        WorkspaceUsage +
        " [--autonomy <policy>]",
        "Manage goal worktrees for create, merge, rebase, and remove operations.");

    private static readonly CommandHelpEntry WorkspaceCreate = new(
        WorkspaceCreateUsage +
        " [--autonomy <policy>]",
        "Create or reuse the worktree for a goal.");

    private static readonly CommandHelpEntry ReassignAgent = new(
        ReassignAgentUsage,
        "Persist an exact roster-agent or inventory-model assignment for a task.");

    private static readonly CommandHelpEntry BacklogList = new(
        BacklogListUsage,
        "List every backlog item with its status and linked goal id. --newest-first orders matches by creation time descending, then id ascending, before --limit. --json emits the mcg.backlog-list agent envelope. --no-epic lists only items without an epic before applying --limit.");

    private static readonly CommandHelpEntry BacklogTriage = new(
        BacklogTriageUsage,
        "Print compact backlog triage buckets for daemon curation.");

    private static readonly CommandHelpEntry BacklogPremiseCheck = new(
        BacklogPremiseCheckUsage,
        "Propose closes for stale backlog items with deterministic evidence and print an owner skim list. Writes nothing.");

    private static readonly CommandHelpEntry BacklogPremiseClose = new(
        BacklogPremiseCloseUsage,
        "Re-evaluate premise evidence and close only confirmed, named proposals.");

    private static readonly CommandHelpEntry BacklogAdd = new(
        BacklogAddUsage,
        "Add a backlog item. Prints advisory similarity pointers unless suppressed.");

    private static readonly CommandHelpEntry BacklogUpdate = new(
        BacklogUpdateUsage,
        "Update user-settable backlog item fields by id prefix.");

    private static readonly CommandHelpEntry BacklogShow = new(
        BacklogShowUsage,
        "Show a backlog item by id prefix. --json emits the mcg.backlog-item agent envelope. --summary omits body and history; with --json it emits mcg.backlog-item-summary version 1.");

    private static readonly CommandHelpEntry BacklogSimilar = new(
        BacklogSimilarUsage,
        "Rank related backlog items and completed goals using an invocation-local FTS5 index.");

    private static readonly CommandHelpEntry BacklogAnnotate = new(
        BacklogAnnotateUsage,
        "Append a timestamped note to a backlog item by id prefix.");

    private static readonly CommandHelpEntry BacklogClose = new(
        BacklogCloseUsage,
        "Close a backlog item by id prefix.");

    private static readonly CommandHelpEntry BacklogSupersede = new(
        BacklogSupersedeUsage,
        "Mark one backlog item as superseded by another existing item.");

    private static readonly CommandHelpEntry BacklogUnsupersede = new(
        BacklogUnsupersedeUsage,
        "Clear a backlog item's supersede metadata.");

    private static readonly CommandHelpEntry BacklogLink = new(
        BacklogLinkUsage,
        "Link duplicate, related, or suspected same-cause backlog items.");

    private static readonly CommandHelpEntry BacklogDepends = new(
        BacklogDependsUsage,
        "Add, remove, or clear directional backlog prerequisites.");

    private static readonly CommandHelpEntry BacklogReopen = new(
        BacklogReopenUsage,
        "Reopen a backlog item by id prefix.");

    private static readonly CommandHelpEntry BacklogView = new(
        BacklogViewUsage,
        "Render all backlog items as markdown.");

    private const string ExperimentOverlapHelp = "Overlap means an exact shared metric across metrics plus guardrail and intersecting active windows, from baseline end (or creation) to decided-at (or open-ended). Boundary touches and empty or inverted windows do not overlap. Overlap only warns and never refuses an add or changes an outcome.";

    private static readonly CommandHelpEntry ExperimentAdd = new(
        ExperimentAddUsage, "Register an experiment from a JSON spec; typed boolean policy flags can be applied through experiment-apply-flag. Prints overlap: warnings before the new id. " + ExperimentOverlapHelp);
    private static readonly CommandHelpEntry ExperimentShow = new(
        ExperimentShowUsage, "Show an experiment, a freshly computed reading, and its separate stored outcome; append overlaps: entries or overlaps: none. " + ExperimentOverlapHelp);
    private static readonly CommandHelpEntry ExperimentDecide = new(
        ExperimentDecideUsage, "Record evidence and action once on an open experiment.");
    private static readonly CommandHelpEntry ExperimentExtend = new(
        ExperimentExtendUsage, "Record a longer stop target and reason on an open experiment.");
    private static readonly CommandHelpEntry ExperimentAddPair = new(
        ExperimentAddPairUsage, "Append an undispatched matched goal pair to an open incremental goal-cohort experiment.");
    private static readonly CommandHelpEntry ExperimentTrainBacktest = new(ExperimentTrainBacktestUsage, "Read stored merge train receipts and compare drop policies.");
    private static readonly CommandHelpEntry ExperimentApplyFlag = new(
        ExperimentApplyFlagUsage, "Queue a workspace Mutate-tier intent to apply a boolean policy flag. The conductor captures its prior value; an eligible keep reading at the stop rule records confirmed and files a make-permanent backlog item.");

    private static readonly CommandHelpEntry EpicAdd = new(
        EpicAddUsage,
        "Add a portfolio epic.");

    private static readonly CommandHelpEntry EpicShow = new(
        EpicShowUsage +
        " [--json]",
        "Show an epic's description, members and progress rollup, followed by goal status, last update and title; in-flight goals come first.");

    private static readonly CommandHelpEntry EpicRename = new(
        EpicRenameUsage,
        "Rename a portfolio epic.");

    private static readonly CommandHelpEntry EpicDescribe = new(
        EpicDescribeUsage,
        "Replace an epic's description; blank text clears it. Use --program on or off to set program membership without changing the description.");

    private static readonly CommandHelpEntry EpicPlan = new(EpicPlanUsage +
        " [--json]",
        "Show purpose, bar, ordered plan with current status, decisions, next step and unplanned members.");
    private static readonly CommandHelpEntry EpicPlanAdd = new(EpicPlanAddUsage,
        "Add a backlog slice or a step; --at is a 1-based insertion position, omitted to append.");
    private static readonly CommandHelpEntry EpicPlanMove = new(EpicPlanMoveUsage,
        "Move the item at 1-based position n to position m.");
    private static readonly CommandHelpEntry EpicPlanRemove = new(EpicPlanRemoveUsage,
        "Remove only the plan item; keep its backlog item and epic membership.");
    private static readonly CommandHelpEntry EpicPlanDone = new(EpicPlanDoneUsage,
        "Mark a step done; slice status follows its backlog item and goal.");
    private static readonly CommandHelpEntry EpicDecide = new(EpicDecideUsage,
        "Append a decision dated with the current UTC time and optional attribution.");
    private static readonly CommandHelpEntry EpicBar = new(EpicBarUsage +
        " [--operator-actor <actor>] [--actor-kind <human|agent>]",
        "Set legacy bar text; changed text invalidates structured proof. An empty file clears it.");
    internal const string EpicOutcomeDefineUsage = "Usage: epic-outcome-define <epic> --text-file <definition.json> [--operator-actor <name>] [--actor-kind <human|agent>] [--idempotency-key <key>] [--wait[=<seconds>]] [--json]";
    private static readonly CommandHelpEntry EpicOutcomeDefine = new(
        EpicOutcomeDefineUsage,
        "Queue a versioned outcome definition; application requires Mutate authorization. See docs/epic-outcome-migration.md for the strict JSON contract.");
    internal const string EpicOutcomeRecordUsage = "Usage: epic-outcome-record <epic> --text-file <evidence.json> [--operator-actor <name>] [--actor-kind <human|agent>] [--idempotency-key <key>] [--wait[=<seconds>]] [--json]";
    private static readonly CommandHelpEntry EpicOutcomeRecord = new(
        EpicOutcomeRecordUsage,
        "Queue attributed evidence for an exact bar version and requirement; submission is pending until applied.");
    private static readonly CommandHelpEntry EpicOutcomeProposals = new(
        "Usage: epic-outcome-proposals [--json]", "Read one migration proposal per actual epic; retain unknown until an explicit owner decision.");

    private static readonly CommandHelpEntry EpicAssign = new(
        EpicAssignUsage,
        "Move a goal or backlog item to an epic. Moving a backlog item removes its slice from the source plan; --plan-at inserts it at a one-based position in the destination plan.");

    private static readonly CommandHelpEntry EpicAssignMany = new(
        EpicAssignManyUsage,
        "Assign goals and backlog items in one transaction; supply at least one id or an ids file.");

    private static readonly CommandHelpEntry EpicList = new(
        EpicListUsage +
        " [--json]",
        "List epics with every goal status bucket and open/done backlog counts; newest is the latest member-goal metadata update (UpdatedAt). Use --since with positive Nh or Nd durations (24h, 7d) or an absolute timestamp to show window counts. window-landed uses the original successful promotion time inclusively; unknown landing dates are excluded from dated windows.");

    private static readonly CommandHelpEntry EpicMembers = new(
        EpicMembersUsage,
        "List an epic's goal and backlog item members.");

    private static readonly CommandHelpEntry EpicSuggest = new(
        EpicSuggestUsage,
        "Refresh or list advisory relatedness cluster suggestions.");

    private static readonly CommandHelpEntry ProjectAdd = new(
        ProjectAddUsage,
        "Add a portfolio project.");

    private static readonly CommandHelpEntry ProjectAssign = new(
        ProjectAssignUsage,
        "Assign an epic to one project.");

    private static readonly CommandHelpEntry Portfolio = new(
        PortfolioUsage,
        "Render the project to epic to goal portfolio hierarchy.");

    private static readonly CommandHelpEntry DogfoodLog = new(
        DogfoodLogUsage,
        "Read or add dogfood goal-boundary entries in the SQLite dogfood log store.");

    private static readonly CommandHelpEntry OperatorCommands = new(
        OperatorCommandsUsage,
        "List approved repo-bounded command prefixes for the normal operator loop.",
        [
            "Observe: .\\scripts\\Invoke-RepoScript.ps1 scripts\\Get-OrchestratorSnapshot.ps1 -GoalPrefix <goal>",
            "Wait: .\\scripts\\Invoke-RepoScript.ps1 scripts\\Wait-RepoInterval.ps1 -Seconds <n>",
            "Wait dispatch: .\\scripts\\Invoke-RepoScript.ps1 scripts\\Wait-ForDispatch.ps1 -ExitFile <path>",
            "Git/diff: .\\scripts\\Invoke-RepoScript.ps1 scripts\\Invoke-Git.ps1 status --short",
            "Backlog/orchestrator: .\\mcg-orchestrator.cmd backlog-list --limit <n>",
            "Candidate runtime: .\\scripts\\Invoke-RepoScript.ps1 scripts\\Invoke-OrchestratorCommand.ps1 -AppDll <app-dll> <command>",
            "Process inspect: .\\scripts\\Invoke-RepoScript.ps1 scripts\\Get-RepoProcessInfo.ps1 -Id <pid>",
            "Exact stop: .\\scripts\\Invoke-RepoScript.ps1 scripts\\Stop-RepoProcess.ps1 -Id <pid>",
            "SQLite: .\\scripts\\Invoke-RepoScript.ps1 scripts\\Invoke-OrchestratorSqliteTool.ps1 <args>",
            "Logs: .\\scripts\\Invoke-RepoScript.ps1 scripts\\Show-OrchestratorLogArtifacts.ps1 -GoalPrefix <goal> [-TaskPrefix <task>] [-TailLines <n>]",
            "Acceptance: .\\mcg-orchestrator.cmd acceptance <goal>"
        ]);

    private static readonly CommandHelpEntry GateStatus = new(
        GateStatusUsage,
        "List acceptance gate heartbeat status for stable build slots. --json prints the versioned mcg.gate-status envelope.");

    private static readonly CommandHelpEntry AcceptanceEngine = new(
        AcceptanceEngineUsage,
        "Show or explicitly clear the post-landing canary circuit breaker.");

    private static readonly CommandHelpEntry RunEventsMaintenance = new(
        RunEventsMaintenanceUsage,
        "Prune high-churn run-events.db conductor tick rows and optionally reclaim free pages when idle.");

    private static readonly CommandHelpEntry SelectedExecutionBackstopPrune = new(
        SelectedExecutionBackstopPruneUsage,
        "Preview pruning older selected-execution backstop snapshots and their legacy landing markers. "
        + "--confirm-prune applies the plan and reports deleted payload bytes. Database compaction is a separate operation.");

    private static readonly CommandHelpEntry StateDatabaseMaintenance = new(
        StateDatabaseMaintenanceUsage,
        "Plan/execute bounded reclamation, create a validated conversion copy, or explicitly replace state.db during an off-peak exclusive-maintenance window.");

    private static readonly CommandHelpEntry RunEvent = new(
        RunEventUsage,
        "Show one stored run event by sequence, including goal-less event receipt text.");

    private static readonly CommandHelpEntry FlakeCensus = new(
        FlakeCensusUsage,
        "Summarize recurring test failures from the retained acceptance failing-test index.");

    private static readonly CommandHelpEntry OwnerConsole = new(
        OwnerConsoleInputTraceOptions.Usage,
        "Open the owner console; --plain uses line mode (also selected for redirected input or output). --input-trace writes bounded input/draw diagnostics to a new JSON file after exit (interactive mode only).");

    private static readonly CommandHelpEntry OwnerDigest = new(
        OwnerDigestUsage,
        "Report interventions, landings, escapes, tail time and mechanical hours.");

    private static readonly CommandHelpEntry FailureClusters = new(
        FailureClustersUsage,
        "Rank recurring failure families by paid rounds, knock-on rounds, operator touches and gate minutes; default window is 14 days.");

    private static readonly CommandHelpEntry StorageHealth = new(
        StorageHealthUsage,
        "Report artifact storage sizes, retention policies, advisory budgets and unregistered entries without writes.");

    private static readonly CommandHelpEntry GateStats = new(
        GateStatsUsage,
        "Read gate timings (default last=10, top=20), test flakes (default last=20, top=20), and failures (default last=20). Drill into one failure with --attempt. Lane timings use recorded observations; classes use TRX lane slugs. Lane prediction compares recorded Balanced wall predictions with first-run receipts. P90 is nearest rank; ISO times require Z or an offset. Trend groups routine gates (solo and grouped train or cohort) and main full verification by build adoption, with an optional trailing routine-gate window.");

    private static readonly CommandHelpEntry BuildAttribution = new(
        BuildAttributionUsage,
        "Report build-slot consumer shares and duplicate compiles per tree; default window is 24 hours.");
    private static readonly CommandHelpEntry IntentCoverage = new(
        IntentCoverageUsage,
        "Score recorded human intents against typed Steward and Author coverage; default window is 7 days.");

    private static readonly CommandHelpEntry RemoteExecutors = new(
        RemoteExecutorsUsage, "Read recent remote executor outcomes and advisory probes.");
    private static readonly CommandHelpEntry ProviderConnections = new(
        CliProviderConnectionsCommand.Usage,
        "List prior provider observations, or run one bounded host status check without login or model requests.");
    private static readonly CommandHelpEntry RemoteLaneSelfTest = new(
        RemoteLaneSelfTestUsage, "Operator-only self-test that pushes to the executor and runs one real SSH lane job.");
    private static readonly CommandHelpEntry ExecutorScreen = new(
        ExecutorScreenUsage, "Screen a candidate on an idle executor. Use --wait to retry when a slot is busy. --whole-gate requires --executor and selects passed local gates. Use --goal for a specific goal and --max-lanes to cap lane submissions.");
    private static readonly CommandHelpEntry ImpactReplay = new(
        ImpactReplayUsage + "\n" + ImpactReplayStatusUsage, "Replay historical gate lane impact without changing orchestrator state. Repeated --floor replaces the default floor. Use --attempts-file to select listed attempt ids. It cannot be combined with --since or --limit.");
    private static readonly CommandHelpEntry ExperimentReplay = new(
        CliExperimentReplayCommand.Usage, "Operator-only fixed-sample paired replay of recorded Developer rounds.");
    internal const string CancelDispatchUsage = "Usage: cancel-dispatch [options] [--wait[=<seconds>]] [--json]";
    public const string GateCancelUsage = "Usage: gate-cancel <goal-prefix> --text-file <path> [--attempt <attempt-id>] [--idempotency-key <key>] [--operator-actor <actor>] [--actor-kind <human|agent>] [--wait[=<seconds>]] [--json]";
    public const string MainFixUsage = "Usage: main-fix <commit> --text-file <path> [--idempotency-key <key>] [--operator-actor <actor>] [--actor-kind <human|agent>] [--wait[=<seconds>]] [--json]";
    public const string ResolveAttributionUsage = "Usage: resolve-attribution <goal-prefix> <inherited|introduced|retired> --text-file <path> --evidence <ref> [--evidence <ref>...] [--idempotency-key <key>] [--operator-actor <actor>] [--actor-kind <human|agent>] [--wait[=<seconds>]] [--json]";
    private static readonly CommandHelpEntry ResolveAttribution = new(
        ResolveAttributionUsage, "Queue an evidence-backed resolution for the current pair's unresolved attribution. If none exists, retired targets the oldest escalated-link finding.");
    public const string ObligationRebindUsage = "Usage: obligation-rebind <goal-prefix> <OldClass> <NewClass> --text-file <path> [--idempotency-key <key>] [--operator-actor <actor>] [--actor-kind <human|agent>] [--wait[=<seconds>]] [--json]\n" +
        "       obligation-rebind <goal-prefix> --selector \"<old selector>\" --to \"<new selector>\" --text-file <path> [--idempotency-key <key>] [--operator-actor <actor>] [--actor-kind <human|agent>] [--wait[=<seconds>]] [--json]\n" +
        "       obligation-rebind <goal-prefix> --selector \"<old selector>\" --drop --text-file <path> [--idempotency-key <key>] [--operator-actor <actor>] [--actor-kind <human|agent>] [--wait[=<seconds>]] [--json]";
    private static readonly CommandHelpEntry ObligationRebind = new(
        ObligationRebindUsage, "Queue an operator class rebind for a pending gate test obligation at the current brief on the next tick.");
    public const string MultiRepositoryLandingRepairUsage = "Usage: repair-multi-repository-landing <goal-prefix> [--idempotency-key <key>] [--operator-actor <actor>] [--actor-kind <human|agent>] [--wait[=<seconds>]] [--json]";
    private static readonly CommandHelpEntry MultiRepositoryLandingRepair = new(
        MultiRepositoryLandingRepairUsage, "Queue repair of a compensated tuple landing on the next conductor tick; re-gating is required.");
    private static readonly CommandHelpEntry GateCancel = new(
        GateCancelUsage, "Queue a typed request that stops the goal's live gate attempt without a verdict on the next tick.");
    private static readonly CommandHelpEntry MainFix = new(
        MainFixUsage, "Queue a fast-forward of the workspace integration branch to a commit for a conductor tick when no gate attempt reserves capacity.");
    private static readonly CommandHelpEntry ExecutorSetSlots = new(
        ExecutorSetSlotsUsage, "Queue an audited host executor slot change for the next tick.");
    private static readonly CommandHelpEntry ExecutorSetEnabled = new(
        ExecutorSetEnabledUsage, "Queue an audited executor admission change for future configuration snapshots.");
    private static readonly CommandHelpEntry FocusedEvidenceSet = new(
        FocusedEvidenceSetUsage, "Queue an audited focused-evidence setting change for the next tick.");

    public const string BoardSimulateUsage = "Usage: board-simulate [--day <yyyy-MM-dd>] [--width <1-4>] [--train-size <0|3|4>] [--cohorts on|off] [--drop newest|lowest-pass-rate] [--seed <n>] [--json]";

    private static readonly CommandHelpEntry BoardSimulate = new(
        BoardSimulateUsage,
        "Replay a recorded UTC day of gate scheduling offline and compare landings.");

    private static readonly CommandHelpEntry RoundValue = new(
        RoundValueUsage,
        "Report productive, expected overhead and wasted rounds by terminal goal cohort; default window is 7 days.");

    private static readonly CommandHelpEntry Lesson = new(
        LessonUsage,
        "Queue an evidence-backed lesson record or retirement for the conductor tick.");

    private static readonly CommandHelpEntry Escape = new(
        EscapeUsage,
        "Queue an evidence-backed post-landing escape record for the conductor tick.");

    private static readonly CommandHelpEntry Lessons = new(
        LessonsUsage,
        "List active or retired operator lessons without running a conductor.");

    private static readonly CommandHelpEntry StandingRuling = new(
        StandingRulingUsage,
        "Record, supersede, retire or seed workspace standing rulings.");

    private static readonly CommandHelpEntry StandingRulings = new(
        StandingRulingsUsage,
        "List active standing rulings. Use --all to include superseded and retired rulings. " +
        "Use --activity to report clarification, application, and correction counts.");

    private static readonly CommandHelpEntry Directive = new(
        DirectiveUsage,
        "Queue an owner directive record, retirement or handoff as a workspace intent.");

    private static readonly CommandHelpEntry Directives = new(
        DirectivesUsage,
        "List non-retired owner directives, including expired entries.");

    private static readonly CommandHelpEntry ContextUsage = new(
        ContextUsageUsage,
        "Report worker context usage by role and model, or retry usage by role, cause and finding class.");

    private static readonly CommandHelpEntry ClaudeUsageBackfill = new(
        ClaudeUsageBackfillUsage,
        "Report historical Claude transcript usage fills; --apply queues a workspace intent for the conductor tick.");

    private static readonly CommandHelpEntry DriverUsage = new(
        DriverUsageUsage,
        "Associate local driving sessions, collect source-backed token records, and report direct driver usage by interval.");

    private static readonly CommandHelpEntry PromotionFactsBackfill = new(
        PromotionFactsBackfillUsage,
        "Plan original promotion facts from landing events; --apply records unambiguous reconstructed facts.");

    private static readonly CommandHelpEntry AuthorDraft = new(
        AuthorDraftUsage,
        "Draft and check a goal brief from a backlog item without filing a goal.");
    private static readonly CommandHelpEntry HostExclusions = new(
        HostExclusionsUsage,
        "Report required Windows Defender exclusions; add missing roots only with --apply while elevated.");

    private static readonly CommandHelpEntry UserPathSweep = new(
        UserPathSweepUsage,
        "Report stale sandbox entries in the user PATH. Use --apply to back up the original value and remove those entries from the current user's registry PATH.");

    private static readonly CommandHelpEntry PushAdopted = new(
        CliPushAdoptedCommand.Usage,
        "Publish one adopted commit after a leak scan, fast-forward only; holds raise operator attention.");

    private static readonly CommandHelpEntry Conductor = new(
        ConductorUsage,
        "Start, report or stop the conductor, set up versioned stores, or apply pending goal or workspace operator intents while no conductor runs. Plain stop detaches immediately. Drain waits for admitted work and detaches on timeout (default 1800 seconds). status --json prints the versioned mcg.conductor-status envelope.");

    private static readonly CommandHelpEntry ConductorText = new(
        "Usage: " + ConductorStartSyntax + " | conductor status | " + ConductorOperationsSyntax, Conductor.Description);

    private const string LifecycleGoalUsageArguments =
        "<objective> --confirm-batch-start [--confirm-large-paid-subscription-start] [--confirm-readiness-risk]" +
        " [--backlog-item <id-prefix> --backlog-coverage <full|slice>] [--epic <id-or-title>] [--autonomy <policy>] [--autonomy-policy <policy>]";

    private static readonly IReadOnlyDictionary<string, string> GenericCommandUsages =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["project"] = "Usage: project [options] [--root <path>]",
            ["branch-report"] = CliBranchReportCommand.Usage,
            ["push-adopted"] = "Usage: push-adopted [options] [--remote <name>] [--branch <name>]",
            ["status"] = "Usage: status [options] [--tasks-only]",
            ["trial-compare"] = "Usage: trial-compare [options] [--spec <path>] [--receipts <directory>] [--timeout-seconds <seconds>] [--format text|json]",
            ["hermes-acp-trial"] =
                "Usage: hermes-acp-trial [options] [--confirm-live-hermes-start] [--prompt <path>] [--prompt-sha256 <sha256>]" +
                " [--workspace <path>] [--sandbox <path>] [--provider <provider>] [--model <model>] [--role <role>] [--receipt <path>]",
            ["hermes-acp-verify-identity"] =
                "Usage: hermes-acp-verify-identity [options] [--executable <path>] [--working-directory <path>]" +
                " [--hermes-home <path>] [--receipt <path>]",
            ["provider-smoke"] = "Usage: provider-smoke [options] [--confirm-all] [--confirm-paid-smoke]",
            ["monitor-goal"] =
                "Usage: monitor-goal [options] [--event-kind <kind,...>] [--format <sse|ndjson|human>] [--from-cursor <cursor>]" +
                " [--goal-prefix <prefix>] [--once] [--since <event-id>] [--task <task-id>] [--timeout <duration>]" +
                " [--wait-terminal]",
            ["why"] = "Usage: why [<goal-prefix>] [--json]",
            ["goal-events"] = "Usage: goal-events [options] [--follow]",
            ["goal-timing"] = "Usage: goal-timing [options] [--all]",
            ["dispatch-value"] = "Usage: dispatch-value [options] [--since <timestamp>]",
            ["durations"] = "Usage: durations [options] [--by-model] [--since <timestamp>]",
            ["loop-health"] = "Usage: loop-health [options] [--last <n>]",
            ["repo-process-info"] =
                "Usage: repo-process-info [options] [--command-contains <text>] [--conduct-loop] [--dispatch-host] [--id <pid>]" +
                " [--include-children] [--locks] [--name <name>] [--newest <n>] [--parent-id <pid>]",
            ["repo-process-stop"] = "Usage: repo-process-stop [options] [--command-contains <text>] [--force] [--id <pid>]",
            ["console-ownership"] = "Usage: console-ownership [options] [--harness-pid <pid>] [--snapshot <path>] [--receipts <directory>] [--json]",
            ["worker-build-request"] = "Usage: worker-build-request [options] [--configuration <name>] [--request-key <key>] [--busy-timeout-seconds <n>]",
            ["submit-worker-result"] = "Usage: submit-worker-result [options] [--worktree <path>] [--task <task-id>] [--path <path>] [--input <path>]",
            ["failure-triage"] = "Usage: failure-triage [options] [--autonomy <policy>] [--autonomy-policy <policy>] [--policy <policy>]",
            ["build-lease-cleanup"] = "Usage: build-lease-cleanup [options] [--confirm-build-lease-cleanup]",
            ["acceptance-queue"] = "Usage: acceptance-queue [options] [--apply] [--autonomy <policy>] [--autonomy-policy <policy>] [--confirm-acceptance-queue]",
            ["drain-goals"] =
                "Usage: drain-goals [options] [--apply] [--autonomy <policy>] [--autonomy-policy <policy>]" +
                " [--confirm-batch-start] [--confirm-goal-drain] [--confirm-large-paid-subscription-start]" +
                " [--confirm-readiness-risk]",
            ["operator-inbox"] = "Usage: operator-inbox [options] [--show-acknowledged]",
            ["operator-inbox-ack"] = "Usage: operator-inbox-ack [options] [--goal <goal-prefix>]",
            ["next"] = "Usage: next [options] [--autonomy <policy>] [--autonomy-policy <policy>] [--full]",
            ["advance-subscription"] =
                "Usage: advance-subscription [options] [--autonomy <policy>] [--autonomy-policy <policy>]" +
                " [--confirm-large-paid-subscription-start] [--confirm-subscription-advance]",
            ["lifecycle-simple-goal"] = "Usage: lifecycle-simple-goal " + LifecycleGoalUsageArguments,
            ["lifecycle-goal"] = "Usage: lifecycle-goal " + LifecycleGoalUsageArguments,
            ["goal-depends"] = "Usage: goal-depends [options] [--clear] [--on <goal-prefix>] [--remove <goal-prefix>]",
            ["goal-plan"] = "Usage: goal-plan [options] [--backlog-coverage <full|slice>] [--create-goals] [--create-simple-goals] [--epic <id-or-title>]",
            ["plan"] =
                "Usage: plan [options] [--backlog-item <id-prefix>] [--brief-file <path>] [--confirm-plan]" +
                " [--epic <id-or-title>] [--slice-batch] [--text-file <path>]",
            ["ideate"] = "Usage: ideate [options] [--append-backlog]",
            ["intent-template"] = "Usage: intent-template [options] [--backlog-item <id-prefix>] [--create-goal] [--create-simple-goal] [--epic <id-or-title>]",
            ["goal-mark-landed"] = "Usage: goal-mark-landed [options] [--confirm-goal-mark-landed] [--force]",
            ["acceptance-repair"] = "Usage: acceptance-repair [options] [--confirm-acceptance-repair]",
            ["rollback-goal"] = "Usage: rollback-goal [options] [--confirm-goal-rollback] [--text-file <path>]",
            ["goal-changes"] = "Usage: goal-changes [options] [--all] [--committed] [--flat] [--json] [--role <role>] [--task <task-id>] [--working]",
            ["goals-prune"] = "Usage: goals-prune [options] [--confirm-prune]",
            ["model-function-add"] = "Usage: model-function-add [options] [--subscription <worker-profile>] [--subscription-model <alias>] [--subscription-reasoning <effort>]",
            ["task"] = "Usage: task [options] [--goal <goal-prefix>]",
            ["finding"] = $"Usage: {CliFindingQueryCommand.Usage}",
            ["verification-plan"] = "Usage: verification-plan [options] [--goal <goal-prefix>]",
            ["brief"] = "Usage: brief [options] [--goal <goal-prefix>]",
            ["task-timeline"] = "Usage: task-timeline [options] [--goal <goal-prefix>]",
            ["verifications"] = "Usage: verifications [options] [--goal <goal-prefix>]",
            ["run"] =
                "Usage: run [options] [--autonomy <policy>] [--autonomy-policy <policy>] [--confirm-large-paid-api-prompt]" +
                " [--confirm-paid-api-run] [--goal <goal-prefix>]",
            ["api-run"] =
                "Usage: api-run [options] [--autonomy <policy>] [--autonomy-policy <policy>] [--confirm-large-paid-api-prompt]" +
                " [--confirm-paid-api-run] [--goal <goal-prefix>]",
            ["re-delegate"] = "Usage: re-delegate [options] [--autonomy <policy>] [--autonomy-policy <policy>] [--goal <goal-prefix>]",
            ["redelegate"] = "Usage: redelegate [options] [--autonomy <policy>] [--autonomy-policy <policy>] [--goal <goal-prefix>]",
            ["profile-dispatch"] =
                "Usage: profile-dispatch [options] [--autonomy <policy>] [--autonomy-policy <policy>]" +
                " [--confirm-large-paid-subscription-start] [--confirm-dispatch-start] [--goal <goal-prefix>]",
            ["profile-dispatch-ready"] = "Usage: profile-dispatch-ready [options] [--goal <goal-prefix>]",
            ["subscription-dispatch-ready"] = "Usage: subscription-dispatch-ready [options] [--goal <goal-prefix>]",
            ["cross-goal-start-plan"] = "Usage: cross-goal-start-plan [options] [--confirm-large-paid-subscription-start]",
            ["start-subscription-ready-goals"] =
                "Usage: start-subscription-ready-goals [options] [--autonomy <policy>] [--autonomy-policy <policy>]" +
                " [--confirm-batch-start] [--confirm-large-paid-subscription-start] [--confirm-readiness-risk]",
            ["start-subscription-ready"] =
                "Usage: start-subscription-ready [options] [--autonomy <policy>] [--autonomy-policy <policy>]" +
                " [--confirm-batch-start] [--confirm-large-paid-subscription-start] [--confirm-readiness-risk]" +
                " [--goal <goal-prefix>]",
            ["execute-dispatch"] =
                "Usage: execute-dispatch [options] [--autonomy <policy>] [--autonomy-policy <policy>]" +
                " [--confirm-large-paid-subscription-start] [--confirm-dispatch-start] [--goal <goal-prefix>]",
            ["start-dispatch"] =
                "Usage: start-dispatch [options] [--autonomy <policy>] [--autonomy-policy <policy>]" +
                " [--confirm-large-paid-subscription-start] [--confirm-dispatch-start] [--goal <goal-prefix>]",
            ["start-dispatches"] =
                "Usage: start-dispatches [options] [--autonomy <policy>] [--autonomy-policy <policy>] [--confirm-batch-start]" +
                " [--confirm-large-paid-subscription-start] [--confirm-readiness-risk] [--goal <goal-prefix>]",
            ["refresh-dispatches"] = "Usage: refresh-dispatches [options] [--autonomy <policy>] [--autonomy-policy <policy>] [--goal <goal-prefix>]",
            ["logs"] = "Usage: logs [options] [--goal <goal-prefix>]",
            ["cancel-dispatch"] = CancelDispatchUsage +
                " [--goal <goal-prefix>] [--completion-build-operation <operation-id>] [--idempotency-key <key>] [--operator-actor <actor>] [--actor-kind <human|agent>] [--driver-session <label>]",
            ["goal-priority"] = CliGoalPriorityCommand.Usage,
            ["goal-branch-commit"] = CliGoalBranchCommitCommand.Usage +
                " [--operator-actor <actor>] [--actor-kind <human|agent>]",
            ["provider-reset"] = CliProviderResetCommand.Usage,
            ["goal-isolation"] = CliGoalIsolationCommand.Usage,
            ["accept"] = "Usage: accept [options] [--autonomy <policy>] [--autonomy-policy <policy>] [--keep-workspace] [--no-record] [--skip-verify]",
        };

    private static readonly IReadOnlySet<string> InlineValueFlags =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "--text", "--request-key", "--brief-file", "--text-file", "--ids-file", "--pipeline",
            "--backlog-item", "--backlog-coverage", "--ideation", "--researcher", "--planner",
            "--developer", "--tester", "--reviewer", "--wait", "--epic", "--since", "--backlog", "--step-file", "--at", "--by",
            "--home-build-blocked-commit", "--override-draft-checks", "--bundled-reason", "--model", "--profile", "--effort",
            "--candidate-arg", "--grant-file", "--grant-purpose", "--map-criterion", "--map-owner", "--verdict", "--reason", "--reason-file"
        };

    public static bool TryPrintStartupHelp(IReadOnlyList<string> args)
    {
        if (args.Count == 1 && IsHelpFlag(args[0]))
        {
            PrintRootHelp();
            return true;
        }

        if (TryPrintHelpCommand(args))
        {
            return true;
        }

        if (!TryResolveEntry(args, out var entry) || !HasHelpFlag(args))
        {
            return false;
        }

        Print(entry);
        return true;
    }

    private static void PrintRootHelp()
    {
        Console.WriteLine("Usage: touchproof <command> [options]");
        Console.WriteLine("mcg-orchestrator.cmd still works as an alias.");
        Console.WriteLine();
        Console.WriteLine("Commands:");
        Console.WriteLine("  goal              Create a goal.");
        Console.WriteLine("  author-draft      Draft a checked goal brief from a backlog item.");
        Console.WriteLine("  goal-intake-status Poll keyed goal creation status.");
        Console.WriteLine("  goal-replace      Replace an eligible terminal source-linked goal.");
        Console.WriteLine("  goals             List goals [--epic <id-or-title>].");
        Console.WriteLine("  why               Explain a goal's recorded blockers and cohort position.");
        Console.WriteLine("  tasks             List tasks for a goal.");
        Console.WriteLine("  brief-export      Export the current goal brief to a new file.");
        Console.WriteLine("  planner-evidence  Print stored Planner evidence request lines.");
        Console.WriteLine("  status            Show goal or orchestrator status.");
        Console.WriteLine("  standing-ruling   Record, supersede, retire or seed standing rulings.");
        Console.WriteLine("  standing-rulings  List workspace standing rulings or report --activity.");
        Console.WriteLine("  impact-replay     Measure historical lane savings and missed failures.");
        Console.WriteLine($"  {CliShadowStartCommand.Name,-17}{CliShadowStartCommandHelp.Description}");
        Console.WriteLine("  experiment-replay Import recorded rounds; register, execute and report the paired pilot.");
        Console.WriteLine("  attention         List, answer, or dismiss attention items and human-input requests.");
        Console.WriteLine("  backlog-list      List backlog items.");
        Console.WriteLine("  backlog-add       Add a backlog item.");
        Console.WriteLine("  backlog-similar   Rank related backlog items and completed goals.");
        Console.WriteLine("  epic-plan         Show an epic's structured plan and computed next step.");
        Console.WriteLine("  epic-plan-add     Add a backlog slice or step to an epic plan.");
        Console.WriteLine("  epic-plan-move    Reorder plan items by numbered position.");
        Console.WriteLine("  epic-plan-remove  Remove a plan item, retaining membership.");
        Console.WriteLine("  epic-plan-done    Mark a step done.");
        Console.WriteLine("  epic-decide       Record a dated owner decision.");
        Console.WriteLine("  epic-bar          Set or clear the epic's completion bar.");
        Console.WriteLine("  retry             Retry a task with operator feedback.");
        Console.WriteLine("  recover           Recover a goal with an operator note.");
        Console.WriteLine("  record-control-receipt  Record an operator control result.");
        Console.WriteLine("  repair-multi-repository-landing");
        Console.WriteLine("                    Repair a compensated tuple landing.");
        Console.WriteLine("  conduct           Drive one goal or the autonomous loop.");
        Console.WriteLine("  conductor         Start, report or stop the conductor.");
        Console.WriteLine("  host-exclusions   Report or explicitly apply host scan exclusions.");
        Console.WriteLine("  user-path-sweep   Report stale sandbox entries in the Windows user PATH.");
        Console.WriteLine("  push-adopted      Scan and publish an exact adopted commit, fast-forward only.");
        Console.WriteLine("  help <command>    Show command-specific help.");
    }

    internal static bool IsCommandSpecificHelp(IReadOnlyList<string> args)
    {
        return TryResolveHelpCommand(args, out _, out _) || (HasHelpFlag(args) && TryResolveEntry(args, out _));
    }

    internal static string GetUsage(IReadOnlyList<string> args) =>
        TryResolveEntry(args, out var entry)
            ? entry.Usage
            : throw new InvalidOperationException($"No usage entry for '{args[0]}'.");

    internal static bool? ParseEpicProgram(IReadOnlyList<string> parts, bool rename)
    {
        if (rename || !parts[2].Equals("--program", StringComparison.OrdinalIgnoreCase))
            return null;
        if (parts.Count != 4)
            throw new ArgumentException(EpicDescribeUsage);
        return parts[3].ToLowerInvariant() switch
        {
            "on" => true,
            "off" => false,
            _ => throw new ArgumentException(EpicDescribeUsage)
        };
    }

    internal static int? ParseEpicAssignPlanAt(IReadOnlyList<string> args)
    {
        if (args.Count < 3 || args.Count > 5
            || (args.Count > 3 && !args[3].Equals("--plan-at", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException(EpicAssignUsage);

        if (args.Count == 3)
            return null;

        if (args.Count != 5 || !int.TryParse(args[4], System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var position))
            throw new ArgumentException("--plan-at requires one integer position.");

        return position;
    }

    internal static (string EpicReference, List<string> MemberIds, string? IdsFile, bool DryRun) ParseEpicAssignMany(
        IReadOnlyList<string> args)
    {
        var positional = new List<string>();
        string? idsFile = null;
        var dryRun = false;
        for (var index = 1; index < args.Count; index++)
        {
            var part = args[index];
            if (part.Equals("--dry-run", StringComparison.OrdinalIgnoreCase))
                dryRun = true;
            else if (part.Equals("--ids-file", StringComparison.OrdinalIgnoreCase)
                || part.StartsWith("--ids-file=", StringComparison.OrdinalIgnoreCase))
            {
                if (idsFile is not null)
                    throw new ArgumentException("--ids-file may be supplied only once.");
                idsFile = part.Contains('=') ? part[(part.IndexOf('=') + 1)..]
                    : ++index < args.Count ? args[index] : null;
                if (string.IsNullOrWhiteSpace(idsFile) || idsFile.StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException("--ids-file requires a path.");
            }
            else
                positional.Add(part);
        }
        if (positional.Count == 0)
            throw new ArgumentException(EpicAssignManyUsage);
        return (positional[0], positional.Skip(1).ToList(), idsFile, dryRun);
    }

    internal static void ThrowIfInvalidFlags(IReadOnlyList<string> args)
    {
        if (CliFleetCapacityQueryCommand.IsCommand(args))
        {
            if (!IsCommandSpecificHelp(args)) _ = CliFleetCapacityQueryCommand.Parse(args);
            return;
        }
        if (CliFleetAttentionQueryCommand.IsCommand(args))
        {
            if (!IsCommandSpecificHelp(args)) _ = CliFleetAttentionQueryCommand.Parse(args);
            return;
        }
        if (RecordControlReceiptCommand.IsCommand(args))
        {
            if (!IsCommandSpecificHelp(args)) _ = RecordControlReceiptCommand.Parse(args);
            return;
        }
        if (args.Count > 0 && args[0].Equals("goal", StringComparison.OrdinalIgnoreCase) &&
            GoalCreationSummaryView.IsRequested(args) &&
            args.Skip(1).Any(arg => arg.Equals("--simple", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("--run", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("--from-backlog", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("--summary is supported only for standalone goal creation; it cannot be combined with --simple, --run or --from-backlog.");

        if (CliGateStatusJsonQueryCommand.IsGateStatusJsonCommand(args) ||
            CliStatusJsonQueryCommand.IsStatusJsonCommand(args) ||
            CliConductorStatusJsonQueryCommand.IsConductorStatusJsonCommand(args) ||
            CliAttentionShowJsonQueryCommand.IsAttentionShowJsonCommand(args) ||
            CliAttentionJsonQueryCommand.IsAttentionJsonCommand(args))
            return;

        if (!TryResolveEntry(args, out var entry))
        {
            return;
        }

        if (!entry.ValidateFlags)
        {
            return;
        }

        var flagEntry = entry;
        var attentionShow = false;
        if (args[0].Equals("attention", StringComparison.OrdinalIgnoreCase))
        {
            var form = args.Count > 1 ? args[1] : string.Empty;
            attentionShow = form.Equals("show", StringComparison.OrdinalIgnoreCase);
            flagEntry = attentionShow ? AttentionShow
                : form.Equals("answer", StringComparison.OrdinalIgnoreCase) ? AttentionAnswer : AttentionText;
        }
        else if (args[0].Equals("conductor", StringComparison.OrdinalIgnoreCase))
        {
            flagEntry = ConductorText;
        }

        ThrowIfInvalidFlags(args, flagEntry, entry.Usage);

        if (attentionShow)
        {
            _ = AttentionReadGoalSelection.ParseShowArgs(args);
        }
    }

    internal static void ThrowIfInvalidFlags(
        IReadOnlyList<string> args, CommandHelpEntry entry, string? diagnosticUsage = null)
    {
        for (var index = 1; index < args.Count; index++)
        {
            var arg = args[index];
            if (!IsFlag(arg))
            {
                continue;
            }

            var option = GetOptionName(arg);
            if (!entry.Flags.Contains(option))
            {
                var previousOption = index > 1 ? GetOptionName(args[index - 1]) : null;
                var escapeHint = previousOption is not null &&
                    InlineValueFlags.Contains(previousOption) &&
                    entry.Flags.Contains(previousOption)
                    ? $" To pass a leading-dash value, use {previousOption}={arg}."
                    : string.Empty;
                var suggestions = CliArgumentParser.FindNearestFlags(option, entry.Flags);
                var suggestionText = suggestions.Count > 0
                    ? $"{Environment.NewLine}Did you mean: {string.Join(", ", suggestions)}?"
                    : string.Empty;
                throw new ArgumentException($"Unknown option '{arg}'.{escapeHint}{suggestionText}{Environment.NewLine}{diagnosticUsage ?? entry.Usage}");
            }
        }
    }

    internal static void ValidateGoalCreationOptions(IReadOnlyList<string> args)
    {
        if (args.Count > 0 && (args[0].Equals("goal", StringComparison.OrdinalIgnoreCase) ||
            GoalCreationSummaryView.IsRequested(args)))
            ThrowIfInvalidFlags(args);
    }

    private static string GetOptionName(string arg)
    {
        if (!arg.StartsWith("--", StringComparison.Ordinal))
        {
            return arg;
        }

        var separatorIndex = arg.IndexOf('=');
        if (separatorIndex <= 2)
        {
            return arg;
        }

        var option = arg[..separatorIndex];
        return InlineValueFlags.Contains(option) ? option : arg;
    }

    private static bool TryResolveEntry(IReadOnlyList<string> args, out CommandHelpEntry entry)
    {
        entry = default;
        if (args.Count == 0)
        {
            return false;
        }

        if (args[0].Equals("console", StringComparison.OrdinalIgnoreCase))
        {
            entry = OwnerConsole;
            return true;
        }

        if (args[0].Equals("conduct", StringComparison.OrdinalIgnoreCase))
        {
            entry = Conduct;
            return true;
        }

        if (args[0].Equals("conductor", StringComparison.OrdinalIgnoreCase))
        {
            entry = Conductor;
            return true;
        }

        if (args[0].Equals("goal", StringComparison.OrdinalIgnoreCase))
        {
            entry = Goal;
            return true;
        }

        if (args[0].Equals("simple-goal", StringComparison.OrdinalIgnoreCase))
        {
            entry = SimpleGoal;
            return true;
        }

        if (args[0].Equals("backlog-intake", StringComparison.OrdinalIgnoreCase))
        {
            entry = BacklogIntake;
            return true;
        }

        if (args[0].Equals("acceptance", StringComparison.OrdinalIgnoreCase))
        {
            entry = Acceptance;
            return true;
        }

        if (args[0].Equals("run-goal", StringComparison.OrdinalIgnoreCase))
        {
            entry = RunGoal;
            return true;
        }

        if (args[0].Equals("goal-replace", StringComparison.OrdinalIgnoreCase))
        {
            entry = GoalReplace;
            return true;
        }

        if (args[0].Equals("goal-intake-status", StringComparison.OrdinalIgnoreCase))
        {
            entry = GoalIntakeStatus;
            return true;
        }

        if (args[0].Equals("operator-intent-status", StringComparison.OrdinalIgnoreCase))
        {
            entry = OperatorIntentStatus;
            return true;
        }

        if (IsGoalsBoardHelpTarget(args))
        {
            entry = GoalsBoard;
            return true;
        }

        if (IsGoalsSubscribeHelpTarget(args))
        {
            entry = GoalsSubscribe;
            return true;
        }

        if (args[0].Equals("goals", StringComparison.OrdinalIgnoreCase))
        {
            entry = Goals;
            return true;
        }

        if (args[0].Equals("add-task", StringComparison.OrdinalIgnoreCase))
        {
            entry = AddTask;
            return true;
        }

        if (args[0].Equals("repair-task-graph", StringComparison.OrdinalIgnoreCase))
        {
            entry = TaskGraphRepair;
            return true;
        }

        if (args[0].Equals("retry", StringComparison.OrdinalIgnoreCase))
        {
            entry = Retry;
            return true;
        }

        if (args[0].Equals("note", StringComparison.OrdinalIgnoreCase))
        {
            entry = Note;
            return true;
        }

        if (args[0].Equals("progress", StringComparison.OrdinalIgnoreCase))
        {
            entry = Progress;
            return true;
        }

        if (args[0].Equals("verify-manual", StringComparison.OrdinalIgnoreCase))
        {
            entry = VerifyManual;
            return true;
        }

        if (args[0].Equals("adjudicate", StringComparison.OrdinalIgnoreCase))
        {
            entry = Adjudicate;
            return true;
        }

        if (RecordControlReceiptCommand.IsCommand(args))
        {
            entry = RecordControlReceipt;
            return true;
        }

        if (args[0].Equals("approve-policy-change", StringComparison.OrdinalIgnoreCase))
        {
            entry = ApprovePolicyChange;
            return true;
        }

        if (args[0].Equals("integration-scope", StringComparison.OrdinalIgnoreCase))
        {
            entry = IntegrationScope;
            return true;
        }

        if (args[0].Equals("criterion-evidence-map", StringComparison.OrdinalIgnoreCase))
        {
            entry = CriterionEvidenceMap;
            return true;
        }

        if (args[0].Equals("criterion-evidence-record", StringComparison.OrdinalIgnoreCase))
        {
            entry = CriterionEvidenceRecord;
            return true;
        }

        if (args[0].Equals("criterion-evidence-supersede", StringComparison.OrdinalIgnoreCase))
        {
            entry = CriterionEvidenceSupersede;
            return true;
        }

        if (args[0].Equals("criterion-evidence-rephase", StringComparison.OrdinalIgnoreCase))
        {
            entry = CriterionEvidenceRephase;
            return true;
        }

        if (args[0].Equals(OperatorIntentVerbs.CriterionEvidenceBindPublication, StringComparison.OrdinalIgnoreCase))
        {
            entry = CriterionEvidenceBindPublication;
            return true;
        }

        if (args[0].Equals("criterion-evidence-repair", StringComparison.OrdinalIgnoreCase))
        {
            entry = CriterionEvidenceRepair;
            return true;
        }

        if (args[0].Equals("recover", StringComparison.OrdinalIgnoreCase))
        {
            entry = Recover;
            return true;
        }

        if (args[0].Equals("acceptance-retry", StringComparison.OrdinalIgnoreCase))
        {
            entry = AcceptanceRetry;
            return true;
        }

        if (args[0].Equals("goal-amend", StringComparison.OrdinalIgnoreCase))
        {
            entry = GoalAmend;
            return true;
        }

        if (args[0].Equals("revise", StringComparison.OrdinalIgnoreCase))
        {
            entry = Revise;
            return true;
        }

        if (args[0].Equals("tasks", StringComparison.OrdinalIgnoreCase))
        {
            entry = Tasks;
            return true;
        }

        if (args[0].Equals("brief-export", StringComparison.OrdinalIgnoreCase))
        {
            entry = BriefExport;
            return true;
        }

        if (args[0].Equals("planner-evidence", StringComparison.OrdinalIgnoreCase))
        {
            entry = PlannerEvidence;
            return true;
        }

        if (args[0].Equals("ask-goal", StringComparison.OrdinalIgnoreCase))
        {
            entry = AskGoal;
            return true;
        }

        if (args[0].Equals("answer", StringComparison.OrdinalIgnoreCase))
        {
            entry = Answer;
            return true;
        }

        if (args[0].Equals("supersede", StringComparison.OrdinalIgnoreCase))
        {
            entry = Supersede;
            return true;
        }

        if (args[0].Equals("gate-satisfied", StringComparison.OrdinalIgnoreCase))
        {
            entry = GateSatisfied;
            return true;
        }

        if (args[0].Equals("fleet-capacity", StringComparison.OrdinalIgnoreCase))
        {
            entry = FleetCapacity;
            return true;
        }
        if (args[0].Equals("attention", StringComparison.OrdinalIgnoreCase))
        {
            entry = Attention;
            return true;
        }

        if (args[0].Equals("run-events-maintenance", StringComparison.OrdinalIgnoreCase))
        {
            entry = RunEventsMaintenance;
            return true;
        }

        if (args[0].Equals("selected-execution-backstop-prune", StringComparison.OrdinalIgnoreCase))
        {
            entry = SelectedExecutionBackstopPrune;
            return true;
        }

        if (args[0].Equals("state-db-maintenance", StringComparison.OrdinalIgnoreCase))
        {
            entry = StateDatabaseMaintenance;
            return true;
        }

        if (args[0].Equals("run-event", StringComparison.OrdinalIgnoreCase))
        {
            entry = RunEvent;
            return true;
        }

        if (args[0].Equals("flake-census", StringComparison.OrdinalIgnoreCase))
        {
            entry = FlakeCensus;
            return true;
        }

        if (args[0].Equals("owner-digest", StringComparison.OrdinalIgnoreCase))
        {
            entry = OwnerDigest;
            return true;
        }
        if (args[0].Equals("failure-clusters", StringComparison.OrdinalIgnoreCase))
        {
            entry = FailureClusters;
            return true;
        }
        if (args[0].Equals("build-attribution", StringComparison.OrdinalIgnoreCase))
        {
            entry = BuildAttribution;
            return true;
        }
        if (args[0].Equals("storage-health", StringComparison.OrdinalIgnoreCase))
        {
            entry = StorageHealth;
            return true;
        }
        if (args[0].Equals("gate-stats", StringComparison.OrdinalIgnoreCase))
        {
            entry = GateStats;
            return true;
        }
        if (args[0].Equals("intent-coverage", StringComparison.OrdinalIgnoreCase))
        {
            entry = IntentCoverage;
            return true;
        }
        if (args[0].Equals("remote-executors", StringComparison.OrdinalIgnoreCase))
        {
            entry = RemoteExecutors;
            return true;
        }
        if (args[0].Equals("provider-connections", StringComparison.OrdinalIgnoreCase))
        {
            entry = ProviderConnections;
            return true;
        }
        if (args[0].Equals("executor-screen", StringComparison.OrdinalIgnoreCase))
        {
            entry = ExecutorScreen;
            return true;
        }
        if (args[0].Equals("impact-replay", StringComparison.OrdinalIgnoreCase))
        {
            entry = ImpactReplay;
            return true;
        }
        if (args[0].Equals(CliShadowStartCommand.Name, StringComparison.OrdinalIgnoreCase))
        {
            entry = ShadowStart;
            return true;
        }
        if (args[0].Equals("experiment-replay", StringComparison.OrdinalIgnoreCase))
        {
            entry = ExperimentReplay;
            return true;
        }
        if (args[0].Equals("gate-cancel", StringComparison.OrdinalIgnoreCase))
        {
            entry = GateCancel;
            return true;
        }
        if (CliMainFixCommand.IsCommand(args))
        {
            entry = MainFix;
            return true;
        }
        if (args[0].Equals(OperatorIntentVerbs.AttributionResolve, StringComparison.OrdinalIgnoreCase))
        {
            entry = ResolveAttribution;
            return true;
        }
        if (args[0].Equals("obligation-rebind", StringComparison.OrdinalIgnoreCase))
        {
            entry = ObligationRebind;
            return true;
        }
        if (args[0].Equals("repair-multi-repository-landing", StringComparison.OrdinalIgnoreCase))
        {
            entry = MultiRepositoryLandingRepair;
            return true;
        }
        if (args[0].Equals("executor-set-slots", StringComparison.OrdinalIgnoreCase))
        {
            entry = ExecutorSetSlots;
            return true;
        }
        if (args[0].Equals("executor-set-enabled", StringComparison.OrdinalIgnoreCase))
        {
            entry = ExecutorSetEnabled;
            return true;
        }
        if (args[0].Equals("focused-evidence-set", StringComparison.OrdinalIgnoreCase))
        {
            entry = FocusedEvidenceSet;
            return true;
        }
        if (args[0].Equals("remote-lane-selftest", StringComparison.OrdinalIgnoreCase))
        {
            entry = RemoteLaneSelfTest;
            return true;
        }
        if (args[0].Equals("board-simulate", StringComparison.OrdinalIgnoreCase))
        {
            entry = BoardSimulate;
            return true;
        }
        if (args[0].Equals("round-value", StringComparison.OrdinalIgnoreCase))
        {
            entry = RoundValue;
            return true;
        }
        if (args[0].Equals("escape", StringComparison.OrdinalIgnoreCase))
        {
            entry = Escape;
            return true;
        }
        if (args[0].Equals("lesson", StringComparison.OrdinalIgnoreCase))
        {
            entry = Lesson;
            return true;
        }
        if (args[0].Equals("directive", StringComparison.OrdinalIgnoreCase))
        {
            entry = Directive;
            return true;
        }
        if (args[0].Equals("directives", StringComparison.OrdinalIgnoreCase))
        {
            entry = Directives;
            return true;
        }
        if (args[0].Equals("lessons", StringComparison.OrdinalIgnoreCase))
        {
            entry = Lessons;
            return true;
        }

        if (args[0].Equals("standing-ruling", StringComparison.OrdinalIgnoreCase))
        {
            entry = StandingRuling;
            return true;
        }

        if (args[0].Equals("standing-rulings", StringComparison.OrdinalIgnoreCase))
        {
            entry = StandingRulings;
            return true;
        }

        if (args[0].Equals("host-exclusions", StringComparison.OrdinalIgnoreCase))
        {
            entry = HostExclusions;
            return true;
        }

        if (CliUserPathSweepCommand.IsCommand(args))
        {
            entry = UserPathSweep;
            return true;
        }

        if (args[0].Equals("push-adopted", StringComparison.OrdinalIgnoreCase))
        {
            entry = PushAdopted;
            return true;
        }

        if (args[0].Equals("context-usage", StringComparison.OrdinalIgnoreCase))
        {
            entry = ContextUsage;
            return true;
        }

        if (args[0].Equals("claude-usage-backfill", StringComparison.OrdinalIgnoreCase))
        {
            entry = ClaudeUsageBackfill;
            return true;
        }

        if (CliDriverUsageCommand.IsCommand(args))
        {
            entry = DriverUsage;
            return true;
        }

        if (args[0].Equals("promotion-facts-backfill", StringComparison.OrdinalIgnoreCase))
        {
            entry = PromotionFactsBackfill;
            return true;
        }

        if (args[0].Equals("author-draft", StringComparison.OrdinalIgnoreCase))
        {
            entry = AuthorDraft;
            return true;
        }

        if (args[0].Equals("abandon-goal", StringComparison.OrdinalIgnoreCase))
        {
            entry = AbandonGoal;
            return true;
        }

        if (args[0].Equals("cancel-goal", StringComparison.OrdinalIgnoreCase))
        {
            entry = CancelGoal;
            return true;
        }

        if (args[0].Equals("supersede-goal", StringComparison.OrdinalIgnoreCase))
        {
            entry = SupersedeGoal;
            return true;
        }

        if (args[0].Equals("park-goal", StringComparison.OrdinalIgnoreCase))
        {
            entry = ParkGoal;
            return true;
        }

        if (args[0].Equals("unpark-goal", StringComparison.OrdinalIgnoreCase))
        {
            entry = UnparkGoal;
            return true;
        }

        if (args[0].Equals("stop", StringComparison.OrdinalIgnoreCase))
        {
            entry = Stop;
            return true;
        }

        if (args[0].Equals("subscription-dispatch", StringComparison.OrdinalIgnoreCase))
        {
            entry = SubscriptionDispatch;
            return true;
        }

        if (args[0].Equals("refresh-dispatch", StringComparison.OrdinalIgnoreCase))
        {
            entry = RefreshDispatch;
            return true;
        }

        if (args[0].Equals("inquiry", StringComparison.OrdinalIgnoreCase))
        {
            entry = Inquiry;
            return true;
        }

        if (args[0].Equals("agent", StringComparison.OrdinalIgnoreCase))
        {
            entry = Agent;
            return true;
        }

        if (args[0].Equals("agent-add", StringComparison.OrdinalIgnoreCase))
        {
            entry = AgentAdd;
            return true;
        }

        if (args[0].Equals("models", StringComparison.OrdinalIgnoreCase))
        {
            entry = Models;
            return true;
        }

        if (args[0].Equals("reassign-agent", StringComparison.OrdinalIgnoreCase))
        {
            entry = ReassignAgent;
            return true;
        }

        if (args[0].Equals("backlog-list", StringComparison.OrdinalIgnoreCase))
        {
            entry = BacklogList;
            return true;
        }

        if (args[0].Equals("backlog-triage", StringComparison.OrdinalIgnoreCase))
        {
            entry = BacklogTriage;
            return true;
        }

        if (args[0].Equals("backlog-premise-check", StringComparison.OrdinalIgnoreCase))
        {
            entry = BacklogPremiseCheck;
            return true;
        }

        if (args[0].Equals("backlog-premise-close", StringComparison.OrdinalIgnoreCase))
        {
            entry = BacklogPremiseClose;
            return true;
        }

        if (args[0].Equals("backlog-add", StringComparison.OrdinalIgnoreCase))
        {
            entry = BacklogAdd;
            return true;
        }

        if (args[0].Equals("backlog-update", StringComparison.OrdinalIgnoreCase))
        {
            entry = BacklogUpdate;
            return true;
        }

        if (args[0].Equals("backlog-show", StringComparison.OrdinalIgnoreCase))
        {
            entry = BacklogShow;
            return true;
        }

        if (args[0].Equals("backlog-annotate", StringComparison.OrdinalIgnoreCase))
        {
            entry = BacklogAnnotate;
            return true;
        }

        if (args[0].Equals("backlog-close", StringComparison.OrdinalIgnoreCase))
        {
            entry = BacklogClose;
            return true;
        }

        if (args[0].Equals("backlog-supersede", StringComparison.OrdinalIgnoreCase))
        {
            entry = BacklogSupersede;
            return true;
        }

        if (args[0].Equals("backlog-unsupersede", StringComparison.OrdinalIgnoreCase))
        {
            entry = BacklogUnsupersede;
            return true;
        }

        if (args[0].Equals("backlog-link", StringComparison.OrdinalIgnoreCase))
        {
            entry = BacklogLink;
            return true;
        }

        if (args[0].Equals("backlog-depends", StringComparison.OrdinalIgnoreCase))
        {
            entry = BacklogDepends;
            return true;
        }

        if (args[0].Equals("backlog-reopen", StringComparison.OrdinalIgnoreCase))
        {
            entry = BacklogReopen;
            return true;
        }

        if (args[0].Equals("backlog-view", StringComparison.OrdinalIgnoreCase))
        {
            entry = BacklogView;
            return true;
        }

        if (args[0].Equals("backlog-similar", StringComparison.OrdinalIgnoreCase))
        {
            entry = BacklogSimilar;
            return true;
        }

        if (args[0].Equals("experiment-add", StringComparison.OrdinalIgnoreCase)) { entry = ExperimentAdd; return true; }
        if (args[0].Equals("experiment-show", StringComparison.OrdinalIgnoreCase)) { entry = ExperimentShow; return true; }
        if (args[0].Equals("experiment-decide", StringComparison.OrdinalIgnoreCase)) { entry = ExperimentDecide; return true; }
        if (args[0].Equals("experiment-extend", StringComparison.OrdinalIgnoreCase)) { entry = ExperimentExtend; return true; }
        if (args[0].Equals("experiment-add-pair", StringComparison.OrdinalIgnoreCase)) { entry = ExperimentAddPair; return true; }
        if (args[0].Equals("experiment-train-backtest", StringComparison.OrdinalIgnoreCase)) { entry = ExperimentTrainBacktest; return true; }
        if (args[0].Equals("experiment-apply-flag", StringComparison.OrdinalIgnoreCase)) { entry = ExperimentApplyFlag; return true; }
        if (args[0].Equals("epic-add", StringComparison.OrdinalIgnoreCase))
        {
            entry = EpicAdd;
            return true;
        }

        if (args[0].Equals("epic-assign", StringComparison.OrdinalIgnoreCase))
        {
            entry = EpicAssign;
            return true;
        }

        if (args[0].Equals("epic-assign-many", StringComparison.OrdinalIgnoreCase))
        {
            entry = EpicAssignMany;
            return true;
        }

        if (args[0].Equals("epic-list", StringComparison.OrdinalIgnoreCase))
        {
            entry = EpicList;
            return true;
        }

        if (args[0].Equals("epic-members", StringComparison.OrdinalIgnoreCase))
        {
            entry = EpicMembers;
            return true;
        }

        if (args[0].Equals("epic-show", StringComparison.OrdinalIgnoreCase))
        {
            entry = EpicShow;
            return true;
        }

        if (args[0].Equals("epic-rename", StringComparison.OrdinalIgnoreCase))
        {
            entry = EpicRename;
            return true;
        }

        if (args[0].Equals("epic-describe", StringComparison.OrdinalIgnoreCase))
        {
            entry = EpicDescribe;
            return true;
        }

        CommandHelpEntry? planEntry = args[0].ToLowerInvariant() switch
        {
            "epic-plan" => EpicPlan, "epic-plan-add" => EpicPlanAdd, "epic-plan-move" => EpicPlanMove,
            "epic-plan-remove" => EpicPlanRemove, "epic-plan-done" => EpicPlanDone,
            "epic-decide" => EpicDecide, "epic-bar" => EpicBar,
            "epic-outcome-define" => EpicOutcomeDefine, "epic-outcome-record" => EpicOutcomeRecord,
            "epic-outcome-proposals" => EpicOutcomeProposals, _ => null
        };
        if (planEntry is { } resolvedPlanEntry) { entry = resolvedPlanEntry; return true; }

        if (args[0].Equals("epic-suggest", StringComparison.OrdinalIgnoreCase) ||
            args[0].Equals("epic-suggestions", StringComparison.OrdinalIgnoreCase))
        {
            entry = EpicSuggest;
            return true;
        }

        if (args.Count > 1 && args[0].Equals("project", StringComparison.OrdinalIgnoreCase) &&
            args[1].Equals("event-sources", StringComparison.OrdinalIgnoreCase))
        {
            entry = ProjectEventSources;
            return true;
        }

        if (args[0].Equals("project-add", StringComparison.OrdinalIgnoreCase))
        {
            entry = ProjectAdd;
            return true;
        }

        if (args[0].Equals("project-assign", StringComparison.OrdinalIgnoreCase))
        {
            entry = ProjectAssign;
            return true;
        }

        if (args[0].Equals("portfolio", StringComparison.OrdinalIgnoreCase) ||
            args[0].Equals("portfolio-view", StringComparison.OrdinalIgnoreCase))
        {
            entry = Portfolio;
            return true;
        }

        if (args[0].Equals("dogfood-log", StringComparison.OrdinalIgnoreCase))
        {
            entry = DogfoodLog;
            return true;
        }

        if (args[0].Equals("operator-commands", StringComparison.OrdinalIgnoreCase))
        {
            entry = OperatorCommands;
            return true;
        }

        if (args[0].Equals("gate-status", StringComparison.OrdinalIgnoreCase))
        {
            entry = GateStatus;
            return true;
        }

        if (args[0].Equals("acceptance-engine", StringComparison.OrdinalIgnoreCase))
        {
            entry = AcceptanceEngine;
            return true;
        }

        if (!args[0].Equals("workspace", StringComparison.OrdinalIgnoreCase))
        {
            if (CliArgumentParser.IsRecognizedCommand(args[0]))
            {
                entry = CommandHelpEntry.Generic(args[0]);
                return true;
            }

            return false;
        }

        if (args.Count > 1 && args[1].Equals("create", StringComparison.OrdinalIgnoreCase))
        {
            entry = WorkspaceCreate;
            return true;
        }

        entry = Workspace;
        return true;
    }

    private static bool TryPrintHelpCommand(IReadOnlyList<string> args)
    {
        if (!TryResolveHelpCommand(args, out var target, out var entry))
        {
            return false;
        }

        if (entry is { } resolved)
        {
            Print(resolved);
            return true;
        }

        throw new ArgumentException(CliArgumentParser.FormatUnknownCommandMessage([target]));
    }

    private static bool TryResolveHelpCommand(
        IReadOnlyList<string> args,
        out string target,
        out CommandHelpEntry? entry)
    {
        target = "";
        entry = null;
        if (args.Count < 2 || !args[0].Equals("help", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var targetParts = ExpandHelpTarget(args.Skip(1)).ToArray();
        target = string.Join(' ', targetParts);
        if (TryResolveEntry(targetParts, out var resolved))
        {
            entry = resolved;
        }

        return true;
    }

    private static void Print(CommandHelpEntry entry)
    {
        Console.WriteLine(entry.Usage);
        Console.WriteLine();
        Console.WriteLine(entry.Description);
        Console.WriteLine();
        Console.WriteLine("Options:");
        var flags = entry.Flags
            .Where(flag => flag.StartsWith("-", StringComparison.Ordinal))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (flags.Contains("-h", StringComparer.OrdinalIgnoreCase) &&
            flags.Contains("--help", StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine("  -h, --help");
            flags = flags
                .Where(flag => !flag.Equals("-h", StringComparison.OrdinalIgnoreCase) &&
                               !flag.Equals("--help", StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }

        foreach (var flag in flags)
        {
            if (flag.Equals("--poll-seconds", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"  {flag} <n>    Positive integer seconds between watch polls; default {ConductorBatchLoop.DefaultWatchIntervalSeconds}.");
            }
            else if (flag.Equals("--watch-interval", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"  {flag} <n>    Legacy alias for --poll-seconds.");
            }
            else if (flag.Equals("--unscoped-stall-ticks", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"  {flag} <n>    Consecutive unscoped dispatchable ticks before auto-rescope; default {ConductorBatchLoop.DefaultUnscopedStallTickThreshold}.");
            }
            else if (flag.Equals("--limit", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"  {flag} <n>");
            }
            else if (flag.Equals("--history-limit", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"  {flag} <n>    Include only the newest n task-history events, in chronological order.");
            }
            else if (flag.Equals("--history", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"  {flag}        Include the complete durable task history.");
            }
            else if (flag.Equals("--tasks-only", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"  {flag}        Show only the goal identifier, status, and task list.");
            }
            else if (flag.Equals("--status", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"  {flag} <value>");
            }
            else if (flag.Equals("--text", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"  {flag} <pattern>");
            }
            else
            {
                Console.WriteLine($"  {flag}");
            }
        }

        if (entry.ExtraLines.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Approved prefixes:");
            foreach (var line in entry.ExtraLines)
            {
                Console.WriteLine($"  {line}");
            }
        }
    }

    private static bool HasHelpFlag(IReadOnlyList<string> args)
    {
        // A token such as "--help" can be the exact command text or a TRX path.
        if (RecordControlReceiptCommand.IsCommand(args))
            return args.Count == 2 && IsHelpFlag(args[1]);

        if (CliUserPathSweepCommand.IsCommand(args))
            return args.Count == 2 && IsHelpFlag(args[1]);

        return args.Any(IsHelpFlag) ||
            ((IsGoalsSubscribeHelpTarget(args) || IsGoalsBoardHelpTarget(args)) && SplitCompositeToken(args[1]).Any(IsHelpFlag));
    }

    private static bool IsGoalsSubscribeHelpTarget(IReadOnlyList<string> args)
    {
        if (args.Count < 2 || !args[0].Equals("goals", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return SplitCompositeToken(args[1]).FirstOrDefault()?.Equals("subscribe", StringComparison.OrdinalIgnoreCase) == true;
    }

    private static bool IsGoalsBoardHelpTarget(IReadOnlyList<string> args)
    {
        if (args.Count < 2 || !args[0].Equals("goals", StringComparison.OrdinalIgnoreCase))
            return false;
        return SplitCompositeToken(args[1]).FirstOrDefault()?.Equals("--board", StringComparison.OrdinalIgnoreCase) == true;
    }

    private static IEnumerable<string> ExpandHelpTarget(IEnumerable<string> targetParts)
    {
        var parts = targetParts.ToArray();
        return parts.Length == 1 ? SplitCompositeToken(parts[0]) : parts;
    }

    private static IReadOnlyList<string> SplitCompositeToken(string value) =>
        value.Contains(' ')
            ? CliArgumentParser.SplitCommand(value)
            : [value];

    internal static bool IsHelpFlag(string arg) =>
        arg.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
        arg.Equals("-h", StringComparison.OrdinalIgnoreCase);

    private static bool IsFlag(string arg) =>
        !arg.Equals("-", StringComparison.Ordinal) &&
        arg.StartsWith("-", StringComparison.Ordinal) &&
        !int.TryParse(arg, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out _);

    internal readonly struct CommandHelpEntry
    {
        private static readonly Regex UsageFlagPattern = new(@"(?<![\w-])--[A-Za-z0-9][A-Za-z0-9-]*");

        public string Usage { get; private init; }
        public string Description { get; private init; }
        public IReadOnlySet<string> Flags { get; private init; }
        public IReadOnlyList<string> ExtraLines { get; private init; }
        public bool ValidateFlags { get; private init; }

        public CommandHelpEntry(string usage, string description, IReadOnlyList<string>? extraLines = null)
        {
            Usage = usage;
            Description = description;
            Flags = UsageFlagPattern.Matches(usage)
                .Select(match => match.Value)
                .Concat(["--help", "-h"])
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            ExtraLines = extraLines ?? [];
            ValidateFlags = true;
        }

        public static CommandHelpEntry WithoutFlagValidation(
            string usage, string description, IReadOnlySet<string> flags) => new()
        {
            Usage = usage,
            Description = description,
            Flags = flags,
            ExtraLines = [],
            ValidateFlags = false
        };

        public static CommandHelpEntry Generic(string command)
        {
            const string description = "Run this operator command.";
            // stable-slot-dotnet forwards the remaining arguments to dotnet, including its options.
            if (command.Equals("stable-slot-dotnet", StringComparison.OrdinalIgnoreCase))
            {
                return WithoutFlagValidation($"Usage: {command} [options]", description,
                    new HashSet<string>(["--help", "-h"], StringComparer.OrdinalIgnoreCase));
            }

            var usage = GenericCommandUsages.TryGetValue(command, out var documentedUsage)
                ? documentedUsage
                : $"Usage: {command} [options]";
            return new CommandHelpEntry(usage, description);
        }
    }
}
