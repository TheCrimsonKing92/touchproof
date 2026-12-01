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

The support scan now reuses the referrer closure's index for direct matches. The index records
the declaring syntax and semantic model with each reference. Direct matching reads the buckets
for changed-type names and restores source order within each class. The closure builds its type
and alias inventories from declaration syntax, without visiting method bodies for those inventories.

`WholeTreeSourceReaderDetector` uses the existing invocation text and process facts to decide
which declarations require a syntax walk. The directory check admits Unicode escapes and
non-ASCII spellings before applying the original syntax predicate. Git traversal examines
process seeds and follows recorded invocation targets. The graph reuses invocation nodes when
it reaches one body through multiple call paths. Guard extraction also reuses qualified target
IDs within one source file. All these data structures live for one analysis.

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

The unprofiled comparison uses one frozen and one optimized session per candidate, each in its
own Release process on the host above. The frozen runs preceded the final support and guard
changes. The optimized runs used the same checkout paths, runtime settings, and warm filesystem
conditions. Process startup, collection before the session, checkout setup, and settings load
are outside the reported interval. A same-process pilot was excluded because the process-wide
parsed-root store can retain trees across invocations.

| Candidate | Frozen median (ms) | Optimized median (ms) | Both outcomes |
| --- | ---: | ---: | --- |
| e86739bf | 95085.82 | 56398.42 | Abandoned, UnmappedTestClass: ConductorSelfRelaunchTests |
| 9ead607f | 115371.19 | 47741.24 | Resolved, 22 lanes |
| 21fa63ec | 75502.44 | 47705.03 | Resolved, 22 lanes |
| Cohort median | 95085.82 | 47741.24 | |

The equally weighted cohort median fell by **49.79%**. The 60% target requires a median no
greater than 38034.33 ms, leaving a 9706.92 ms gap in this comparison. The
SHA-256 of each serialized selection record matched its paired run after setting
`SelectionMilliseconds` to zero. The record includes the selected and skipped classes,
lane dispositions, guard classes, support summaries, coverage, and fallback reason.

## Profile after the support and graph cuts

The build at `d1570b7f0` was sampled with the original EventPipe settings over all three candidates.
The main selection thread owns the running interval and waits for its file workers. Worker
thread samples do not add to that interval. The frozen shares come from the original recorded
profile, which could reuse stored guard facts. The final sample disabled guard-store reuse, as
in the unprofiled comparison. The profiled selection times were 117227.68, 133088.94, and
93538.51 ms in candidate order. The timing comparison above uses the separate unprofiled runs.

| Phase (sampled thread time) | Frozen share | Optimized share |
| --- | ---: | ---: |
| File reads and hashing | 1.32% | 3.45% |
| Parsing | 3.10% | 4.13% |
| Index assembly | 0.06% | 0.05% |
| Closure walk | 0.10% | 0.14% |
| Git reads | 0.22% | 0.25% |
| Residual | 95.20% | 91.98% |
| Guard semantic extraction (within residual) | 53.16% | 29.12% |
| Changed-test support scan (within residual) | 15.24% | 17.07% |
| Guard graph evaluation (within residual) | 8.97% | 11.81% |
| Selection augmentation (within residual) | 4.81% | 15.16% |
| Class inventory (within residual) | 5.65% | 11.19% |

The intermediate profile after guard extraction alone put changed-test support scanning and
guard graph evaluation at 46.45% of samples. Syntax descendant enumeration accounted for about
10.8 seconds of sampled support time and 13.5 seconds of sampled guard graph time across that
cohort. Those two phases account for 28.88% of samples after the additional cuts.

Semantic binding remains the largest cost. `SemanticModel.GetSymbolInfo` accounts for 72.61
seconds of the 99.65 seconds of sampled guard extraction. Within the other phases,
`AcceptanceTestClassSourceCache.Extract` accounts for 36.51 seconds of sampled class inventory.
`AssemblyScanningGuardTestClasses` and `ImpactReplayDeclaredGuardSelection` account for 24.84
and 21.76 seconds of sampled selection augmentation. These three paths together account for
about 24.3% of the session samples.

## Assembly binding and declared guard inventory

`AssemblyScanningGuardTestClasses` now parses each unindexed project source directly for Roslyn
binding. This removes the focused-evidence hash and declaration-name index from that path.
Indexed test trees still supply the exact syntax used to locate the scan sites.
`ImpactReplayDeclaredGuardSelection` gathers class declarations and global aliases in one
declaration-only walk per syntax tree, preserving candidate order for ownership and diagnostics.
Both changes keep their working data within one selection invocation.

The frozen reference also retains the original assembly binding and declared guard inventory.
The same three checkouts were replayed in individual Release processes with the same settings
and empty reverse-dependency indexes. Each candidate had one unprofiled run per variant, optimized
first and frozen second. The replay order was `9ead607f`, `21fa63ec`, then `e86739bf`.
Candidate weights and timing boundaries are the same as in the earlier comparison.

| Candidate | Frozen median (ms) | Optimized median (ms) | Both outcomes |
| --- | ---: | ---: | --- |
| e86739bf | 77647.83 | 59182.00 | Abandoned, UnmappedTestClass: ConductorSelfRelaunchTests |
| 9ead607f | 79951.48 | 50703.47 | Resolved, 22 lanes |
| 21fa63ec | 71490.42 | 47161.83 | Resolved, 22 lanes |
| Cohort median | 77647.83 | 50703.47 | |

The fresh cohort median fell by **34.70%**. The target for this comparison is 31059.13 ms,
leaving a 19644.33 ms gap. The earlier 49.79% result used a separate timing run, whose frozen
median was 95085.82 ms. Each fresh pair produced the same stable selection record SHA-256,
including the unmapped-class fallback.

Separate EventPipe runs used the same sampling settings in a fresh process per candidate.
The profiled selection times were 46102.88, 46641.74, and 43200.24 ms in table order.
The shares below assign each sampled stack to one owning phase of the selection thread.
Subphases within the residual are shown separately.

| Sampled phase | Share at `d1570b7f0` | Share after guard inventory and assembly cuts |
| --- | ---: | ---: |
| Snapshot file reads and hashing | 3.45% | 5.08% |
| Index input parsing | 4.13% | 6.14% |
| Reverse-dependency index assembly | 0.05% | 0.06% |
| Dependency closure walk | 0.14% | 0.15% |
| Candidate Git reads | 0.25% | 0.41% |
| Residual selection work | 91.98% | 88.16% |
| Guard semantic extraction | 29.12% | 26.99% |
| Changed-test support scan | 17.07% | 9.88% |
| Guard graph evaluation | 11.81% | 11.95% |
| Selection augmentation | 15.16% | 10.82% |
| Class inventory | 11.19% | 13.91% |
| Test-source tree inventory | 3.83% | 12.33% |

Declared guards accounted for 0.07% of the latest samples, down from 6.36% in the preceding
profile. Assembly scanning accounted for 9.98%, up from 7.26%. Total sampled session time
differs between the profile runs. The unprofiled cohort above supplies the timing comparison.
Guard semantic binding remains the largest single cost. Class extraction through
`AcceptanceTestClassSourceCache.Extract` and tree construction through
`ImpactReplayTestSourceIndex` together accounted for 25.69% of sampled session time.

## Declaration walk and shared parse

The file-local inventory in `AcceptanceTestClassSourceScanner` walks compilation units,
namespaces, and type bodies once. It gathers class declarations, class-owned string constants,
and global usings in source order. `AcceptanceTestClassSourceScannerFactAncestry` uses the same
class list and inspects their method attributes. Executable bodies never enter the declaration walk.

Live selection and replay pass the same lane source paths to the class inventory and guard index.
On a cold extract, the scanner passes the parsed tree to `ImpactReplayTestSourceIndex`. The
guard index validates the tree's source version against the file's length and last-write time before
using it. Files with a changed version or a cached extract use the existing parsed-root reader.
The tree handoff belongs to the invocation. The extract store still retains only the same file-local
facts, with its existing lifetime and validation. Both producers still call
`AcceptanceImpactSelectionReader.Read` for shared selection composition.

The frozen reference keeps the original full-tree inventory walks, independent guard-index reads,
and uncached selection algorithm. Both variants use fresh source-analysis stores without disk
reuse, the same three checkouts, and an empty reverse-dependency index. Each timing starts a fresh
Release process and uses the session's reported `SelectionMilliseconds`. Candidate preparation,
process startup, settings loading, and receipt serialization fall outside that interval.

The unprofiled comparison ran five reference/current pairs per candidate, with the reference
first in every pair and the candidate order rotated between rounds. The same checkouts were
reused throughout, with no filesystem-cache flush. Each variant contributes 15 observations
to its cohort median. The ranges are the minimum and maximum reported times.

| Candidate | Reference median [range] (ms) | Current median [range] (ms) |
| --- | ---: | ---: |
| e86739bf | 76003.02 [67166.36, 113791.65] | 43531.30 [37395.69, 65946.86] |
| 9ead607f | 81132.10 [68384.18, 112472.32] | 43445.58 [37338.19, 84479.31] |
| 21fa63ec | 72874.17 [66495.89, 157813.77] | 41594.87 [39804.49, 53942.90] |
| Cohort | 76003.02 [66495.89, 157813.77] | 43445.58 [37338.19, 84479.31] |

The interleaved cohort median fell **42.84%**. A 60% reduction requires a median of at most
30401.21 ms, leaving a 13044.37 ms gap. All 15 pairs produced identical stable selection record
digests after zeroing `SelectionMilliseconds`. The `e86739bf` unmapped-class fallback and
the resolved selections of the other two candidates matched on every repetition.

| Candidate | Reference observations in round order (ms) | Current observations in round order (ms) |
| --- | --- | --- |
| e86739bf | 113791.65, 76003.02, 75916.53, 67166.36, 91159.81 | 65946.86, 39211.10, 43531.30, 37395.69, 43604.06 |
| 9ead607f | 112472.32, 107630.81, 71386.04, 68384.18, 81132.10 | 84479.31, 43445.58, 37338.19, 40498.88, 47542.57 |
| 21fa63ec | 157813.77, 70456.46, 72874.17, 81512.70, 66495.89 | 53942.90, 39804.49, 41594.87, 40128.51, 51535.55 |

A separate EventPipe capture used one fresh process per variant and candidate with the same
store settings. The profiler was `dotnet-trace` 10.0.750501 with
`--profile dotnet-sampled-thread-time --format Speedscope`. Each sampled interval on the
selection thread is attributed to one phase and weighted by its duration. The residual includes
all selection work outside the five named reader phases. Worker thread samples are excluded.

| Phase (declaration pass samples) | Reference share | Current share |
| --- | ---: | ---: |
| File reads and hashing | 1.35% | 2.13% |
| Parsing | 2.88% | 7.44% |
| Index assembly | 0.03% | 0.04% |
| Closure walk | 0.09% | 0.17% |
| Git reads | 0.27% | 0.62% |
| Residual | 95.38% | 89.61% |
| Guard semantic extraction (within residual) | 46.65% | 37.97% |
| Guard graph evaluation (within residual) | 11.18% | 19.53% |
| Class inventory (within residual) | 7.19% | 9.85% |
| Test-source tree inventory (within residual) | 10.64% | 0.23% |
| Changed-test support scan (within residual) | 11.40% | 9.63% |
| Selection augmentation (within residual) | 7.14% | 10.13% |

Across the three samples, class inventory and separate tree construction together decreased
from 58.24 s to 16.92 s of sampled time. Guard semantic extraction remained the largest phase.
Roslyn symbol binding accounted for 27.40% of the current samples, and Git argument traversal
through helpers in `WholeTreeSourceReaderDetector` accounted for 14.33%.

## Guard binding and graph reach

The guard extractor inventories checkout type names and aliases during its declaration walk.
Explicit named constructor expressions can only add a tracked edge when the type name or
alias appears in that inventory. Other constructor forms still use semantic lookup. Invocation
and member-access binding, constructor arguments, and the syntactic process-seed checks
retain their existing rules.

Whole-tree detection starts from methods that can reach a repository-root lookup. It evaluates
only directory or Git traversals that those methods can reach through the existing call graph.
The final reader set is still the intersection of root reach and traversal reach. Every Git
helper target is represented in the same graph, so argument binding still follows the full
helper chains of every candidate reader. The reach sets and type-name inventory live within
one analysis.

The final timing comparison repeated the same five-pair protocol on all three candidates.
It measured 30 fresh processes, 15 per variant. The data below include all observations.

| Candidate | Reference median [range] (ms) | Current median [range] (ms) |
| --- | ---: | ---: |
| e86739bf | 80587.47 [68321.92, 96343.32] | 39262.06 [34181.93, 45976.95] |
| 9ead607f | 95259.68 [69269.09, 113014.93] | 48154.27 [35346.13, 89561.06] |
| 21fa63ec | 89438.61 [68516.16, 149508.57] | 39315.86 [32720.31, 73103.42] |
| Cohort | 89438.61 [68321.92, 149508.57] | 40892.67 [32720.31, 89561.06] |

The final cohort median fell **54.28%**. A 60% reduction requires a median at or below
35775.44 ms, leaving a gap of 5117.23 ms. All 15 pairs matched the full stable selection record,
including the unmapped-class fallback. The stable digest for each candidate also matched
across all five repetitions.

| Candidate | Reference observations in round order (ms) | Current observations in round order (ms) |
| --- | --- | --- |
| e86739bf | 73896.60, 96096.13, 68321.92, 80587.47, 96343.32 | 39262.06, 34181.93, 45976.95, 36671.06, 40892.67 |
| 9ead607f | 86002.63, 69269.09, 105092.37, 95259.68, 113014.93 | 41877.75, 35346.13, 48154.27, 89561.06, 52073.86 |
| 21fa63ec | 84301.68, 112382.15, 68516.16, 149508.57, 89438.61 | 32720.31, 39315.86, 33458.75, 73103.42, 46458.46 |

The final profile compares the same three frozen reference traces with three new traces of the
full change. The aggregate weights on the selection thread were 326537.95 ms for the reference
and 109540.90 ms for the current code. The unprofiled observations above supply the median comparison.

| Phase (final sampled session) | Reference share | Current share |
| --- | ---: | ---: |
| File reads and hashing | 1.35% | 5.04% |
| Parsing | 2.88% | 10.75% |
| Index assembly | 0.03% | 0.04% |
| Closure walk | 0.09% | 0.18% |
| Git reads | 0.27% | 0.50% |
| Residual | 95.38% | 83.49% |
| Guard semantic extraction (within residual) | 46.65% | 39.98% |
| Guard graph evaluation (within residual) | 11.18% | 2.18% |
| Class inventory (within residual) | 7.19% | 12.40% |
| Test-source tree inventory (within residual) | 10.64% | 0.22% |
| Changed-test support scan (within residual) | 11.40% | 13.44% |
| Selection augmentation (within residual) | 7.14% | 12.35% |

Guard semantic extraction remains the largest sampled phase. Roslyn symbol binding accounts
for 29.54% of the final selection samples, and `SourceReaderFileFacts.Describe` accounts
for 5.72%. Git helper binding fell from 14.33% after the declaration pass to 0.07% after
the guard reach cut. The separate test-source tree inventory accounts for 0.22%.

The remaining parsing samples are inside `CSharpTestClassScanner.TryReadSourceSymbols` in
`TestClassDeclarationReader.cs`, which searches all declarations for each top-level candidate.
`SourceReaderFileFacts.Describe` separately traverses syntax for references and guard facts.
These two paths account for 16.47% of final samples. Reducing their internal work would preserve
the parse order and the first-failure receipt in `ReverseDependencyTestImpactReader.ParseSnapshot`.

## Single-pass declarations and guard facts

`CSharpTestClassScanner` identifies outer declarations from their body ranges in one sweep.
It checks nested bodies only at possible attribute brackets, and class-name-only callers
stop after gathering class names. The tokenizer counts line breaks as it consumes source.
`ReverseDependencyTestImpactReader` parses independent snapshot sources with up to eight
workers and publishes results in snapshot order, including the first parse failure and its
receipt.

`SourceReaderFileFacts.Describe` collects binding names, declaration shapes, guard declarations,
and assembly scan sites in one traversal. It hashes the same little-endian UTF-16 bytes as the
frozen reference. Guard extraction uses the collected declaration nodes and computes root and
process seeds while walking member expressions. A resolved method call already contributes its
direct member-access target. Delegate members and unresolved candidates still get a separate
lookup. [Roslyn 5.6.0 method-group symbol selection](https://github.com/dotnet/roslyn/blob/c0573ed0a7dc3e3b4d2e70da47f97cc51a35524f/src/Compilers/CSharp/Portable/Compilation/CSharpSemanticModel.cs#L3902-L3927)

The tests retain the pre-change token scanner and syntax-only guard facts from
`bb6f63c35badbd5c3639ccbd03acb258a2d91385`. The live session and replay still use
`AcceptanceImpactSelectionReader.Read` to compose selection. The new working data belongs to
one parse or extraction invocation.

The timing run used the same three recorded candidates, settings, and fresh Release processes.
Each of five rounds replayed each candidate against the frozen reference and then the current
implementation. Candidate order rotated by round. The cohort pools all 15 measurements per
implementation with equal candidate weight. Checkout and process preparation, profiling, and
observation serialization are outside the timed interval.

| Candidate | Frozen median [min, max] (ms) | Current median [min, max] (ms) |
| --- | ---: | ---: |
| e86739bf | 90999.97 [66595.07, 144474.24] | 29993.20 [28938.56, 64394.13] |
| 9ead607f | 71869.28 [66986.05, 128036.92] | 37801.62 [31928.39, 53565.78] |
| 21fa63ec | 76682.52 [67056.84, 133681.90] | 40340.76 [31482.68, 54942.52] |
| Cohort | 76682.52 [66595.07, 144474.24] | 39857.24 [28938.56, 64394.13] |

The median fell **48.02%** in this run. A 60% reduction requires 30673.01 ms or less.
The measured gap is **9184.23 ms**. All 15 pairs matched the complete stable selection
record with only `SelectionMilliseconds` excluded. The record was also stable across repeats
for each candidate, including the unmapped-class fallback on `e86739bf`.

| Candidate | Frozen observations in round order (ms) | Current observations in round order (ms) |
| --- | --- | --- |
| e86739bf | 144474.24, 91896.38, 90999.97, 72227.32, 66595.07 | 64394.13, 52575.78, 29993.20, 29627.60, 28938.56 |
| 9ead607f | 128036.92, 82197.14, 67278.04, 66986.05, 71869.28 | 53565.78, 37801.62, 31928.39, 33426.24, 42637.96 |
| 21fa63ec | 97171.39, 75569.08, 133681.90, 67056.84, 76682.52 | 39857.24, 40340.76, 54942.52, 31482.68, 42135.00 |

The separate EventPipe run captured one fresh process per variant and candidate. Each weighted
selection-thread interval belongs to one phase. The parsing phase includes time the selection
thread spends inside the parallel parsing loop, including waits. Off-thread parsing contributed
another 34943.65 ms of sampled thread time across the three current traces. Those samples can
overlap each other and the selection thread, so they are outside the share denominator.
The selection-thread sample weights totaled 224639.78 ms for the reference and 142833.68 ms
for the current implementation. The timing table comes from the separate unprofiled processes.

| Phase (single-pass declarations and guard facts) | Frozen share | Current share |
| --- | ---: | ---: |
| File reads and hashing | 2.06% | 3.23% |
| Parsing | 3.50% | 3.51% |
| Index assembly | 0.05% | 0.09% |
| Closure walk | 0.13% | 0.21% |
| Git reads | 0.33% | 0.69% |
| Residual | 93.94% | 92.26% |
| Guard semantic extraction (within residual) | 39.06% | 39.09% |
| Guard graph evaluation (within residual) | 12.27% | 2.93% |
| Class inventory (within residual) | 8.31% | 9.48% |
| Test-source tree inventory (within residual) | 7.07% | 0.43% |
| Changed-test support scan (within residual) | 15.47% | 18.34% |
| Selection augmentation (within residual) | 10.01% | 19.43% |

Guard semantic extraction remains the largest phase. The `Describe` stacks total
11103.36 ms of frozen sample weight and 5112.36 ms of current sample weight. Roslyn
symbol binding accounts for 34.54% of current samples. Assembly scan matching accounts
for 18.42% and changed-test support referrer indexing for 8.16%.
