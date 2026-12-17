# Git funnel repository-state census, 2026-12-16

The operator ran the [2026-12-15 nine-class workload](git-funnel-fallthrough-census-2026-12-15.md#method) on Windows with MCG_TEST_GIT_FUNNEL_RECORD enabled through scripts/Invoke-TestSummary.ps1. All 911 tests passed. The retained TRX identifier is summary-20261217T043024009-9dcf46e4.

- Candidate commit `d64e425f5010e1769d0b522227f09cbb41e84c14` was built and run in a clean detached worktree before the serving changes.
- Source recorder TSV `.orchestrator/operator-evidence/1969980e-census/recorder-d64e425f5.tsv` is relative to the operator's primary checkout. Its SHA-256 is `79af5b3674057a2d71e3b3fa312b863dd739c7bb62a565a33acb4f9b07ba4f84`.
- InProcessGitFunnel.cs at capture has SHA-256 `6eb15458f1119b7c9c55b21eb9c50fb47adbe45de56bddf88f5fae993537bbba`.
- The capture contains 4,833 rows, with 3,420 served and 1,413 launched.

The census denominator is **241**. It counts only commit, worktree and show launches declined for repository state outside launch-counting scopes. Ties use ordinal masked-shape order followed by cause. Shares use exact counts before rounding.

| Command | Masked argument shape | Funnel shape | Refusal cause | Launches | Share | Cumulative share |
| --- | --- | --- | --- | ---: | ---: | ---: |
| worktree | `worktree <value> <value> <value> <value>` | `worktree-remove-double-force` | `dirty-or-unreadable-working-tree` | 56 | 23.24% | 23.24% |
| commit | `commit -m <value>` | `commit-message` | `unsupported-config-semantics` | 54 | 22.41% | 45.64% |
| worktree | `worktree <value> -b <value> <value> <value>` | `worktree-add` | `unresolved-worktree-start` | 33 | 13.69% | 59.34% |
| worktree | `worktree <value> --porcelain <value>` | `worktree-list-porcelain` | `commit-in-progress` | 21 | 8.71% | 68.05% |
| show | `show <value>` | `show-blob` | `commit-in-progress` | 12 | 4.98% | 73.03% |
| worktree | `worktree <value> <value> <value> <value>` | `worktree-remove-double-force` | `commit-in-progress` | 12 | 4.98% | 78.01% |
| commit | `commit -m <value>` | `commit-message` | `commit-in-progress` | 10 | 4.15% | 82.16% |
| commit | `commit -m <value>` | `commit-message` | `unsupported-config-section` | 9 | 3.73% | 85.89% |
| commit | `commit -m <value>` | `commit-message` | `unsupported-commit-line-diff` | 7 | 2.90% | 88.80% |
| worktree | `worktree <value> --porcelain` | `worktree-list-porcelain` | `commit-in-progress` | 6 | 2.49% | 91.29% |
| commit | `commit -m <value>` | `commit-message` | `attributes-file` | 4 | 1.66% | 92.95% |
| show | `show <value>` | `show-blob` | `unreadable-show-commit` | 4 | 1.66% | 94.61% |
| commit | `commit -m <value>` | `commit-message` | `nothing-to-commit` | 3 | 1.24% | 95.85% |
| commit | `commit -m <value>` | `commit-message` | `unreadable-index` | 3 | 1.24% | 97.10% |
| commit | `commit --allow-empty -m <value>` | `commit-message` | `attributes-file` | 2 | 0.83% | 97.93% |
| commit | `commit -m <value>` | `commit-message` | `commit-break-detection` | 2 | 0.83% | 98.76% |
| commit | `commit -m <value>` | `commit-message` | `commit-rename-detection` | 2 | 0.83% | 99.59% |
| worktree | `worktree <value> <value> <value>` | `worktree-remove` | `dirty-or-unreadable-working-tree` | 1 | 0.41% | 100.00% |
