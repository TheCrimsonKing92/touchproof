# Acceptance lease custody

| Concern | Dedicated SQLite coordination store | Tick-mediated claim |
| --- | --- | --- |
| Two contending hosts | A write transaction serializes the expiry check and insert. The goal ID primary key admits one holder per goal. | The tick must serialize requests and durably bind each grant to a single requester. A delayed acknowledgement can outlive the lease that produced it. |
| Expiry of a dead holder | A contender can reclaim an expired legacy lease in the claim transaction. Structured goal-evidence owners require matching journal recovery evidence. | The tick must apply the same expiry and journal recovery rules before granting a queued request. |
| Release | A holder or recovery caller deletes the row using the goal ID and exact owner. | The tick must process an owner-bound release request. A delayed release must leave any successor's lease intact. |
| No tick running | Hosts can claim and release directly through custody. | Requests wait for a tick to process them. |
| Host's 100 ms wait loop | An available lease can be acquired on the next attempt, subject to database lock and transaction time. | Each request waits for a tick to act, then for the host to observe the grant. The tick cadence adds latency to the host's polling interval. |

Use a dedicated SQLite coordination store. Direct claims and releases can progress without a tick or a request and acknowledgement protocol.

## Contract phase

The dedicated SQLite sidecar is the source of truth for acceptance-lease custody. `ReconcileSweepRemediationStore` uses it for claims, replacements, renewals, reads and releases. The sidecar path appends `.acceptance-leases.sqlite` to the absolute state database path. Lease writes create the file lazily, and each operation disposes its connection without pooling.

Each lease mutation commits in a serialized sidecar transaction independent of any ambient state transaction. The `state.db` lease table is inert and has no readers or writers. Detached build hosts acquire, hold and release custody through the sidecar. The conductor tick applies the hosts' journals to `state.db` separately.

Stop and drain all expand-phase processes before starting a contract-phase build. Existing sidecar rows carry forward as custody records. A goal with no sidecar row has no lease. Expired legacy rows can be reclaimed by a contender, and `goal-evidence:v1:` owners require the existing journal recovery path.

When making an offline state copy for `decision-snapshot`, include `state.db.acceptance-leases.sqlite` alongside `state.db` if present so the snapshot includes custody. A backup restricted to `*.db` omits the sidecar.
