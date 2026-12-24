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

The counts are the fixture assertions for the acceptance gate. The 200-step
`AttributionResolutionCarryForwardTests` fixture uses `git fast-import`, which
writes packed objects. Its cold walk can still launch the parent and ancestry
fallbacks. The repeated-call counts apply to a completed result for the same
repository directory, source, candidate and main.
