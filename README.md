# RailFlow.Live — ASP.NET Core 10 + SQL Server railway booking demo

A runnable **independent railway reservation demonstration** with a responsive booking website, email/password accounts, station-to-station route search, class-specific prices, passenger details, temporary seat holds, idempotency, **segment-overlap protection in SQL Server**, demo payment confirmation, live SignalR changes, booking history, outbox and a maintenance worker.

> **Read this before deployment:** RailFlow is a functional **reference application**, not a certified, production-ready public railway ticketing provider. It uses synthetic train schedules and prices, and simulated payments. It is NOT connected to IRCTC or another rail operator, issues NO official tickets and must not advertise otherwise. Load capacity of 100,000 active buyers has not been measured or validated. Follow `PRODUCTION_CHECKLIST.md` before real usage.

## Directory layout

- `Program.cs` — API gateway, cookie authentication, antiforgery, rate limiting, SignalR
- `Models/Contracts.cs` — API request/response contracts
- `Services/RailRepository.cs` — SQL Server repository with transactions and cross-instance `sp_getapplock`
- `Services/MaintenanceWorker.cs` — expired holds and SQL outbox demo consumer
- `Services/RailHub.cs` — per-train/date real-time subscriptions
- `Database/schema.sql` — idempotent setup and synthetic test inventory
- `wwwroot/` — working responsive search/book/pay-demo/history UI
- `deploy/docker-compose.yml` — development/demo container setup (not a production topology)
- `LoadTests/` — k6 search scenario
- `ARCHITECTURE.md` — system-design explanation and scale-out roadmap
- `PRODUCTION_CHECKLIST.md` — deployment gates and limitations

## Requirements

- .NET SDK **10** (or build the provided Dockerfile)
- SQL Server 2022 or compatible instance (Windows authentication or SQL login)
- Optional Redis, required when scaling live SignalR beyond one node
- Modern browser + external CDN access (Bootstrap and SignalR browser library currently use CDNs)

## Local Visual Studio / CLI setup

1. Open `Database/schema.sql` in SSMS and execute it on **your SQL Server instance**. It creates the `RailFlow` database and sample data.
2. Copy `appsettings.json` to `appsettings.Development.json` and place your connection string there, for example:

```json
{
  "ConnectionStrings": {
    "RailFlow": "Server=localhost;Database=RailFlow;User Id=sa;Password=YOUR_REAL_PASSWORD;Encrypt=False;TrustServerCertificate=True;"
  }
}
```

Alternatively, prefer `dotnet user-secrets init` and `dotnet user-secrets set "ConnectionStrings:RailFlow" "Server=localhost;Database=RailFlow;User Id=sa;Password=...;Encrypt=False;TrustServerCertificate=True;"`.

3. From project root: `dotnet restore` and `dotnet run --environment Development --urls http://localhost:5080`
4. Open `http://localhost:5080`. Register an account, search CSMT → PUNE, hold seats, confirm **simulated** payment, and inspect history. Open two browser sessions to see availability changes.
5. Test readiness: `http://localhost:5080/health/ready`.

**Windows SQL login:** `Server=localhost;Database=RailFlow;User Id=sa;Password=...;Encrypt=False;TrustServerCertificate=True;`. Keep your actual password out of version control. Be sure SQL authentication is enabled.

### Docker demo

- Copy `deploy/.env.example` to `deploy/.env`; set strong `MSSQL_SA_PASSWORD`.
- From `deploy/` run `docker compose up --build -d`.
- **Initialize schema** manually against the SQL Server container or via SSMS connecting to `localhost:1433`, using `Database/schema.sql`. Database initialization is deliberately NOT an API web-request side effect.
- Put a TLS termination proxy in front and use HTTPS. Secure session cookies in Production **will not authenticate over plain HTTP**. Compose binds ports only to `127.0.0.1` on the deployment host.

### API reference

- `GET /api/csrf` → `{token}`; send token in `RequestVerificationToken` header on mutating calls.
- `POST /api/register`, `POST /api/login`, `POST /api/logout`, `GET /api/me`.
- `GET /api/stations`; `GET /api/search?from=1&to=3&date=YYYY-MM-DD`.
- `POST /api/bookings/hold` (authenticated): `{serviceId,travelDate,fromStop,toStop,travelClass,passengers:[{fullName,age,gender}],idempotencyKey}`.
- `POST /api/bookings/{guid}/pay-demo` (authenticated): `{simulateSuccess:true}`.
- `GET /api/bookings`, `GET /api/bookings/{guid}`.
- `GET /health/live`, `GET /health/ready`, SignalR `/hubs/rail`.

## Booking correctness

- Fare is computed server-side against `ServiceClasses`, never trusted from the browser.
- For each train + service-date + travel class, SQL `sp_getapplock` serializes seat assignment across application instances. Within that transaction the query rejects overlapping **confirmed** or unexpired **held** segment claims.
- A seat **can** be used by different passengers on non-overlapping segments, for instance A→B and B→C.
- SQL unique indexes enforce account email, booking idempotency key per user, booking reference, and provider payment ID uniqueness. Reservations for *overlapping segments* are protected by locking and transaction logic rather than by a simple `(SeatId,Date)` unique index.
- Confirmation locks the booking row, checks hold expiry, writes a simulated payment, confirms seat claims, and inserts an outbox event **in one database transaction**.
- Expiry is checked when selecting inventory even if the background maintenance worker is delayed.

### Known reference limits

- A per train/date/class `sp_getapplock` keeps correctness simple but may bottleneck heavily contended inventory. Scale to sharded/per-seat inventory and careful atomic allocation only after proving correctness with stress tests.
- Trains are assumed to operate daily. Stop times are illustrative (overnight arrival dates are not computed).
- Booking is not tied to official seat quotas, waitlist, RAC, concessions, fare/tax rules, refund rules, PNR, identity checks, or operator integrations.
- SQL outbox consumer currently **logs event delivery**; no email, SMS or external message-broker dispatch.
- Redis is optional and not in the single-server development path. Per-node rate limiting is not a distributed abuse defense.
- Authentication is cookie-based with anti-CSRF and basic throttling, not a full customer identity platform (MFA, email verification, account recovery, fraud detection are not implemented).
- No real payment is implemented, and no bank, card, UPI, or provider credentials are accepted.
- No automated integration tests run in this environment; tests and compilation must be performed on your machine/CI before deployment.

## Credentials and production safety

Use ASP.NET Core Secret Manager for local secrets, environment variables or a managed secrets service in deployment. Never expose SQL Server directly to the public internet. Enable enforced TLS, database backups with restore rehearsals, audit logs, fraud controls, and monitoring before accepting customers.
