# Git funnel fall-through census

The operator recorded this Windows baseline on 2026-11-30 at main commit `25b84badc261840c76c5f161a6a2210a94078b1e`. The run covered nine Infrastructure test classes selected by launch volume. All 275 tests passed in 138 seconds. The recorder captured 1,201 records. [Operator summary and invocation method](funnel-census-summary-20261130.txt) · [Raw recorder TSV](funnel-census-25b84badc-20261130.tsv)

The ranking counts every `launched` row, including any probes ineligible for the funnel. It excludes the 297 `served` rows. Each row groups the command and masked token string, with count ties ordered by ordinal token string. The denominator is 904 launches. The 70% target requires serving at least 633 of those calls.

| Command | Recorded argument shape | Launches | Share | Cumulative share |
| --- | --- | ---: | ---: | ---: |
| add | `add <value>` | 168 | 18.58% | 18.58% |
| worktree | `worktree <value> --porcelain <value>` | 133 | 14.71% | 33.30% |
| worktree | `worktree <value> <value> <value> <value>` | 108 | 11.95% | 45.24% |
| diff | `diff <value>` | 100 | 11.06% | 56.31% |
| status | `status --porcelain=<value> <value>` | 100 | 11.06% | 67.37% |
| worktree | `worktree <value> -b <value> <value> <value>` | 54 | 5.97% | 73.34% |
| show-ref | `show-ref` | 50 | 5.53% | 78.87% |
| worktree | `worktree <value> --porcelain` | 50 | 5.53% | 84.40% |
| show | `show <value>` | 32 | 3.54% | 87.94% |
| merge | `merge <value> -m <value> <value>` | 28 | 3.10% | 91.04% |
| revert | `revert <value> -m <value> <value>` | 28 | 3.10% | 94.14% |
| merge | `merge <value> <value>` | 8 | 0.88% | 95.02% |
| merge-base | `merge-base <value> <value> <value>` | 8 | 0.88% | 95.91% |
| commit | `commit -m <value>` | 6 | 0.66% | 96.57% |
| revert | `revert <value> <value>` | 6 | 0.66% | 97.23% |
| rev-list | `rev-list <value> <value> <value> <value>` | 4 | 0.44% | 97.68% |
| rev-parse | `rev-parse <value>` | 4 | 0.44% | 98.12% |
| worktree | `worktree <value> <value> <value>` | 4 | 0.44% | 98.56% |
| branch | `branch <value> <value>` | 3 | 0.33% | 98.89% |
| update-index | `update-index <value>` | 3 | 0.33% | 99.23% |
| checkout | `checkout <value>` | 2 | 0.22% | 99.45% |
| status | `status --porcelain` | 2 | 0.22% | 99.67% |
| symbolic-ref | `symbolic-ref <value> <value>` | 2 | 0.22% | 99.89% |
| add | `add -A` | 1 | 0.11% | 100.00% |

## Shape selection

The operator nominated `worktree`, `add`, `status`, and `diff`. Those families account for 720 of 904 launches (79.65%) before refusals. Reaching 633 from those families allows at most 87 refusals.

The existing launch-budget test requires real launches for the snapshot's exact arguments. The corresponding masked buckets hold 50 `worktree <value> --porcelain`, 100 `status --porcelain=<value> <value>`, and 100 `diff <value>` records. Reserving those buckets leaves at most 470 launches (51.99%) across the four families. The same test pins `show-ref`, a separate 50-launch bucket. Reserving all four snapshot buckets leaves at most 604 of 904 launches (66.81%) across the entire census. These bounds apply to excluding whole buckets. Serving a snapshot probe in-process returns before the launch observer runs. [Launch-budget assertions](../../tests/Mcg.AgentOrchestrator.Infrastructure.Tests/MultiRepositoryLandingRepairLaunchBudgetTests.cs#L166-L185) · [Snapshot arguments](../../tests/Mcg.AgentOrchestrator.Infrastructure.Tests/MultiRepositoryLandingRepairTests.cs#L555-L562) · [Funnel return](../../tests/Mcg.AgentOrchestrator.Infrastructure.Tests/InfrastructureTestSupport.cs#L127-L136)

The recorder masks operands and unlisted options, and it records no caller or refusal reason. The four-operand `worktree` bucket can include fixture cleanup with `remove --force --force` and `add --detach`. The `add <value>` bucket also has eight served baseline records, so the literal shape already has some funnel coverage. Treat the 720 as a nomination count. The eligible portion and achieved coverage remain unmeasured. [Fixture cleanup](../../tests/Mcg.AgentOrchestrator.Infrastructure.Tests/GoalRepositoryWorktreeProvisionerFixture.cs#L116-L128)

The existing fixture probe trace can attribute ambiguous launches to test methods, callers, and exact arguments when enabled with `MCG_TEST_INPUT_FIXTURE_GIT_PROBE_TRACE` on a repeat of the same nine classes. The preserved TSV remains the baseline denominator. [Probe trace fields](../../tests/Mcg.AgentOrchestrator.TestSupport/HostCapacitySlotGitCensus.cs#L129-L155)
