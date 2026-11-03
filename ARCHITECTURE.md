# System design: railway reservation (conceptual scale-out)

```mermaid
flowchart TB
U[Web and mobile users] --> CDN[CDN + WAF + distributed rate limit]
CDN --> LB[Load balancer / virtual waiting room]
LB --> API[ASP.NET Core API replicas]
API --> CACHE[(Redis: schedules / train search cache)]
API --> SQL[(SQL Server: bookings + seat claims)]
API --> SIG[SignalR + Redis backplane]
SQL --> OUT[Transactional SQL outbox]
OUT --> WORK[Worker / durable queue]
WORK --> NOTIFY[Email, SMS / alerts]
API --> PAY[Verified payment provider webhook - future]
```

## Why 100,000 simultaneous customers is hard

100,000 connected sessions does not equal 100,000 committed ticket transactions per second. A railway rush sale has extreme hot spots: one train/class/date. SQL locking protects data but throughput is constrained by serialization on these hot spots. For credible capacity planning measure user actions per second, train popularity distribution, SQL lock wait, p95/p99 latency, retries, checkout conversion and background-job backlogs.

## Scalability phases

1. **Correctness and instrumentation:** baseline SQL deadlock monitoring, transaction p95, idempotency, real payment capture and reconciliation tests.
2. **Read scaling:** cache route/station catalog in Redis; invalidation on schedule changes; keep authoritative availability in SQL.
3. **Horizontal web scaling:** stateless API replicas, shared auth key ring, Redis SignalR backplane / Azure SignalR, proper load-balancer affinity and distributed rate limiting.
4. **Traffic shaping:** virtual waiting room / admission control with fair quotas; avoid accepting more booking transactions than inventory can safely process.
5. **Inventory sharding:** partition train/date/class/segment inventory across SQL partition sets or independent owners. Change algorithms with careful serializability proofs and concurrency tests.
6. **Durable payment workflow:** provider hosted checkout, verified signed webhooks, provider transaction ID uniqueness, atomic booking+payment state machine, reconciliation and idempotent refunds.
7. **Operations:** multi-region disaster recovery, SQL backups/restore tests, replica failover, OpenTelemetry, tracing, SLOs, blue/green rollouts, chaos testing and compliance.

## Current runnable path

Single .NET Core service, SQL Server transactional inventory, cookie auth, request throttling, SignalR groups, background outbox maintenance. Redis/SignalR scaleout is configurable but disabled by default. The system is a robust **learning and staging foundation**, not a benchmarked production deployment.
