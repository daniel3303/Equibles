# Hosts

Three host applications compose the shared module assembly into runnable services. They share the same startup spine (see [Architecture](architecture.md)) and differ only in what they wire on top.

## Web — [`src/Equibles.Web`](../../src/Equibles.Web)

The MVC portal for browsing data in a browser.

- Entry: [`Program.cs`](../../src/Equibles.Web/Program.cs) (`public partial class Program`, `Main` → `ConfigureServices` → `Build` → `ApplyMigrationsAsync` → `ConfigurePipeline` → `RunAsync`). With `--migrate` it stops after migrating and exits, without serving; the compose `migrate` service runs it that way.
- Container: [`Dockerfile`](../../src/Equibles.Web/Dockerfile) — base image `dotnet/aspnet:10.0`, `EXPOSE 8080`. `docker-compose.yml` maps `8080:8080`.
- Razor + DaisyUI v5 + Tailwind v4 + Vite. Razor runtime compilation is on (`AddRazorRuntimeCompilation()`) so view edits don't require a rebuild in dev.
- `AddEquiblesSearch()` is wired only here — global search lives in the portal, not the MCP server or worker.
- `AddDataProtection().PersistKeysToFileSystem(/app/keys)` — the `web-keys` volume in `docker-compose.yml` makes anti-forgery / cookie keys survive container restarts.
- Auth scheme `EnvAuthHandler` (`src/Equibles.Web/Authentication/EnvAuthHandler.cs`) gates the portal when `AUTH_USERNAME` + `AUTH_PASSWORD` are set; absent settings = open access.
- Health endpoint `/healthz` is mapped anonymously so the compose health checks (`web` is a dependency of `worker`) succeed without auth.
- `ApplyMigrationsAsync` migrates before the host serves, unless `DatabaseMigrations__ApplyOnStartup=false`: then the host only checks, and exits when the database is behind. See [Migrations → Applying migrations](migrations.md#applying-migrations).

## MCP Server — [`src/Equibles.Mcp.Server`](../../src/Equibles.Mcp.Server)

The MCP transport exposing financial-domain tools to AI assistants.

- Entry: [`Program.cs`](../../src/Equibles.Mcp.Server/Program.cs) (`public partial class Program`).
- Container: [`Dockerfile`](../../src/Equibles.Mcp.Server/Dockerfile) — `dotnet/aspnet:10.0`, `EXPOSE 8080`. Compose maps `8081:8080` so the public endpoint is `http://localhost:8081/mcp`.
- `AddEquiblesMcp(mcp => …)` registers per-module tool sets.
- Current set: `mcp.AddHoldings()`, `AddInsiderTrading()`, `AddFred()`, `AddSec()`, `AddFinancialFacts()`, `AddCftc()`, `AddCboe()`, `AddCongress()`, `AddShortData()`, `AddStockPrices()`.
- Every module shipping a `.Mcp` project gets one of these `mcp.AddXxx()` calls.
- `ConfigurePipeline` mounts the MCP transport at `/mcp` via `app.MapMcp("/mcp")` and wraps that path in `ApiKeyMiddleware` (under `UseWhen`, so the rest of the app stays open for health checks).
- `IApiKeyValidator` resolves to `SimpleApiKeyValidator`, which reads `McpApiKey` from configuration. Empty / unset = auth disabled.
- Wires `Equibles.Sec.BusinessLogic.Search.RagManager` via `AutoWireServicesFrom<T>` so MCP SEC tools can run semantic search.
- Requires the `Embedding` config section to be bound to `EmbeddingConfig`; without it, `EmbeddingConfig.Enabled` is false and semantic search no-ops.
- Does **not** run migrations — the `mcp` compose service waits for the `migrate` service to succeed. It does not wait for `web`: it registers no messaging, so nothing `web` creates at startup is missing.

## Worker Host — [`src/Equibles.Worker.Host`](../../src/Equibles.Worker.Host)

The background-scraper host. Plain `Host.CreateApplicationBuilder` (not `WebApplication`) — no HTTP surface.

- Entry: [`Program.cs`](../../src/Equibles.Worker.Host/Program.cs) (top-level statements, not a partial class).
- Container: [`Dockerfile`](../../src/Equibles.Worker.Host/Dockerfile) — `dotnet/aspnet:10.0` (for shared runtime), `ENTRYPOINT ["dotnet", "Equibles.Worker.Host.dll"]`, no ports exposed. The image `HEALTHCHECK` runs [`worker-healthcheck.sh`](../../src/Equibles.Worker.Host/worker-healthcheck.sh).
- [`WorkerHeartbeatService`](../../src/Equibles.Worker.Host/WorkerHeartbeatService.cs) is registered first so it starts on the thread pool and writes `<pid> <counter>` to `/dev/shm/worker-heartbeat` every 15 seconds. `/dev/shm` is recreated on container restart, so a leftover counter cannot survive. A beat is skipped when the GC pause **delta** since the previous beat exceeds 80% of the interval, which stalls the counter during a GC death spiral. The probe compares that monotonic counter, not file mtime, so laptop sleep or `docker pause` does not look like a stall. After 20 unchanged 30-second probes (~10 minutes) it SIGKILLs the worker PID (never PID 1) and logs to stderr; Compose `init: true` and `restart: unless-stopped` then start a fresh container. A missing heartbeat never kills. This catches a process whose thread pool has stopped; a wedge that leaves the thread pool free while only one worker lane stalls will not stall the heartbeat.
- `AddMessaging(builder.Configuration)` configures MassTransit on the Postgres SQL transport (`UsingPostgres` + `AddSqlMessageScheduler`).
- OSS ships no transactional outbox — events publish directly via `IPublishEndpoint` after `SaveChanges`, so consumers must be idempotent.
- The transport connection comes from `ConnectionStrings__TransportConnection`.
- `MassTransit__RunMigration=true` makes the worker apply the transport schema on first run.
- One scraper-options bind per source.
- Current binds: `WorkerOptions`, `DocumentScraperOptions`, `FinraOptions` + `FinraScraperOptions`, `FredOptions` + `FredScraperOptions`, `FtdScraperOptions`, `FinancialFactsScraperOptions`, `EquiblesApiOptions` + `EquiblesPriceSyncOptions`, `CftcScraperOptions`, `CboeScraperOptions`.
- Each scraper reads its own section so per-source tuning never leaks across modules.
- Per-module `Add*Worker()` extensions register the `BackgroundService` workers from each `.HostedService` project.
- Current set: `AddSecWorker()`, `AddSecFinancialFactsWorker()`, `AddFinraWorker()`, `AddFredWorker()`, `AddEquiblesApiPriceWorker()`, `AddCftcWorker()`, `AddCboeWorker()`, `AddCongressWorker()`, `AddHoldingsWorker()`, `AddCommonStocksWorker()`, `AddFdaCatalystWorker()`, `AddGovernmentContractsWorker()`.
- `AddWorkerServices()` wires the cross-cutting worker plumbing (`SyncDateResolver`, etc.).
- Per `Directory.Build.props`, every `.HostedService` project shares the global usings `Microsoft.Extensions.{DependencyInjection,Hosting,Logging,Options}` + `Equibles.Data` + `Equibles.Core`.

## Optional Compose overrides

`docker-compose.embedding.yml` adds the bundled Ollama services and merges `Embedding__Enabled=true`, `Embedding__BaseUrl=http://embedding:11434`, and `Embedding__ModelName=qwen3-embedding:0.6b` into the existing `web`, `mcp`, and `worker` services. `docker-compose.stealth.yml` similarly adds CloakBrowser and merges its settings into `worker`. Both overrides reuse the one worker service, so enabling either or both cannot start duplicate scraper hosts against the same database.

## Shared startup sequence

Every host runs the same five steps described in [Architecture → Host composition](architecture.md#host-composition):

1. `PluginLoader.LoadAll()`
2. `AddEquiblesFinancialDbContext(... modules.AddAllModules().AddMessaging() ...)` (Worker calls `AddMessaging` separately as a service registration, not as a module — the module registration still happens via `AddAllModules()`)
3. `AddAllRepositories()`
4. `AutoWireServicesFrom<T>()` (once per assembly to wire)
5. Host-specific registrations

`AddMessaging()` is a service registration from `Equibles.Messaging` (an `IServiceCollection` extension), not an `IModuleConfiguration` — so `AddAllModules()` never discovers it. The Web and Worker hosts call `builder.Services.AddMessaging(...)` directly; the MCP host does not. The MassTransit transport tables it relies on are part of the shared migration snapshot (the `AddMassTransitOutbox` migration), applied with every other migration by the Web host's code, as the compose `migrate` service or at the Web host's start.
