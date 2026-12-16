# Runtime-record realism check fixtures

Each file is the verbatim stored goal objective (the authoritative brief) of a real goal, captured by the operator on 2026-12-15 at 15:50 CDT with a read-only SQLite query of `.orchestrator/state.db`:

```
SELECT objective FROM goals WHERE id = '<goal-id>';
```

Line endings are normalized to LF. The objective is the brief as last revised, so goals revised after filing carry their latest version.

| Goal | File | Title | Expected check result |
|---|---|---|---|
| 5491c951 | 5491c95149f6467ea7a62a1a08bf8a77.md | Add a gate-stats flake-landing-replay report that replays the landing policy over recorded gate results | fail (adds a gate-stats replay over acceptance-gate-attempts with fixture-only criteria) |
| 86aae00a | 86aae00add8146f38386ae61a0469832.md | Score back-scored cost lines against the class their brief names in prose | fail (changes a cost-outcome scorer over cost-goal-outcomes; premise names live records with no criterion that they change) |
| 3548eeb7 | 3548eeb75812480894dc50c6d580a982.md | Stage the handoff rehearsal under a short temp directory instead of nesting it in the backup directory | pass (adds no report, replay, scorer or census over a runtime record root) |
| 94413821 | 944138216a1249f9b3e0359036fb5882.md | Self-relaunch drain admits no new gate, so it ends once dispatches are terminal or detached | pass (adds no report, replay, scorer or census over a runtime record root) |
| c4e8b118 | c4e8b118f5114df7839b3e528b08ec70.md | Keep the self-relaunch pending when staging still fails after restaging, so the next tick acts on it | pass (adds no report, replay, scorer or census over a runtime record root) |
| 5c5955dc | 5c5955dc32384beca5d2894dbe5bc57e.md | Stage store inspection copies under short fixed names and report an over-long staged path by length | pass (adds no report, replay, scorer or census over a runtime record root) |
| 9ce6756a | 9ce6756aa22d49fa998ae94f957cf048.md | Treat a live-gate relaunch drain as liveness in the supervisor's post-adoption tick-end deadline | pass (adds no report, replay, scorer or census over a runtime record root) |
