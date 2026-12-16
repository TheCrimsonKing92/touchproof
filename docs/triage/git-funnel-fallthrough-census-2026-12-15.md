# Git funnel fall-through census, 2026-12-15

## Method

The operator ran the census on Windows from the goal worktree at candidate commit `a5d8978d6387b26b51d7072c1c91271ee828e42b`, which merges main `c67fd41fd` into the checkout patch `fc357025a`. The candidate recorder adds the checkout refusal cause as its seventh column. The six-column recorder at baseline `0c7c64c67` cannot distinguish those causes.

The operator ran `scripts/Invoke-TestSummary.ps1` on `tests/Mcg.AgentOrchestrator.Infrastructure.Tests` with a `-TestSettingsFile` declaring `MCG_TEST_GIT_FUNNEL_RECORD`. The filter followed the nine-class workload of the [2026-12-10 census](git-funnel-fallthrough-census-2026-12-10.md), using `SoloRepairWorkflowTests`, `MultiRepositoryLandingRepairLaunchBudgetTests`, `ProspectiveEvidenceGateResolverClassLineageTests`, `AcceptanceCohortWorkflowTests`, `GoalWorktreeTests`, `LandingExecutorTests`, `MultiRepositoryAcceptanceDeferralTests`, `MultiRepositoryLandingRepairTests`, and `SoloRepairReplayTests`. All selected tests passed.

Source TSV `.orchestrator/operator-evidence/4649a93c-census/recorder-a5d8978d6.tsv` (relative to the operator's primary checkout) has SHA-256 `4aa7421b85763def6bdc2c41d69d4bb9bb3e309c1eb81718ba4560e47b9d8fee`. The columns are disposition, command, masked arguments, scope, decline reason, funnel shape, and checkout refusal cause. The recorder wrote 4,833 rows, with 3,420 served and 1,413 launched.

The table follows the earlier census by excluding the 337 launches with decline reason `launch-counter`. It ranks the remaining 1,076 launches by count, with ties ordered by masked argument shape and then refusal cause using ordinal order. Each row groups the command and masked arguments. Checkout rows also use the first recorded refusal cause. A `-` in the cause column means the recorder supplied no repository-state checkout cause. For checkout, those rows carry the `unsupported-shape` decline reason.

## Ranked launches

| Command | Recorded argument shape | Checkout refusal cause | Launches | Share | Cumulative share | Decline reasons |
| --- | --- | --- | ---: | ---: | ---: | --- |
| add | `add <value>` | `-` | 207 | 19.24% | 19.24% | real-only 140, repository-state 67 |
| checkout | `checkout <value>` | `dirty-or-unreadable-working-tree` | 111 | 10.32% | 29.55% | repository-state 111 |
| commit | `commit -m <value>` | `-` | 97 | 9.01% | 38.57% | repository-state 97 |
| worktree | `worktree <value> <value> <value> <value>` | `-` | 68 | 6.32% | 44.89% | repository-state 68 |
| update-index | `update-index <value>` | `-` | 53 | 4.93% | 49.81% | seam-or-hook 31, repository-state 22 |
| status | `status --porcelain=<value> <value>` | `-` | 40 | 3.72% | 53.53% | repository-state 40 |
| worktree | `worktree <value> -b <value> <value> <value>` | `-` | 33 | 3.07% | 56.60% | repository-state 33 |
| rev-parse | `rev-parse <value>` | `-` | 31 | 2.88% | 59.48% | repository-state 31 |
| branch | `branch <value>` | `-` | 29 | 2.70% | 62.17% | unsupported-shape 29 |
| worktree | `worktree <value>` | `-` | 26 | 2.42% | 64.59% | unsupported-shape 26 |
| status | `status <value>` | `-` | 21 | 1.95% | 66.54% | unsupported-shape 20, seam-or-hook 1 |
| worktree | `worktree <value> --porcelain <value>` | `-` | 21 | 1.95% | 68.49% | repository-state 21 |
| config | `config <value> <value>` | `-` | 20 | 1.86% | 70.35% | parse-refused 19, repository-state 1 |
| checkout | `checkout <value>` | `other` | 19 | 1.77% | 72.12% | repository-state 19 |
| rev-parse | `rev-parse --verify --quiet <value>` | `-` | 18 | 1.67% | 73.79% | repository-state 18 |
| hash-object | `hash-object <value> <value> <value>` | `-` | 16 | 1.49% | 75.28% | unsupported-shape 16 |
| show | `show <value>` | `-` | 16 | 1.49% | 76.77% | repository-state 16 |
| merge | `merge <value> -m <value> <value>` | `-` | 14 | 1.30% | 78.07% | repository-state 14 |
| revert | `revert <value> -m <value> <value>` | `-` | 14 | 1.30% | 79.37% | repository-state 14 |
| merge | `merge <value> <value>` | `-` | 13 | 1.21% | 80.58% | repository-state 13 |
| for-each-ref | `for-each-ref --format=<value> <value>` | `-` | 12 | 1.12% | 81.69% | unsupported-shape 12 |
| rebase | `rebase <value> <value> <value>` | `-` | 11 | 1.02% | 82.71% | unsupported-shape 11 |
| show-ref | `show-ref --verify <value>` | `-` | 11 | 1.02% | 83.74% | repository-state 11 |
| branch | `branch <value> <value>` | `-` | 10 | 0.93% | 84.67% | repository-state 7, unsupported-shape 3 |
| checkout | `checkout -b <value>` | `other` | 10 | 0.93% | 85.59% | repository-state 10 |
| `<other>` | `<other> <value> <value> <value> <value> <value>` | `-` | 9 | 0.84% | 86.43% | unsupported-shape 9 |
| log | `log <value> --format=<value>` | `-` | 9 | 0.84% | 87.27% | unsupported-shape 7, repository-state 2 |
| rev-list | `rev-list <value> <value> <value> <value>` | `-` | 9 | 0.84% | 88.10% | repository-state 9 |
| rev-parse | `rev-parse --verify <value>` | `-` | 9 | 0.84% | 88.94% | repository-state 9 |
| for-each-ref | `for-each-ref` | `-` | 8 | 0.74% | 89.68% | unsupported-shape 8 |
| init | `init <value>` | `-` | 8 | 0.74% | 90.43% | unsupported-shape 8 |
| add | `add <value> <value> <value>` | `-` | 6 | 0.56% | 90.99% | repository-state 4, parse-refused 2 |
| merge-base | `merge-base <value> <value> <value>` | `-` | 6 | 0.56% | 91.54% | repository-state 6 |
| show-ref | `show-ref` | `-` | 6 | 0.56% | 92.10% | repository-state 6 |
| symbolic-ref | `symbolic-ref <value> <value>` | `-` | 6 | 0.56% | 92.66% | unsupported-shape 5, repository-state 1 |
| worktree | `worktree <value> --porcelain` | `-` | 6 | 0.56% | 93.22% | repository-state 6 |
| checkout | `checkout <value> <value>` | `-` | 5 | 0.46% | 93.68% | unsupported-shape 5 |
| merge-tree | `merge-tree <value> <value> <value>` | `-` | 5 | 0.46% | 94.14% | unsupported-shape 5 |
| worktree | `worktree <value> <value> <value>` | `-` | 5 | 0.46% | 94.61% | unsupported-shape 4, repository-state 1 |
| for-each-ref | `for-each-ref --format=<value>` | `-` | 4 | 0.37% | 94.98% | unsupported-shape 4 |
| for-each-ref | `for-each-ref <value>` | `-` | 4 | 0.37% | 95.35% | unsupported-shape 4 |
| update-ref | `update-ref <value> <value>` | `-` | 4 | 0.37% | 95.72% | unsupported-shape 4 |
| checkout | `checkout <value>` | `-` | 3 | 0.28% | 96.00% | unsupported-shape 3 |
| rebase | `rebase <value> <value> <value> <value> <value> <value>` | `-` | 3 | 0.28% | 96.28% | unsupported-shape 3 |
| revert | `revert <value> <value>` | `-` | 3 | 0.28% | 96.56% | repository-state 3 |
| add | `add <value> <value> <value> <value>` | `-` | 2 | 0.19% | 96.75% | repository-state 2 |
| commit | `commit --allow-empty -m <value>` | `-` | 2 | 0.19% | 96.93% | repository-state 2 |
| log | `log --format=<value> <value>` | `-` | 2 | 0.19% | 97.12% | unsupported-shape 2 |
| log | `log <value> <value>` | `-` | 2 | 0.19% | 97.30% | unsupported-shape 2 |
| ls-files | `ls-files <value> <value> <value>` | `-` | 2 | 0.19% | 97.49% | unsupported-shape 2 |
| merge | `merge <value> <value> <value>` | `-` | 2 | 0.19% | 97.68% | repository-state 2 |
| rev-list | `rev-list <value> <value>` | `-` | 2 | 0.19% | 97.86% | repository-state 2 |
| rev-list | `rev-list <value> <value> <value>` | `-` | 2 | 0.19% | 98.05% | unsupported-shape 2 |
| rev-parse | `rev-parse <value> <value>` | `-` | 2 | 0.19% | 98.23% | unsupported-shape 2 |
| status | `status --porcelain <value>` | `-` | 2 | 0.19% | 98.42% | unsupported-shape 2 |
| add | `add <value> <value>` | `-` | 1 | 0.09% | 98.51% | unsupported-shape 1 |
| fsck | `fsck <value>` | `-` | 1 | 0.09% | 98.61% | unsupported-shape 1 |
| ls-files | `ls-files <value> <value> <value> <value>` | `-` | 1 | 0.09% | 98.70% | unsupported-shape 1 |
| mv | `mv <value> <value>` | `-` | 1 | 0.09% | 98.79% | unsupported-shape 1 |
| pack-refs | `pack-refs --all` | `-` | 1 | 0.09% | 98.88% | unsupported-shape 1 |
| read-tree | `read-tree -m <value> <value> <value>` | `-` | 1 | 0.09% | 98.98% | unsupported-shape 1 |
| remote | `remote <value> <value> <value>` | `-` | 1 | 0.09% | 99.07% | repository-state 1 |
| reset | `reset <value> <value>` | `-` | 1 | 0.09% | 99.16% | unsupported-shape 1 |
| rm | `rm <value> <value>` | `-` | 1 | 0.09% | 99.26% | unsupported-shape 1 |
| show | `show --name-only <value> <value>` | `-` | 1 | 0.09% | 99.35% | unsupported-shape 1 |
| show | `show <value> <value> <value>` | `-` | 1 | 0.09% | 99.44% | unsupported-shape 1 |
| status | `status --porcelain` | `-` | 1 | 0.09% | 99.54% | repository-state 1 |
| status | `status --porcelain=<value>` | `-` | 1 | 0.09% | 99.63% | unsupported-shape 1 |
| tag | `tag <value>` | `-` | 1 | 0.09% | 99.72% | unsupported-shape 1 |
| update-index | `update-index <value> <value>` | `-` | 1 | 0.09% | 99.81% | unsupported-shape 1 |
| update-index | `update-index <value> <value> <value>` | `-` | 1 | 0.09% | 99.91% | unsupported-shape 1 |
| worktree | `worktree <value> -b <value> <value>` | `-` | 1 | 0.09% | 100.00% | unsupported-shape 1 |

## Checkout follow-up

Checkout accounted for 334 served calls and 148 launches. The 148 launches comprise 111 `dirty-or-unreadable-working-tree` refusals, 29 `other` repository-state refusals, and eight `unsupported-shape` declines. At the measured candidate, the recorder grouped any `registered-linked-worktrees` refusals under `other`, so the number of those refusals within the 29 launches is unknown. The recorder attributed zero launches each to `packed-refs` and `linked-worktree-caller`.

The next checkout slice is `dirty-or-unreadable-working-tree`, the highest-ranked remaining checkout refusal with 111 launches.
