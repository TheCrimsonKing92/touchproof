# Driver token accounting

Run `mcg-orchestrator.cmd conductor setup` for the selected project to prepare its driver-usage store. Use the same project for registration, collection, and reports. No session is discovered or associated automatically.

1. Register a known driving session and the interval you can attribute to driving. Supply its stable source session ID and the exact local JSONL path. Use a distinct `--driver-session` label for each driving session and reuse that label on goal-scoped operator intents to associate those goals with the session.

   Agent-kind goal-scoped intents inherit the label when exactly one distinct label has a registered interval containing the submission time. The interval includes `--from` and excludes `--to`. Overlapping registrations for the same label count once. Overlapping registrations for different labels leave the default unset. An explicit `--driver-session` overrides the default for either actor kind. Human-kind intents require the flag to record a label.

   ```text
   mcg-orchestrator.cmd driver-usage register --context release --driver-session release-driver-1 --surface claude-code --source-session <source-id> --source-file <absolute-jsonl-path> --from 2026-11-26T12:00:00Z --to 2026-11-26T14:00:00Z
   ```

   You can supply `--model` to record a known reported model and `--parent-source-session` for known fork lineage. Use `--mixed` when you cannot separate driving from other activity inside the interval. The registered model is association metadata. Counts use the source record's model as reported, including aliases and unknown values.

2. Poll `mcg-orchestrator.cmd operator-intent-status <id>` until registration is applied. Its intent ID identifies the association. Use `driver-usage collect --association <id>` to preview observations and limitations. Add `--apply` to queue collection, then poll the returned intent ID. The conductor reads the source and writes normalized usage when it applies the intent. You can collect again as the file grows.

3. Run `mcg-orchestrator.cmd driver-usage report --context release --from 2026-11-26T12:00:00Z --to 2026-11-26T14:00:00Z`. Bounds are half-open `[from, to)` and require an explicit UTC offset. Adjust the window to compare equivalent periods and use the coverage and session/model rows when interpreting the counts.

Reports show direct usage and explicitly exclude delegated usage. Missing or incomparable counts remain unknown. Source changes, conflicting identities, missing baseline snapshots, uncertain model transitions, and records that span a bound can leave affected intervals unallocated. The report uses the precision expressed by each source timestamp, with a minimum representable precision of 100 ns. It does not estimate, prorate, or infer subscription depletion. An explicit historical association can include surviving evidence within its bounds. Availability before association is otherwise unknown.

For each Claude Code session, the `Context per call` line uses only the individual allocated segments. A call's context is the sum of fresh input, cache reads and cache writes. The line shows the included call count, median and maximum context, the target, the number of calls strictly above it, and the number of allocated segments excluded because a required field is unknown. When no calls qualify, the median, maximum and above-target count are shown as `unknown`. The target defaults to 400000 tokens. Use `--context-target <positive-integer>` to compare against a different target. Other surfaces display a message that per-call context is not reported.

Accepted landings come from `GoalLanded` journal events within the window. Each goal counts once. Applied goal-scoped intents submitted before the landing provide session labels. Landings with several confirmed labels are shared, and goals without confirmed labels are unlinked. A label registered to multiple source sessions is shown as ambiguous, including when the registrations are in different contexts. Ambiguous labels contribute no linked landings. A session link records participation without assigning fractional credit or proving causation.

## Surface coverage

Actual-surface reconciliation is pending operator evidence for all three surfaces. Observed versions, the source timestamp precision in those versions, and the smallest reliably attributable interval are unavailable until the receipts are recorded. Parser behavior below describes the inputs the implementation can evaluate.

| Surface | Candidate source and usable fields | Collection boundaries and limitations |
| --- | --- | --- |
| Claude Code | Local registered transcript. Per-message fresh input, cache reads, cache writes and output, where present. No separately reported reasoning field. | Assistant records must match the registered session and explicitly identify top-level activity. Repeated message IDs are reconciled. Unresolvable forks and records without usable identity or time remain unallocated. |
| Local ChatGPT desktop / Codex tasks | A registered local Codex rollout with corroborating surface metadata, if one exists. Cumulative input, cached input, cache writes, output and reasoning, where present. | Requires an attributable rollout with a usable header and token snapshots. Desktop tasks without such a rollout have unavailable coverage. No cloud session collection. |
| Interactive Codex CLI | A registered local CLI rollout with matching interactive source metadata. Same token fields as the desktop rollout when present. | The first cumulative snapshot gives a baseline only. A delta needs matching last-usage evidence in the same counter and model scope. Forks without separable counters, review activity, counter resets and time-boundary crossings can leave usage unallocated. |

Claude Code cache reads and writes are additional to fresh input. In Codex rollout counters cached reads are included in input, and reasoning is included in output. Codex fresh input is derived only when both input and cached counts are usable. A reported nonzero or ambiguous cache-write amount suppresses a combined total. Raw source categories are retained alongside observation identity, source line, timestamp, precision, and lineage. The store does not retain prompt or response bodies.

The Codex reader uses the rollout's first session header and treats copied metadata as possible inherited history. [Codex rollout reader source](https://github.com/openai/codex/blob/main/codex-rs/rollout/src/list.rs)
