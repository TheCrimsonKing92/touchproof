# Gate test-selection profile

The profile covers `AcceptanceSelectedExecutionSession.Transform` and uses its reported
`SelectionMilliseconds`. The frozen reader, live composition, and session came from
`bb6f63c35badbd5c3639ccbd03acb258a2d91385`. Each replay starts with an empty reverse-dependency
index cache and a fresh session. The existing inventory and guard caches retain their normal
behavior. Candidate settings supply the infrastructure lanes, with CLI and OwnerConsole included
as whole-project checks. The candidate's main-side parent supplies the Git diff base.

Release, .NET 10.0.12, Windows x64, Intel Core i9-12900KF, `DOTNET_GCConserveMemory=7`.
Each recorded candidate was checked out
from Git objects in a private repository with `core.autocrlf=true`. Checkout, profiler startup,
settings load, and observation serialization are outside the reported measurement interval.
The changed-file input is the output of `git diff --name-only <main-side parent> <candidate>`.

| Candidate commit | Profiled session (ms) | Outcome | Main-side parent |
| --- | ---: | --- | --- |
| e86739bfa5875e54218538fa76821144266662a8 | 41061.31 | Abandoned, UnmappedTestClass: ConductorSelfRelaunchTests | 35a3c3162521806e581ce3e5e6ad0c09c75dd1e2 |
| 9ead607f5a9b4d35ba2d92db3e3ba4df01111655 | 125200.12 | Resolved | 97bae3993440576e54534b59c8d8fc50651425df |
| 21fa63ec5252791eca33e4ff874d721f55bb53e4 | 113505.10 | Resolved | 483af37a232ad2e366a43bbd176395c379e31abc |

The EventPipe run used dotnet-trace 10.0.750501 with
`collect --profile dotnet-sampled-thread-time --format Speedscope`.
Elapsed shares below sum nonoverlapping stopwatch intervals across all three sessions. The
snapshot interval includes file-version checks, membership rechecks, and fingerprint assembly.
Each candidate ran the indexed source-reader pass once. The additional project-reach pass went
through project closure only. The recorded changed files did not trigger a changed-test seed
indexing pass for the supplied whole-project checks.

| Phase | Elapsed share | Elapsed across cohort (ms) |
| --- | ---: | ---: |
| file reads and hashing | 1.32% | 3702.48 |
| parsing | 3.10% | 8661.13 |
| index assembly | 0.07% | 183.88 |
| closure walk | 0.10% | 278.63 |
| git reads | 0.22% | 606.84 |
| residual | 95.20% | 266333.57 |

Project closure accounts for 492.88 ms of residual elapsed time. The sampled thread-time
attribution below classifies the main selection thread's stack within `Transform`. EventPipe
estimates elapsed thread time from .NET stack samples. The percentages are those sample weights,
with one owning phase per stack and with no summing across worker threads. Stopwatch shares above
include waits and are measured independently.

**Guard semantic extraction** dominates the full selection session.

| Sampled path | Share of sampled session time |
| --- | ---: |
| Guard semantic extraction | 53.16% |
| Changed-test support scan | 15.24% |
| Guard graph evaluation | 8.97% |
| Class inventory | 5.65% |
| Selection augmentation | 4.81% |
| Guard fact hydration | 3.19% |
| Test syntax tree inventory | 2.77% |
| Plan creation | 0.34% |

`SourceReadingGuardTestClasses.Extract` accounts for about 73 seconds and 75 seconds of sampled
time in the two resolved sessions. Removing all five reader and Git phases would reduce the
cohort's profiled median from 113505.10 ms to 109857.32 ms, a 3.21% reduction.

## Scoped experiment

A scratch implementation partitioned the existing guard extractor into four file groups and
restored result order before graph evaluation. It used the unchanged extractor for each group,
which constructs a Roslyn compilation for each call. One unprofiled pair on `21fa63ec` used the
partitioned variant first and the serial reference second, in the same Release process with the
guard cache directory disabled and an empty reverse-dependency index at each session start.

| Variant | Session (ms) | Guard analysis (ms) | Outcome |
| --- | ---: | ---: | --- |
| Serial reference | 112023.27 | 83754.40 | Resolved, 22 lanes |
| Four file groups | 127654.20 | 58092.60 | Resolved, 22 lanes |

The experiment took 15.63 seconds longer over the session interval and was discarded. It measured
one candidate and compared outcome and lane count.

## Guard extraction

`SourceReadingGuardTestClasses.cs` owns guard semantic extraction. Its original extractor bound
each invocation, member access and explicit object creation in a tracked declaration. The
optimized extractor gathers possible member names from the candidate syntax and binds expressions
with one of those names, snapshot operation names or operator metadata spellings. It also binds
constructors and complex call targets. A lookup that is skipped contributes an empty invocation
target list in its original position, keeping the graph evaluator and stored fact shape compatible.

The extractor uses one Roslyn compilation for the candidate, with at most eight file analyses
in flight. It writes each result in input order and reports errors in that same order. A narrower
syntax walk gathers the declarations, and the expression walk records invocation text and flags
possible root and process seeds. All name filtering and work scheduling are invocation-local.
The next largest sampled path is the changed-test support scan in
`ImpactReplayChangedSupportReferenceScan.cs`.

Live selection calls `AcceptanceImpactSelectionReader.ReadLive`, which calls the shared
`AcceptanceImpactSelectionReader.Read` composition. `ImpactReplay` calls the same `Read`
method with cache bypass. The source guard analysis precedes that shared composition on both paths.
At CLI entry, `ImpactReplay.Read` selects `ScopedHistoryExecutionSource` for the default adapter.

## Matched session replays

The timing replay loads the candidate settings, creates a session in Enforce mode with the Git
diff above, passes the infrastructure lanes and both whole-project checks to `Transform`, then
reads `SelectionMilliseconds` from `Observe`. The interval includes Git diff reads, test
inventory and guard analysis, the initial index and any additional reach reads, and plan assembly.
Each invocation starts with fresh source-analysis stores with disk reuse disabled and an empty
reverse-dependency index. The frozen reader uses explicit cache bypass. The optimized session
uses the live reader from a cold index, as a fresh gate process does.

The unprofiled comparison ran one frozen and one optimized session per candidate, each in its
own Release process on the host above. Candidate files were already on disk from prior replays,
so filesystem state was warm. Process startup, collection before the session, checkout setup,
and settings load are outside the reported interval. A same-process pilot was excluded because
the process-wide parsed-root store can retain trees across invocations.

| Candidate | Frozen median (ms) | Optimized median (ms) | Both outcomes |
| --- | ---: | ---: | --- |
| e86739bf | 113380.29 | 61335.75 | Abandoned, UnmappedTestClass: ConductorSelfRelaunchTests |
| 9ead607f | 85763.43 | 72172.10 | Resolved, 22 lanes |
| 21fa63ec | 79512.82 | 57737.28 | Resolved, 22 lanes |
| Cohort median | 85763.43 | 61335.75 | |

The equally weighted cohort median fell by **28.48%**. This misses the 60% target. The
SHA-256 of each serialized selection record matched its paired run after setting
`SelectionMilliseconds` to zero. The record includes the selected and skipped classes,
lane dispositions, guard classes, support summaries, coverage, and fallback reason.

## Follow-up profile

The optimized build was sampled with the original EventPipe settings over all three candidates.
The main selection thread owns the running interval and waits for its file workers. Worker
thread samples do not add to that interval. The baseline below comes from the original
recorded profile. Its guard store could reuse facts. This follow-up disabled guard-store reuse,
as in the unprofiled comparison.

| Phase (sampled thread time) | Frozen share | Optimized share |
| --- | ---: | ---: |
| File reads and hashing | 1.32% | 2.15% |
| Parsing | 3.10% | 6.07% |
| Index assembly | 0.06% | 0.04% |
| Closure walk | 0.10% | 0.18% |
| Git reads | 0.22% | 0.40% |
| Residual | 95.20% | 91.16% |
| Guard semantic extraction (within residual) | 53.16% | 19.09% |
| Changed-test support scan (within residual) | 15.24% | 24.77% |
| Guard graph evaluation (within residual) | 8.97% | 21.68% |

Changed-test support scanning and guard graph evaluation account for 46.45% of optimized
session samples. Syntax descendant enumeration alone accounted for approximately 10.8 seconds
of sampled support time and 13.5 seconds of sampled guard graph time across this cohort.
Within those phases, `ImpactReplayChangedSupportReferrerClosure` construction accounted for
21.90 seconds of sampled time and `WholeTreeSourceReaderDetector.Read` for 28.02 seconds.

A diagnostic replay of `9ead607f` with the same filtered extractor and two file workers
took 60875.08 ms. The eight-worker run took 56396.77 ms. Both produced the same stable
selection record. These single-candidate runs are separate from the cohort medians.
