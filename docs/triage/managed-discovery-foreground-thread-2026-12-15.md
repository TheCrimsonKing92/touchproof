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

## Discovery exit work (69805b46)

The baseline was `566288bc6f589d57d16ed7504be1ff4c0c9296c8` with goal 05355597
landed. The candidate was that revision with the discovery policy and its
call sites and test. The uninstrumented Infrastructure test DLL SHA-256 values
were `6d2685711aeb632b32b72b00f144b9585f59ccdaee47b32a650369606769e9ef` for
the baseline and `6c04a2e1687642c80e28bbef0341281f725c7a383e609b3889f5f8d3935ae774`
for the candidate. The evidence archive includes the candidate source hashes.

Both batches ran on Windows build 26300 with an Intel Core i9-12900KF
(24 logical processors), .NET SDK 10.0.103, and xUnit 3.2.2. Two concurrent
100-child loops shared a start barrier. Each called
`MtpTestRunnerScriptTests.LaunchManagedDiscovery` with
`--filter-class *MtpManagedFilterDiscoveryTests*` and sent the result to
`ValidateManagedDiscovery`. The driver counted the notice once per child
across stdout and stderr. The baseline ran from 11:31:16 to 11:37:44 UTC
on December 16, 2026, before the source edits. The candidate ran from
11:39:10 to 11:43:50 UTC on the same host and with the same launch procedure.

Temporary probes in disposable DLL copies wrote per-child side files. Each
operation used `Stopwatch.GetTimestamp()` at entry and return. In xUnit's
MTP runner, the return marker ran immediately after the continuation
retrieved the result of `app.RunAsync()`, before xUnit queued its notice
callback. The probe bracketed `GetSystemTimePreciseAsFileTime` with stopwatch
samples. The parent read the kernel exit timestamp from the discovery
child's signaled process handle using `GetProcessTimes` and mapped it to
that stopwatch clock. The widest calibration bracket was 0.246 ms on the
baseline and 1.577 ms on the candidate.
[xUnit MTP runner](https://github.com/xunit/xunit/blob/728c1dce012cd82193035dddfeaba184baaa88c6/src/common/MicrosoftTestingPlatform/TestPlatformTestFramework.cs#L296-L310)
[Windows process timestamps](https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-getprocesstimes)

Times are milliseconds. The p99 uses nearest rank. The same probe locations
were present in both batches, and unset operation slots counted as zero
invocations. The two snapshots take place before the shutdown interval.

| Operation | Baseline n | Median | p99 | Max | Candidate n and disposition | Median | p99 | Max |
| --- | ---: | ---: | ---: | ---: | --- | ---: | ---: | ---: |
| Real-worker field-initializer snapshot | 200 | 7.043 | 18.444 | 23.931 | 0/200, skipped by `DiscoveryExitHandlerPolicy` | N/A | N/A | N/A |
| Real-worker `Install` snapshot | 200 | 28.818 | 57.493 | 160.751 | 0/200, skipped by `DiscoveryExitHandlerPolicy` | N/A | N/A | N/A |
| Real-worker `ProcessExit` handler | 200 | 7.992 | 12.062 | 12.839 | 0/200, skipped by `DiscoveryExitHandlerPolicy` | N/A | N/A | N/A |
| Build-storage `ProcessExit` handler | 200 | 1.018 | 178.463 | 3075.972 | 0/200, skipped by `DiscoveryExitHandlerPolicy` | N/A | N/A | N/A |
| Source-reader-cache `ProcessExit` handler | 200 | 0.216 | 0.509 | 0.629 | 0/200, skipped by `DiscoveryExitHandlerPolicy` | N/A | N/A | N/A |
| Temp-root `ProcessExit` fallback from 05355597 | 0 | N/A | N/A | N/A | 0/200, skipped by the existing discovery gate | N/A | N/A | N/A |
| `RunAsync` return to process exit | 200 | 22.176 | 202.585 | 3105.494 | 200 | 8.755 | 47.213 | 106.831 |

The build-storage handler dominated the three slowest baseline exits. It
spent 3075.972 ms in its recursive state-directory cleanup for child
`1-028`, which took 3105.494 ms to exit and emitted the notice. In the
baseline child at the p99 rank, the three handlers consumed 188.722 ms of
the 202.585 ms shutdown interval. The new policy skipped those handlers
and both startup snapshots in every candidate child.

| Revision | Attempts | Notice-bearing children | Valid JSON listings | Harness or launch failures |
| --- | ---: | ---: | ---: | ---: |
| Baseline | 200 | 1/200 | 199/200 | 0 |
| Candidate | 200 | 0/200 | 200/200 | 0 |

The baseline notice followed the JSON on stdout. The validator rejected
that child's output while the launcher reported exit code 0. The sample
remains in both the timing and notice counts. Setup included a driver
startup retry to copy the native SQLite runtime and a separate two-child
baseline smoke run with two valid listings.

The before/after directory census covered the shared profiling `TEMP` and
`TMP`, including `mcg-assembly-owned-roots-*`, `mdi-*`, `scope-cache-*`,
and `mcg-orchestrator-tests/source-reader-analysis`. The baseline had two
matching directories before and after the loops. The candidate had one
pre-existing matching directory before and after. Both added lists were
empty. The build-storage discovery guard also returns before claiming a
fixture root, including its temporary fallback.

### Reproducing the batches

The isolated goal artifacts contain `discovery-exit-69805b46.zip` with the
400 child records, the rejected baseline stdout, the directory censuses,
and the disposable probe recipe. Its SHA-256 is
`461a307c87fb854d8351aff4031c28dadd83bd2ed4523c9c02a81b61aa4eb436`.
Extract the recipe into the worktree's `.scratch/discovery-exit-69805b46`
directory. Run this sequence against the baseline, then against the
candidate with the two `baseline` arguments and the summary argument
changed to `candidate`. Use fresh result directories for each repetition.

```powershell
$profile = Join-Path (Get-Location) '.scratch/discovery-exit-69805b46'
& "$profile/Initialize-DiscoveryProfile.ps1"
$env:PATH = "$env:ProgramFiles\dotnet;$env:PATH"
& ./scripts/Invoke-WorkerBuildDiagnostic.ps1 build tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj '-v:q' '-nologo' "-p:McgIsolatedArtifactsPath=$profile/artifacts"
& "$profile/Invoke-DiscoveryProfile.ps1" baseline 100 baseline
& "$profile/Summarize-DiscoveryProfile.ps1" baseline
```
