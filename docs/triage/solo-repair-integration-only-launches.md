# Integration-only carry-forward Git launches

`SoloRepairIntegrationOnlyParityTests.LooseChain_MatchesReferenceAndLaunchesOnlyMergeTreeUntilCached`
counts Git commands on one fixture with three integration merge steps and loose objects.
The reference runs the original parent, ancestry and merge commands. The new walk's runner
observes every command, including any fallback.

| Git verb | Reference per step | Reference total | New cold per step | New cold total | Repeated call |
| --- | ---: | ---: | ---: | ---: | ---: |
| `rev-list` | 1 | 3 | 0 | 0 | 0 |
| `merge-base` | 1 | 3 | 0 | 0 | 0 |
| `merge-tree` | 1 | 3 | 1 | 3 | 0 |
| **All launches** | **3** | **9** | **1** | **3** | **0** |

## Packed chain

`SoloRepairIntegrationOnlyParityTests.PackedChain_MatchesReferenceAndLaunchesOnlyMergeTree`
uses the same three steps after `git repack -ad` and `git prune-packed`. Counts exclude
setup and the reference walk. The previous test left ancestry and repeat counts unasserted.

| Git verb | Before cold | After cold | After repeat |
| --- | ---: | ---: | ---: |
| `rev-list` | 3 | 0 | 0 |
| `rev-parse` | 0 | 0 | 0 |
| `merge-base` | unasserted | 0 | 0 |
| `merge-tree` | 3 | 3 | 0 |

The 200-step `AttributionResolutionCarryForwardTests` fixture also writes packed
objects through `git fast-import`. Eligible walks share one object reader for
parents, recorded trees and main history. Git computes each merge. Repeated-call
counts apply to a definitive result for the same directory, source, candidate and main.
