# Technical Documentation

Reference for developers working inside the Equibles codebase. Pairs with [`../guide/`](../guide/README.md) (end-user install / usage / how-to / tutorials).

## Topics

- [Architecture](architecture.md) — modular-monolith composition, the shared `EquiblesFinancialDbContext` module system, repo → manager → host data flow.
- [Hosts](hosts.md) — the three host apps: `Equibles.Web` (MVC portal), `Equibles.Mcp.Server` (MCP transport), `Equibles.Worker.Host` (background scrapers).
- [Modules](modules.md) — index of the financial-domain modules (SEC, SEC Financial Facts, Holdings, Insider, Congress, FRED, Prices, FINRA, CFTC, CBOE, Government Contracts, FDA Catalysts) with data source, key entities, and scraper entry point per row.
- [MCP tools](mcp-tools.md) — catalog of the tools exposed by each module's `*.Mcp` project and the wiring path through `Equibles.Mcp` → `Equibles.Mcp.Server`.
- [Scrapers and integrations](scrapers.md) — `*.HostedService` worker pattern, `Equibles.Integrations.*` client pattern, rate limiting, retry, `ProcessedDataSet` / `ProcessedFiling` bookkeeping.
- [Web portal](web-portal.md) — `StocksController` tab pattern, `StockTabService`, DaisyUI v5 + Tailwind v4 + Vite, Razor partial conventions.
- [Migrations and database](migrations.md) — `Equibles.Migrations` design-time factory, ParadeDB extensions (`pgvector`, `pg_search`), how the `migrate` service and the Web host apply them.
- [Development](development.md) — Docker-first workflow, `dotnet csharpier` formatting, pre-commit hooks, single-test commands, CI gates (`ci.yml` / `functional.yml`).
- [SEC archive storage](sec-archive-storage.md) describes opt-in storage and notification recovery.
- [Revenue breakdown evidence](revenue-breakdown-evidence.md) describes experimental provenance
  and legacy projection.
- [ESEF retrieval recovery](esef-retrieval-recovery.md) — recovering empty report text within the existing conversion limit.
- [Operations](operations.md) — environment-variable catalog, embedding override, `CHECK_FOR_UPDATES`, auth modes, upgrading.
