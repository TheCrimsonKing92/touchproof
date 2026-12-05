# Acceptance lease custody

| Concern | Dedicated SQLite coordination store | Tick-mediated claim |
| --- | --- | --- |
| Two contending hosts | A write transaction serializes the expiry check and insert. The goal ID primary key admits one holder per goal. | The tick must serialize requests and durably bind each grant to a single requester. A delayed acknowledgement can outlive the lease that produced it. |
| Expiry of a dead holder | A contender can reclaim an expired legacy lease in the claim transaction. Structured goal-evidence owners require matching journal recovery evidence. | The tick must apply the same expiry and journal recovery rules before granting a queued request. |
| Release | A holder or recovery caller deletes the row using the goal ID and exact owner. | The tick must process an owner-bound release request. A delayed release must leave any successor's lease intact. |
| No tick running | Hosts can claim and release directly through custody. | Requests wait for a tick to process them. |
| Host's 100 ms wait loop | An available lease can be acquired on the next attempt, subject to database lock and transaction time. | Each request waits for a tick to act, then for the host to observe the grant. The tick cadence adds latency to the host's polling interval. |

Use a dedicated SQLite coordination store. Direct claims and releases can progress without a tick or a request and acknowledgement protocol.

## Expand phase

`ReconcileSweepRemediationStore` continues to decide claim, replace, renew, read and release from `state.db`. The sidecar path appends `.acceptance-leases.sqlite` to the absolute state path, for example `state.db.acceptance-leases.sqlite`. The backup script's `*.db` selection continues to capture the authoritative database. Lease operations create the sidecar lazily and dispose each connection without pooling.

Custody takes the `state.db` write lock before the sidecar write lock. After each lease operation it copies the current owner and exact stored timestamp or deletes the shadow if the authoritative row is absent. It does this before committing `state.db`, so competing writers mirror in the same order as their authoritative writes. A failed shadow write emits `reconcile-acceptance-lease-shadow` telemetry. The authoritative transaction determines the operation's result.

An ambient write session can roll back after its shadow has been written. The next lease operation for that goal rewrites the shadow from authority under the same lock order. If a store-owned commit fails, the store rolls back and attempts that repair immediately after reacquiring the state write lock. A process exit between the two commits can also leave a stale shadow. All production lease decisions in this phase read `state.db`.

Backlog item `af0615f9` tracks the contract phase that transfers authority to the coordination store and removes the detached host's lease writes to `state.db`.
