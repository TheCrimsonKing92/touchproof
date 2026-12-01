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
one candidate and compared outcome and lane count. Optimizing the measured dominant computation
directly requires scope for `SourceReadingGuardTestClasses.cs`. The next largest sampled path is
the changed-test support scan in `ImpactReplayChangedSupportReferenceScan.cs`.

Live selection calls `AcceptanceImpactSelectionReader.Read` from `ReadLive`. Impact replay
calls the same `Read` method with cache bypass. The source guard analysis precedes that shared
composition on both paths.
