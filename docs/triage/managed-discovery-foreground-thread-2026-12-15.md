# Infrastructure managed discovery shutdown

Gate `a8b7b6d4-0-20261216013819352` recorded an exit code of zero, a complete
JSON listing, and the host's foreground-thread shutdown notice on stdout. The
prior SOS capture for Developer task `3882ce86` found all 13 managed threads
marked as background. During the notice, the CLR finalizer thread was in the
`AssemblyTempRedirect` process-exit receipt write.

## Measurement

The baseline was `81c4bd11926610747521f3ed7b67bc91607ea898` with temporary
Stopwatch instrumentation. The driver started two concurrent 20-child loops
behind a shared start barrier. Each child used
`MtpTestRunnerScriptTests.LaunchManagedDiscovery` with
`--filter-class *MtpManagedFilterDiscoveryTests*`. The driver counted the
notice once per child across both streams and passed stdout through
`ValidateManagedDiscovery`. The two loops supplied concurrent discovery load.
Timing samples went to per-process side files after the measured work.

All source lines in the table refer to the baseline
`tests/Mcg.AgentOrchestrator.Infrastructure.Tests/AssemblyTempRedirect.cs`.
Times are in milliseconds across all 40 baseline children.

| Operation | Baseline line | Median | Mean | Maximum |
| --- | ---: | ---: | ---: | ---: |
| `ReleaseOwnedRoot` lease disposal | 684 | 0.46 | 0.73 | 4.29 |
| `ReleaseOwnedRoot` owned-tree delete | 685 | 1.66 | 1.64 | 2.48 |
| `ReleaseOwnedRoot` lease-file delete | 688 | 0.38 | 0.39 | 0.86 |
| `ReleaseOwnedRoot` stderr receipt | 707–709 | 1.99 | 2.36 | 15.63 |
| `CompleteProcessExitFallback` call | 97 | 0.21 | 0.21 | 0.30 |
| Whole `ProcessExit` handler | 94–98 | 5.60 | 6.01 | 19.47 |

The stderr receipt at `AssemblyTempRedirect.ReleaseOwnedRoot` lines 707–709
was the longest measured step by median, mean, and maximum. The
`TryWriteReceipt` measurement includes formatting and `Console.Error.WriteLine`.
It took longer than the owned-tree delete at line 685 in 34 of 40 children.

xUnit 3.2.2's `TestPlatformTestFramework.RunAsync` queues the notice after
`app.RunAsync()` returns and waits 1,000 ms before printing it if the process
is still alive. The entire temp-root `ProcessExit` handler topped out at
19.47 ms, about 2% of that delay. The timing batch captured only notice-free
exits. The SOS stack sample identifies where the finalizer was at one instant
during a notice-bearing run. The time spent in the receipt write during that
run remains unknown.
[xUnit 3.2.2 MTP entry point](https://github.com/xunit/xunit/blob/728c1dce012cd82193035dddfeaba184baaa88c6/src/common/MicrosoftTestingPlatform/TestPlatformTestFramework.cs#L296-L310)

## Before and after

| Revision and workload | Notice-bearing children / total | Stdout parsed | Temp-root setup receipts | Process-exit cleanup receipts |
| --- | ---: | ---: | ---: | ---: |
| Instrumented baseline, two concurrent 20-child loops | 0/40 | 40/40 | 40/40 | 40/40 |
| Candidate, two concurrent 20-child loops with instrumentation removed | 0/40 | 40/40 | 0/40 | 0/40 |
| Earlier uninstrumented baseline under CPU load | 2/129 | — | — | — |
| Candidate `47215b14`, manifest-filter discovery in the Conductor run | 1 observed / total unreported | 1 rejected stdout | — | — |
| Candidate, fresh `TMP` and `TEMP` directory probe | 0/1 | 1/1 | 0/1 | — |

The paired 40-child runs used the same launcher, filter, and concurrency. The
earlier CPU-load run and its SOS sample are recorded in Developer task
`3882ce86`'s result at 2026-12-16 03:12 UTC. The notice recurred after the fix
in a discovery child launched by
`MtpManagedFilterDiscoveryTests.ManifestFilters_TranslateAndKeepExclusionSemantics`
on `47215b14` (`finding-evidence-428ba8c6680869e5cf2b120e`). The fact can launch
several discovery children. The receipt identifies the failure and leaves
the total child count unreported. The focused rerun passed
(`finding-evidence-5a1e18c78b6f34739fdaadad`).

The fresh-directory probe listed the new regression fact and left the
directory empty on exit. The goal's isolated build artifacts contain the raw
samples and child output in `discovery-exit-3882ce86/baseline-timed/` and
`discovery-exit-3882ce86/candidate/`, and the probe result in
`discovery-exit-3882ce86/fresh-summary.txt`.

## Change

`AssemblyTempRedirect.Install` skips process temp-root setup when the host
receives the exact `--list-tests` argument. Discovery therefore acquires no
root lease and never registers the process-exit fallback that emits the
receipt. The SOS sample identifies a shutdown path discovery can avoid, and
the fresh-directory probe shows that listing works without the owned root.
Skipping setup removes both the sampled receipt path and the owned-tree
deletion. Releasing at session end would retain that setup and require a
release hook that also runs for discovery-only sessions. Hosts that run tests
still create owned roots, release them through the assembly fixture or
process-exit fallback, and reap abandoned roots on subsequent test runs.

The Infrastructure test assembly still registers these exit handlers during
discovery.

- `AssemblyRealWorkerProcessGuard.cs:17–33` can take a machine-wide process
  snapshot through `ProcessCommandLines.Snapshot` (line 115).
- `AssemblyDotnetBuildStorageRootIsolation.cs:51–56` deletes the process's
  build-storage state directory.
- `AssemblySourceReaderAnalysisCacheIsolation.cs:21–26` now takes the fallback
  path in discovery because there is no owned root. Its exit handler checks
  for the fallback cache directory and deletes it if present (lines 35–42).

The cause of the candidate recurrence remains undetermined. Measuring from
the return of `app.RunAsync()` through process exit, with each remaining
handler timed, would show where that time goes.
