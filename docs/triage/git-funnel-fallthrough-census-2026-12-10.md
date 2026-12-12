# Git funnel fall-through census, 2026-12-10

The operator recorded this Windows census on 2026-12-10 at goal/602d0887 commit `69c4af9c088036254ba11d610d86084c8c551803`, which integrates main `b701d035e`. It reruns the nine Infrastructure test classes of the [2026-11-30 census](git-funnel-fallthrough-census-2026-11-30.md): SoloRepairWorkflowTests, MultiRepositoryLandingRepairLaunchBudgetTests, ProspectiveEvidenceGateResolverClassLineageTests, GoalWorktreeTestsRebaseRegistryAwareMerge, AcceptanceCohortWorkflowTestsLongCohortRepeatedRuns, MultiRepositoryAcceptanceDeferralTests, MultiRepositoryLandingRepairTests, SoloRepairReplayTests and LandingExecutorTests. All nine classes ran, and 321 tests passed with none failed. No class failed or recorded nothing.

Method: `scripts/Invoke-TestSummary.ps1` with a `-TestSettingsFile` that declares `MCG_TEST_GIT_FUNNEL_RECORD`. The runner scrubs undeclared environment variables, so the recorder variable must be declared this way. The recorder wrote 2,733 rows: 1,008 launched and 1,725 served in process. The recorder row carries no test class, and all nine classes ran in one test process, so this census has no per-class row counts.

The ranking counts every `launched` row outside a launch-counting scope, for a total of 749. It excludes the 1,725 `served` rows and the 259 launched rows whose decline reason is `launch-counter`, because those tests count real git launches on purpose. Rows are grouped by command and masked argument shape. Count ties are ordered by ordinal shape string. The decline column gives the recorder's reason counts for that shape: `real-only` means the shape is reserved for real git, `repository-state` means the planner could not prove the state safe, and `unsupported-shape` means no planner recognizes the shape.

| Command | Recorded argument shape | Launches | Share | Cumulative share | Decline reasons | Served |
| --- | --- | ---: | ---: | ---: | --- | --- |
| add | `add <value>` | 146 | 19.49% | 19.49% | real-only 141, repository-state 5 | unserved: real-only scope at LandingExecutorTests.cs:1806 (141 calls), repository-state (5 calls) |
| checkout | `checkout <value>` | 128 | 17.09% | 36.58% | repository-state 126, unsupported-shape 2 | unserved: repository-state (126 calls). For the two unsupported operands, the mask cannot establish the intended checkout target or whether it is a path. |
| worktree | `worktree <value> <value> <value> <value>` | 108 | 14.42% | 51.00% | unsupported-shape 108 | served |
| show-ref | `show-ref` | 50 | 6.68% | 57.68% | unsupported-shape 50 | served |
| worktree | `worktree <value> -b <value> <value> <value>` | 33 | 4.41% | 62.08% | repository-state 33 | unserved: repository-state |
| config | `config <value>` | 22 | 2.94% | 65.02% | unsupported-shape 22 | served |
| worktree | `worktree <value> --porcelain <value>` | 21 | 2.80% | 67.82% | repository-state 21 | unserved: repository-state |
| commit | `commit -m <value>` | 18 | 2.40% | 70.23% | repository-state 18 | unserved: repository-state |
| show | `show <value>` | 16 | 2.14% | 72.36% | repository-state 16 | unserved: repository-state |
| rev-list | `rev-list <value> <value> <value> <value>` | 15 | 2.00% | 74.37% | unsupported-shape 15 | served |
| merge | `merge <value> -m <value> <value>` | 14 | 1.87% | 76.23% | repository-state 14 | unserved: repository-state |
| revert | `revert <value> -m <value> <value>` | 14 | 1.87% | 78.10% | repository-state 14 | unserved: repository-state |
| log | `log --format=<value>` | 13 | 1.74% | 79.84% | unsupported-shape 13 | served |
| log | `log <value> --format=<value>` | 13 | 1.74% | 81.58% | unsupported-shape 13 | served |
| rev-parse | `rev-parse <value> <value>` | 13 | 1.74% | 83.31% | unsupported-shape 13 | served |
| show-ref | `show-ref --verify <value>` | 11 | 1.47% | 84.78% | repository-state 11 | unserved: repository-state |
| status | `status --porcelain=<value> <value>` | 11 | 1.47% | 86.25% | repository-state 11 | unserved: repository-state |
| checkout | `checkout -b <value>` | 10 | 1.34% | 87.58% | repository-state 10 | unserved: repository-state |
| <other> | `<other> <value> <value> <value> <value> <value>` | 9 | 1.20% | 88.79% | unsupported-shape 9 | unserved: the recorder masks the subcommand itself, so no specific Git operation can be established. |
| remote | `remote <value> <value> <value>` | 9 | 1.20% | 89.99% | unsupported-shape 9 | served |
| rev-parse | `rev-parse <value>` | 9 | 1.20% | 91.19% | repository-state 9 | unserved: repository-state |
| update-index | `update-index <value>` | 9 | 1.20% | 92.39% | seam-or-hook 9 | unserved: not funnel-routed. A verification environment at CohortCandidateTemplate.cs:106-108 selects a temporary index. The pre-dispatch refusal is at InfrastructureTestSupport.cs:127-132 and :875-877. |
| init | `init <value>` | 8 | 1.07% | 93.46% | unsupported-shape 8 | unserved: bare init reads default-branch configuration. The pipe and hermetic probe fallbacks can produce different HEAD values and stderr for the same arguments. |
| ls-tree | `ls-tree -r <value>` | 6 | 0.80% | 94.26% | unsupported-shape 6 | served |
| worktree | `worktree <value> --porcelain` | 6 | 0.80% | 95.06% | repository-state 6 | unserved: repository-state |
| symbolic-ref | `symbolic-ref <value> <value>` | 5 | 0.67% | 95.73% | unsupported-shape 5 | unserved: the short HEAD variant is pinned to fall through by InProcessGitFunnelRankedRemainderParityTests.cs:74. The mask leaves any other target ambiguous. |
| log | `log <value> <value> --format=<value>` | 4 | 0.53% | 96.26% | unsupported-shape 4 | served |
| merge | `merge <value> <value>` | 4 | 0.53% | 96.80% | repository-state 4 | unserved: repository-state |
| merge-base | `merge-base <value> <value> <value>` | 4 | 0.53% | 97.33% | repository-state 4 | unserved: repository-state |
| worktree | `worktree <value> <value> <value>` | 4 | 0.53% | 97.86% | unsupported-shape 4 | unserved: worktree move requires a validated destination and coordinated updates to both linked-worktree pointers, which the fixture writer cannot make. |
| revert | `revert <value> <value>` | 3 | 0.40% | 98.26% | repository-state 3 | unserved: repository-state |
| branch | `branch <value> <value>` | 2 | 0.27% | 98.53% | unsupported-shape 2 | unserved: the mask cannot establish the mutation or operand. Deletion would require proof of reachability and all worktree registrations. |
| checkout | `checkout <value> <value>` | 2 | 0.27% | 98.80% | unsupported-shape 2 | unserved: detached checkout needs separate HEAD, index and working-tree transition proofs. |
| stash | `stash <value>` | 2 | 0.27% | 99.07% | unsupported-shape 2 | served |
| status | `status --porcelain <value>` | 2 | 0.27% | 99.33% | unsupported-shape 2 | unserved: the masked operand cannot distinguish flag-dependent untracked-file traversal from a pathspec restriction. |
| fsck | `fsck <value>` | 1 | 0.13% | 99.47% | unsupported-shape 1 | unserved: strict checking requires object, index, ref and reflog integrity checks and Git-compatible diagnostics. |
| rev-parse | `rev-parse --verify <value>` | 1 | 0.13% | 99.60% | repository-state 1 | unserved: repository-state |
| status | `status <value>` | 1 | 0.13% | 99.73% | unsupported-shape 1 | unserved: the short status variant is pinned to fall through by InProcessGitFunnelCensusShapeFallbackTests.cs:46. |
| symbolic-ref | `symbolic-ref -q <value>` | 1 | 0.13% | 99.87% | unsupported-shape 1 | served |
| tag | `tag <value>` | 1 | 0.13% | 100.00% | unsupported-shape 1 | unserved: tag creation needs an unused name and a resolved target, with proof that repository and ambient configuration do not request a signed tag. |

## Shape-dispatch eligibility and coverage

The table retains the frozen counts and order. The adjusted denominator is **599** launches after removing 141 `real-only` calls and nine `seam-or-hook` calls that never enter shape dispatch. The `add` row retains five eligible calls. Its 141 excluded calls come from the realOnly scope at LandingExecutorTests.cs:1806, which stages the fixture with Git's configured line-ending conversion. The `update-index` row is fully excluded. The fixture's alternate-index refresh supplies a verification environment, which selects the pre-dispatch refusal and keeps the refresh on real Git. [Real-only staging](../../tests/Mcg.AgentOrchestrator.Infrastructure.Tests/LandingExecutorTests.cs#L1800) · [Alternate-index refresh](../../tests/Mcg.AgentOrchestrator.Infrastructure.Tests/CohortCandidateTemplate.cs#L85) · [Eligibility gate](../../tests/Mcg.AgentOrchestrator.Infrastructure.Tests/InfrastructureTestSupport.cs#L875)

The 40 percent minimum is **240** of **599** eligible launches. Rows marked served account for **256 unsupported-shape launches (42.74 percent)**. The planners apply their state checks to each invocation. For example, a locked worktree, packed refs, an existing remote or an unsupported tree mode can still fall through to Git. This coverage uses the frozen launch counts.
