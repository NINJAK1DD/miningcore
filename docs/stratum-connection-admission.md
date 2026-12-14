# Stratum connection admission

All internal Stratum listeners now apply bounded admission before creating a worker,
receive pipe, send queue or TLS session. A pool shares one policy across all its ports.
Reconnects therefore cannot continually reset their allowance for expensive startup
work. Already admitted connections keep their jobs and submission/accounting path.
This complements the [BLAKE2b difficulty budget](bitcoin-blake2b.md); it does not
replace that per-connection negotiation limit.

An admitted socket counts toward the connection limit while its worker context is
being initialized. The connection count is not an authorized-worker count: job
broadcasts and idle VarDiff passes skip starting and unauthorized workers. Pool
shutdown can still close those sockets. Unexpected setup or broadcast errors
remain errors; they are not classified as idle-worker evictions.

For Bitcoin, including direct-SOLO, merged mining and Bitcoin BLAKE2b, authorization
alone does not enable background assignments: the miner must also subscribe so it
receives its extranonce before a job notification. The first usable job uses the
same automatic difficulty limits as a subsequent broadcast. Miningcore derives
the Bitcoin job and its chain ceiling from the same template, including the
auxiliary target for merged mining. This does not override an explicit miner
difficulty or an incompatible configured floor. A rejected repeat
address validation, including an unavailable auxiliary-address validator, closes
eligibility for background work without assigning shares to the rejected identity.
An already-owned assignment can finish before the rejection reply. If teardown
has already claimed the connection, the pool does not need to send that reply.
These checks do not change the handling of an already accepted proof.

Handshake, Nexa, ProgPoW, Satoshicash, Equihash and Ergo also wait for both
authorization and subscription before broadcasting to a worker. An authorize-first
miner can still time out while waiting to subscribe. On Equihash and Ergo it gets
the authorization reply first, then its subscription reply with the extranonce,
then its first work.

On Kaspa, Ethereum V2, Equihash, Warthog and Xelis, the first job's automatic
difficulty is bounded against the selected template, not the chain difficulty
at socket connection. Explicit static assignments and configured minimums still
apply. An Ethereum V1 miner whose login was rejected must successfully log in
again before polling for work.

Alephium, CryptoNote, Conceal and Zano also bind each automatic assignment to
the template used to prepare the job, including polled work and retargets.
CryptoNote and Conceal return initial work in the login response. Zano V1
acknowledges login without issuing a job; the miner can poll for work.
Zano V2 sends difficulty before the initial job and before work that changes
difficulty. A new broadcast cannot interleave with that worker's response batch.
For these four families, a share reaching VarDiff after deauthorization or
transport shutdown no longer contributes a retarget sample. This does not undo
accepted share credit. When polled work is temporarily unavailable the server
returns an error and preserves the pending change for the next job.

## Policy and operator controls

`pools[].connectionAdmission` is optional. Omitting it, or individual properties,
uses these defaults. All limits are enabled; zero does not disable enforcement. For the IPv6 prefix, zero groups all IPv6 clients together.
Changes take effect on process restart. Each server instance starts only once and
snapshots its policy; restarting requires a new instance. One INFO line at pool
startup reports every effective limit, including defaults.

```json
"connectionAdmission": {
  "connectionsPerSecond": 100,
  "burst": 200,
  "maxConcurrentConnections": 4096,
  "maxPendingIdentities": 256,
  "connectionsPerSecondPerAddress": 2,
  "burstPerAddress": 32,
  "maxConcurrentConnectionsPerAddress": 256,
  "ipv6PrefixLength": 64,
  "maxTrackedAddresses": 32768,
  "idleExpirySeconds": 120,
  "startupTimeoutSeconds": 10
}
```

| Control | Meaning |
| --- | --- |
| `connectionsPerSecond`, `burst` | Continuously replenished pool token bucket; a transport admission costs one token, including a subsequent identity/header failure. |
| `maxConcurrentConnections` | Bounds all socket-owning dispatches, including TLS/PROXY startup and draining request handlers. |
| `maxPendingIdentities` | Additional pool-wide cap on trusted-proxy transports awaiting their first validated identity. Direct clients do not use this allowance. |
| `connectionsPerSecondPerAddress`, `burstPerAddress` | Second token bucket shared by reconnects from one normalized client IP. A successful identity admission costs one token. |
| `maxConcurrentConnectionsPerAddress` | Bounds simultaneously admitted dispatches for that IP; several miners may share it. |
| `ipv6PrefixLength` | IPv6 prefix used only for resource quotas; default 64, range 0–128. A value of 128 uses exact addresses. Pearl proof budgets use the same setting. |
| `maxTrackedAddresses` | Hard cap on active plus retained idle identities. Must cover `maxConcurrentConnections + burst + connectionsPerSecond * idleExpirySeconds`. New identities are refused when full; existing identities retain their allowances. |
| `idleExpirySeconds` | Retention after the last dispatch releases the identity. Must be at least `burstPerAddress / connectionsPerSecondPerAddress`. |
| `startupTimeoutSeconds` | Relative deadline covering TLS detection/handshake, optional PROXY header and the first complete JSON request. Partial bytes do not reset it. It stops before invoking the first handler. |

Rate/burst controls accept 1–100,000; concurrency and identity caps accept
1–1,000,000; idle expiry accepts 1–86,400 seconds; startup accepts 1–120 seconds.
These validation ceilings are not capacity recommendations. Size limits from load
measurements, memory headroom and the actual fleet's reconnect behavior.

The table sizing rule includes connections already alive at the start of the idle
retention window, a complete pool burst, and new admissions throughout that window.
The defaults require `4096 + 200 + 100 * 120 = 16296` entries and provide 32768,
leaving room for moderate tuning without resting directly against the validation boundary.
This remains a finite cap, and the dictionary allocates entries as identities arrive.
Raising the pool rate to 500/s requires at least 64296 entries with the other defaults.
Validation fails with an actionable sizing error if the table is too small. Some
combinations exceed the 1,000,000-entry ceiling: reduce rate, burst, concurrency or
retention instead of disabling the bound. This is conservative sizing for retained
identities, not a guarantee against scheduler stalls or distributed overload.

No rejection waits in an application queue, schedules a retry task, adds an IP ban,
or disconnects another miner. Rate tokens are not refunded on disconnect or failure.
Direct-address refusals happen before transport setup and do not spend pool tokens;
a known exhausted direct address cannot drain other addresses' startup allowance.
Trusted proxy transports spend a pool token before their deferred identity is known,
including when that later identity admission fails.
Unidentified transports also hold a pending-identity slot until valid identity
admission or final task cleanup. Successful identity admission releases only that
pending slot; pool concurrency remains owned until dispatch drains. A refused
pending slot does not consume a pool token. The default 256-slot pending cap prevents
slow proxy headers or TLS handshakes from occupying all 4096 pool slots. It can still
be exhausted by an attacker, blocking new proxy traffic until slots recover; enforce
connection and handshake limits on the trusted front-end as well. Size it for measured
proxy handshake latency and restart bursts, without blindly raising it to the pool cap.
Concurrency leases are released only after dispatch/request drain and task observer
cleanup, including setup failures. In-flight share persistence continues to its owned
outcome; there is no admission cancellation injected into an established handler.
Startup expiry, including TLS detection/authentication, is a counted completion and
never enters junk-ban or Error-level handling. A first request and deadline race has
one winner; an already completed startup cannot be cancelled by a queued deadline.
Policies and address tables are independent between pools in the same process.

Refill, retention and diagnostic suppression use `TimeProvider` monotonic timestamps,
not UTC or the pool's adjustable master clock. Idle state is kept in a bounded ordered
list with exactly one node per idle address. Each accept removes at most 16 expired
entries; one pool timer removes at most 256 per second even without traffic. Expiry
therefore occurs after the configured idle interval plus at most roughly
`ceil(maxTrackedAddresses / 256)` timer ticks under a fully idle table, subject to
scheduler delay. Active identities never expire. Rejections do not extend idle
retention, and expiry cannot restore tokens earlier than a complete natural refill.
State is process-local and intentionally resets on restart; separate processes need
an upstream aggregate policy if they share a protection boundary.

## NAT and proxy identity

Direct clients are keyed by the socket peer IP, with IPv4-mapped IPv6 normalized to
IPv4. Ports, usernames, worker names, passwords and JSON fields cannot create a new
identity. IPv6 addresses aggregate by the configured prefix (default /64), so
rotating host addresses within a subnet cannot reset quotas. IPv6 scope IDs do
not create additional quota buckets. Prefix aggregation applies only to resource
accounting; trusted proxy lists, endpoints, authorization and bans retain exact
addresses. A /128 restores the earlier exact-address accounting; narrower
prefixes suit larger delegated client networks but also group more miners.

For `tcpProxyProtocol.enable=true`, only a peer in `proxyAddresses` may assert an
address. The existing omitted/empty allowlist default trusts exactly IPv4/IPv6
localhost. Configure explicit proxy addresses and `mandatory=true` on dedicated
private listeners; restrict network access to those proxies. Trusting a proxy means
trusting its attribution for every client. Never allow a proxy to forward an
untrusted client's supplied PROXY line unchanged.

Each listener parses and normalizes its allowlist once before accepting connections,
storing it in an immutable lookup set. The enabled/mandatory flags are frozen too.
Accept-time transport classification and header processing share that same policy;
neither reparses or linearly scans configured strings per connection. Later configuration
mutation cannot widen trust or change header requirements. Invalid enabled trust lists
fail initialization and release the listener reservations. Restart to apply changes.

Trusted transports still consume the pool rate and concurrency allowance before
TLS or header processing. Their address allowance is deferred until the first
line establishes identity; the proxy itself is not charged for every forwarded
client. Only one complete, valid PROXY v1 header can change identity. Parsing checks
CRLF, the 107-byte wire limit, exact fields, TCP4/TCP6 address families, literal
addresses and decimal ports. Spoofed/untrusted or malformed headers close without
dispatching a request. Scoped IPv6 claims and ambiguous short/octal IPv4 forms are
rejected. `UNKNOWN` retains the transport peer identity. With optional headers, an
ordinary first JSON request likewise uses the peer identity. PROXY v2 is unsupported.
Existing TLS ordering is unchanged: if Miningcore handles TLS, the PROXY line is
inside that TLS stream; a cleartext PROXY preface before a TLS handshake is unsupported.

Existing client bans are checked against the normalized forwarded identity before
each request reaches the pool handler. A banned client therefore cannot resume
mining by reconnecting through a trusted proxy. Miningcore also rejects a banned
identity immediately after validating its trusted TCP4/TCP6 header, before charging
the address admission allowance or deserializing any following JSON. The header
alone is sufficient; the client cannot hold startup capacity until a request arrives.
The transport is checked again at that boundary and before every request, so an
intentional proxy transport ban also applies to established forwarded sessions.
See [Stratum ban attribution](stratum-ban-attribution.md) for automatic bans,
optional/headerless sessions, `UNKNOWN`, TLS setup and recovery.

Many legitimate miners behind NAT share one address allowance. Defaults permit 32
immediate startups, two more per second, and 256 simultaneously active miners on
one address. A larger NAT fleet needs larger address controls plus corresponding
pool capacity. During a simultaneous fleet restart, stagger reconnects with jitter
and allow time for refill. Do not repeatedly restart Miningcore to clear the limit.

A proxy multiplexing several miners onto one Stratum connection has one identity
and one connection allowance; it must not switch PROXY identities per request.
A proxy opening many connections without trustworthy original-IP attribution is
treated as one shared address. Give that deployment an appropriately sized policy
or a separate pool; do not trust arbitrary forwarded metadata to bypass the cap.

## Diagnostics and recovery

Prometheus exports:

| Metric | Labels / meaning |
| --- | --- |
| `miningcore_stratum_connections_admission_total` | `pool`, `reason`: `transport-admitted`, `identity-admitted`, `pool-rate`, `pool-concurrency`, `pending-identity-capacity`, `address-rate`, `address-concurrency`, `address-capacity`, `stopped`, `startup-timeout`, `peer-drain-timeout`. Transport and identity admissions are separate stages, not two connections; the two timeouts are later outcomes. `stopped` counts transport/identity attempts reaching the stopped controller, not connections refused by the kernel after the listener closes. |
| `miningcore_stratum_admission_active` | `pool`: dispatches still holding capacity, including drain. |
| `miningcore_stratum_admission_addresses` | `pool`: active and idle identities retained in the finite table. |
| `miningcore_stratum_admission_pending_identities` | `pool`: dispatches awaiting a trusted-proxy identity. |
| `miningcore_stratum_admission_max_address_active` | `pool`: largest current concurrent dispatch count for any one identity; no address label. |
| `miningcore_stratum_admission_limit` | `pool`, `limit`: the documented JSON control names above; configured values, zero after shutdown. |

Alert before refusals by dividing active dispatches by the `maxConcurrentConnections`
limit, pending identities by `maxPendingIdentities`, retained addresses by
`maxTrackedAddresses`, and maximum address occupancy by
`maxConcurrentConnectionsPerAddress` (match on `pool`, and exclude zero limits).
An identity reaching 80% of its concurrent cap generates a warning to check NAT/proxy
configuration and fleet sizing. Advisories and refusals have separate one-per-minute
pool warning budgets, so a busy shared address cannot suppress refusal summaries.
Neither category discloses the identity. High occupancy is an advisory, not proof
of proxy misconfiguration. Startup timeouts have a counter and Debug completion message.
On pool stop, limit gauges become zero. Occupancy remains truthful if accounting is
still draining; after the last lease exits, all occupancy gauges and retained identities
are cleared. Counters retain their process-lifetime totals.
Expected `stopped` refusals only increment the counter: they emit no warning and
do not consume the refusal warning budget during routine shutdown.

Both Prometheus packages require at least the reviewed 8.2.1 patch, which fixes
concurrent metric-family registration during scrapes. The API can expose `/metrics`
before pool startup registers its admission collectors. The regression exercises
default-registry self-metrics and concurrent registration/scraping in a disposable
process; admission tests also retain normal cross-fixture parallel scheduling.
See the [upstream 8.2.1 release](https://github.com/prometheus-net/prometheus-net/releases/tag/v8.2.1).
The ASP.NET exporter upgrade also includes deferred response-stream initialization
and allocation improvements; the [upstream comparison](https://github.com/prometheus-net/prometheus-net/compare/v8.1.0...v8.2.1)
records those changes. Real HTTP regressions exercise the production
`UseMetricServer(MetricsRoutePrefix)` overload with default-registry admission samples
on shared and dedicated listeners, checking content type, response protections and
route isolation. Existing custom-registry GET/HEAD and method-policy tests remain.

Labels contain only configured pool IDs and fixed outcomes, never client addresses,
connection IDs or worker data. Admission emits at most two warnings per pool per
monotonic minute (one refusal and one advisory), with a fixed reason and the number
of suppressed warnings in that category. Existing
[Stratum diagnostics](stratum-diagnostics.md) cover framing/TLS errors.
Before the first complete request takes ownership, a startup deadline, host shutdown
or financial fail-stop coinciding with a setup/parser failure wins completion and
never causes a junk ban. Debug diagnostics retain the failure category and completion
reason, without exception messages, stack traces or raw request data. Once a request
owns its handler, shutdown does not suppress a non-cancellation handler/parser or
teardown error. Task completion and the outer setup/teardown catch share this rule.

The connection CTS links the financial fail-stop token directly so it also cancels
TLS setup before the pipe/send tasks exist. Established handlers already received that
cancellation through send-task completion; the direct link removes a scheduling hop.
It does not release their admission/accounting ownership before handler drain.
The deadline callback registration is disposed before either CTS, waiting for an
in-flight callback before its target CTS can be disposed.

### After a miner closes its sending side

The five seconds start when a network read returns EOF, even if a request is
already executing synchronously. Dispatch signals cancellation and completes
the outgoing queue. A stalled sender, send timeout or queue overflow without
observed EOF does not start this timer. Five seconds is the built-in grace,
not a real-time scheduling guarantee.
A clean drain within five seconds retains the normal graceful TCP close. If dispatch is
still draining after that grace, it aborts the accepted socket and reports one Warn
`PeerDrainTimeout` for that server-generated connection ID. This is neither an idle
eviction nor a ban. Host shutdown and financial fail-stop have their own teardown
paths; an independent request failure is still reported as a failure.
An explicit server disconnect already claimed at expiry is not counted or warned as a
peer timeout. Once transport stopping is observed, no further buffered line is admitted.
A FIN is not a batch boundary: a complete buffered request may be admitted before
dispatch observes stopping. Already-admitted work finishes; receipt of bytes alone
does not guarantee that all pipelined shares will be processed.
After the deadline claims socket closure, an I/O or disposal failure at the network
write is treated as teardown, even if a separate network fault coincided with it.
This precedence does not apply to serialization, request handling or persistence.
Alert on increases in `miningcore_stratum_connections_admission_total` with
`reason="peer-drain-timeout"`; this counts expired socket drains, not rejected miners.

The socket deadline is **not** an accounting deadline. The handler still owns its
request and input until it returns. Dispatch observes its result and cancellation
callbacks before completing. The terminal callback unregisters the connection;
the server task observer then removes the tracked task and returns admission capacity.
A closed socket can therefore still count as active. No new miner gets that slot just
because the socket grace elapsed. There is no new operator setting.

The request-path audit identified the following boundaries:

| Request path | What can still own work after peer cancellation |
| --- | --- |
| Alephium, Equihash, Ergo, Handshake, Nexa, Progpow, Satoshicash, Warthog, Xelis | Address validation and share submission pass the request token into the manager. Daemon calls can observe cancellation; local share verification and the subsequent accounting receipt do not acquire a hard deadline from that token. |
| Conceal, Cryptonote; Ethereum V1/V2 | Address checks can be local. Submission passes the token to the job manager; synchronous proof processing, candidate handling and the shared publication path are not one interruptible network read. |
| Zano | After proof ownership, the manager awaits PostgreSQL reservation and daemon submission independently of peer cancellation. Allow a 25-second shutdown drain; the peer socket grace is unchanged. See [candidate reconciliation](zano-solo.md#work-withdrawal-and-candidate-reconciliation). |
| Beam; Kaspa | Beam calls its share processor synchronously; Kaspa passes cancellation into candidate submission and streaming RPC reads. Neither a synchronous proof check nor every RPC write/stream completion has a peer-level completion deadline. |
| Bitcoin and merged Bitcoin-family pools; BitcoinBlake2b | Assignment serialization, candidate submission and accepted-share publication have distinct lifetimes. Accepted work can deliberately use a token independent of the peer while completing its assignment or publishing its result. |
| Pearl | Proof slot admission is nonblocking and verification receives the request token. Candidate commit, worker commit and publication must still report the outcome of work already owned. |

Across these paths, the five-second network write timeout bounds an individual
write/flush, not a pool handler. In particular, `PublishShareAndAcknowledgeAsync`
waits for a share's persistence receipt before invoking its acknowledgement. Dropping
that wait on EOF would make admission capacity look available while the result was
still outstanding. The separate server shutdown deadline is not a per-peer deadline.

For verification, the disposable TCP test
`PeerEof_SocketGraceDoesNotEndAccountingOrReleaseCapacity` uses a controlled
persistence receipt. It checks a graceful FIN for prompt completion and socket
closure before the delayed receipt is released, then checks registration, task
tracking and admission through their separate release points. The receipt is a
test gate, not a live coin or payout transaction.
`BufferedRequest_DrainClockDoesNotDependOnHandlerYield` also checks queued lines and proof bytes;
`TlsDrain_PendingWriteDoesNotMaskTerminalOwner` exercises the serialized write and terminal
diagnostics. See the [test lab](../scripts/test-lab/README.md).

Firmware that reconnects after a refused `d=` authorization or difficulty change
may now see TCP EOF/reset before subscribe receives a reply. This is distinct from
a protocol authorization error: no Stratum retry response can be sent before a
connection is admitted. Back off with jitter; one default address token replenishes
every 500 ms, a full address burst in 16 seconds, and a full pool burst in two seconds.
Continuous competition can consume refilled tokens, so these are not guarantees
that a particular reconnect succeeds. Concurrency refusals recover when owned
dispatches finish; address-capacity refusals recover as idle entries expire.
Inspect the reason counter before changing limits. Fix repeated negotiation loops
or wrong mandatory-PROXY settings instead of treating every reset as a daemon fault.

## Design rationale and limits

A rate limit bounds repeated setup/job creation, but alone cannot bound slow or
retained connections. A concurrent limit bounds live work, but alone permits fast
reconnects to reuse capacity indefinitely. Both are applied without a queue. An
automatic ban-manager penalty was rejected for this policy: banning a shared IP
can eject healthy NAT miners, affect unrelated pools and amplify firmware retries.
Existing operator-configured junk/share bans remain separate and unchanged.

The algorithm comparison follows [Microsoft's rate-limiter guidance](https://learn.microsoft.com/en-us/aspnet/core/performance/rate-limit?view=aspnetcore-10.0#rate-limiter-algorithms).
Trust snapshots use [.NET's immutable FrozenSet](https://learn.microsoft.com/en-us/dotnet/api/system.collections.frozen.frozenset-1?view=net-10.0)
for allowlists constructed at startup and repeatedly queried during listener operation.
Finite defaults remain enabled on upgrade: making protection opt-in would preserve
the reconnect-amplification path for unchanged deployments, and rates alone cannot
bound retained established connections. Operators can raise the finite controls for
measured fleet needs; the startup summary, headroom gauges and upgrade notes make
those deployment limits explicit.
Identity handling follows the [HAProxy PROXY specification](https://github.com/haproxy/haproxy/blob/master/doc/proxy-protocol.txt),
including its trust and multiplexing constraints. Timing uses the
[.NET timestamp API](https://learn.microsoft.com/en-us/dotnet/api/system.timeprovider.gettimestamp?view=net-10.0).

This bounds application admission and reconnect work, not SYN floods, kernel TCP
state, aggregate bandwidth, all established-session request costs, or host-wide
CPU usage. A hostile shared address can compete with its legitimate miners for
new admissions; a distributed attacker can exhaust a pool's global allowance.
Upstream connection/network protection and per-protocol limits are still needed.

## Validation

`StratumAdmissionTests` uses the production accept loop and TCP dispatch to cover
sustained churn across two ports, concurrent connects, the default shared-address
startup burst, retained miners, independent pools, monotonic refill boundaries,
forward/backward wall-clock changes, bounded identity capacity, timer-driven idle
expiry, proxy trust/parsing, startup deadlines, setup failure, task-observer drain,
and already-owned share persistence after peer disconnect.

`RealListener_ReconnectChurn_MeasuresAndBoundsFreshWorkerJobs` uses the real BLAKE2b
pool and listener with a supplied job/RPC fixture. Each admitted connection
subscribes, spends all eight negotiation tokens, reads responses and disconnects.
Run it alone to avoid contaminating its process CPU/allocation measurements:

```sh
dotnet test src/Miningcore.Tests/Miningcore.Tests.csproj -c Release --filter FullyQualifiedName~RealListener_ReconnectChurn --logger 'console;verbosity=detailed'
dotnet test src/Miningcore.Tests/Miningcore.Tests.csproj -c Release --filter FullyQualifiedName~Miningcore.Tests.Stratum
```

The two policies compare a generous 1,000-connection allowance with an eight-startup
address burst using a frozen monotonic clock. This is a deterministic functional
comparison, not a production throughput benchmark or a measurement of an unpatched
binary. Each admitted session creates exactly nine worker jobs; 256 attempts must
produce 2,304 jobs versus 72. Both must retain zero connections/tasks after drain
and exactly one idle address entry. Measured CPU and allocated bytes include the
test client, runtime/JIT and server in the same process; peak dispatch count is
sampled and asserted retention is the stronger lifecycle check.

For server-process CPU and managed allocation measurements with a separate client:

```sh
python scripts/diagnostics/measure_stratum_churn.py
```

The script starts only the test fixture on an ephemeral loopback port, runs the
client outside the .NET process, verifies all replies/work counts, and closes both
processes. Server figures still include test-host/runtime overhead and JIT; they
are observations, not assertions of hardware-independent throughput.

Recorded 2026-09-18 on Windows with .NET 10.0.11, using that separate-client script:

| Policy | Attempts / admitted | Worker jobs | Server process CPU | Server managed allocation | Elapsed |
| --- | --- | ---: | ---: | ---: | ---: |
| Generous allowance | 256 / 256 | 2,304 | 1,688 ms | 81,111,992 bytes | 1,185 ms |
| Eight-startup address burst | 256 / 8 | 72 | 172 ms | 4,167,512 bytes | 291 ms |

Both runs sampled one peak dispatch, retained zero connections/tasks after drain,
and retained one idle address. The work reduction is deterministic; CPU and allocation
figures vary with the runtime, JIT and host load. This compares configured policies on
the fixed implementation, not an unpatched binary.

The documented lab's real Knots 29.4.1 and a disposable PostgreSQL 17 instance also
passed all nine selected daemon/accounting tests: all payout schemes, real exactly-once
PPS persistence, accepted-proof preservation after terminal publication failure,
VarDiff edge cases and accounting atomicity/idempotency. The temporary instance was
stopped after testing; existing lab services and databases were not changed.

Windows admission/configuration/accounting checks passed. The existing certificate
identity assertion is interfered with by the host's Avast TLS interception; security
software was not disabled. The same TLS assertion and selected listener suite passed
on the documented Ubuntu 22.04 WSL compatibility lab. This evidence does not certify
particular physical miner firmware or production network capacity.

Review hardening adds real-listener regressions for byte-exact and partial PROXY
headers, plain/TLS/TLS-auto startup expiry without bans or Error logs, the shared
pending-identity cap, shutdown telemetry with an owned handler still draining,
initialization failure and second-run reservation cleanup, and absent proxy configuration.
Further regressions freeze a 10,000-entry trust list, exercise trust/flag mutation
through actual TCP dispatch, protect live reservations on repeated runs, count stopped
refusals, preserve cancellation failure categories, and keep warning categories independent.
A valid five-entry policy with a test-seeded full ledger covers direct/proxy
`address-capacity` refusals, existing-identity preservation and expiry recovery. This
exercises the defensive guard without bypassing sizing validation in production.
The round-four Ubuntu 22.04 WSL listener/API/metrics/host/payout selection passes 542
tests on each of three runs, including TLS certificate identity. The corresponding
Windows selection passes 534 tests with five platform skips; the certificate identity
test is excluded there because of the documented Avast interception. Startup/parser
shutdown races are synchronized for both host shutdown and financial fail-stop;
separate regressions preserve errors from handlers that already own their requests.
The deterministic admission test also fills the default 4096-lease cap exactly. That
is controller coverage: the external-client measurement uses 256 serial reconnect
attempts and is not evidence of 4096 simultaneous live network clients.
