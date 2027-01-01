# Migrations and Database

Every entity in the codebase lives in one shared EF Core migrations history at [`src/Equibles.Migrations`](../../src/Equibles.Migrations). The compose `migrate` service applies them, or the Web host at startup where there is none; new migrations are produced via `dotnet ef` against a design-time factory that wires every module by hand.

## Project layout

- [`Equibles.Migrations.csproj`](../../src/Equibles.Migrations/Equibles.Migrations.csproj) — references **every** `Equibles.*.Data` project plus `Equibles.Messaging`.
- The snapshot has to know about every module's entities, so the migrations assembly references them all.
- [`DesignTimeDbContextFactory.cs`](../../src/Equibles.Migrations/DesignTimeDbContextFactory.cs) — `IDesignTimeDbContextFactory<EquiblesFinancialDbContext>` that EF tooling invokes for `dotnet ef ...`.
- [`designsettings.json`](../../src/Equibles.Migrations/designsettings.json) — connection string the design-time factory reads.
- Default: `Host=localhost;Port=5432;Database=equibles;Username=equibles;Password=equibles`.
- Override the default locally with `designsettings.Development.json` (gitignored).
- [`Migrations/`](../../src/Equibles.Migrations/Migrations) — generated `<timestamp>_<Name>.cs` files plus the `EquiblesDbContextModelSnapshot.cs`.

## Design-time factory

`DesignTimeDbContextFactory.CreateDbContext`:

- Reads `designsettings.json` (+ optional `.Development.json`) for the connection string.
- Builds `DbContextOptions<EquiblesFinancialDbContext>` with `UseNpgsql(connectionString, … UseVector().UseParadeDb().UseQuerySplittingBehavior(SplitQuery).MigrationsAssembly(thisAssembly))` and `UseLazyLoadingProxies()`.
- Instantiates **every** `IModuleConfiguration` by hand into a `IModuleConfiguration[]` and passes it to the `EquiblesFinancialDbContext` constructor.

The explicit array is the key difference vs runtime hosts. Hosts use `AddAllModules()` reflection, but reflection only finds assemblies the runtime has already loaded — and `dotnet ef` doesn't load arbitrary `Equibles.*` assemblies during scaffolding. Listing modules by hand guarantees the migrations snapshot sees every entity declared anywhere in the repo. Forgetting to add a new module to this list is the most common cause of "missing table" errors after a fresh migration.

## Adding a migration

From the repo root:

```bash
dotnet ef migrations add <Name> \
  --project src/Equibles.Migrations \
  --startup-project src/Equibles.Migrations
```

- `--startup-project` points at `Equibles.Migrations` itself (not one of the host apps) — the design-time factory has everything EF needs and avoids dragging host-specific DI in.
- Name format: `PascalCase` describing the change, e.g. `AddProcessedFiling`, `WidenInsiderTransactionUniqueIndexForMultiTxPerFiling`.
- A new `Equibles.<Module>.Data` project doesn't appear in migrations until it's added to both `Equibles.Migrations.csproj` (`<ProjectReference>`) and `DesignTimeDbContextFactory.modules`.
- Both edits land in the same PR as the new module.
- Inspect the generated `.cs` before committing.
- `Up`/`Down` are inferred from the snapshot diff and occasionally produce noisier changes than intended (column reorders, index rebuilds) — rewrite if needed.

## Applying migrations

`DatabaseMigrator` in [`src/Equibles.Web/DatabaseMigrations`](../../src/Equibles.Web/DatabaseMigrations) applies them, in one of two places:

- **Docker Compose** — the `migrate` service runs the web image with `--migrate`: it migrates, never opens a port, and exits with 0, or with 1 on any failure. `web`, `mcp` and `worker` depend on it with `service_completed_successfully`, which has no time limit, so the length of a migration cannot fail a deployment and a failing migration always does.
- **Without the compose file** — the Web host migrates before it serves. Its container answers no health probe until then, so a migration longer than the image's 10-minute start period reads as an unhealthy container. Run `dotnet Equibles.Web.dll --migrate` as a step of its own to avoid that.

| Setting | Default | Description |
|---|---|---|
| `DatabaseMigrations__ApplyOnStartup` | `true` | Whether the Web host migrates at startup. The compose file sets `false`; the host then only looks for pending migrations and exits with a message naming them when it finds any. |
| `DatabaseMigrations__CommandTimeoutSeconds` | none with `--migrate`, `3600` at Web startup | How long one statement may run; `0` is no limit. In the compose file it is `MIGRATION_COMMAND_TIMEOUT_SECONDS`. |

What a run does, in order:

- Takes a PostgreSQL advisory lock on a connection of its own and keeps it to the end, so two migrators never run at once. The second waits, then finds nothing pending. EF's own lock on its history table ends with each transaction, and leaves out statements marked `suppressTransaction`.
- Ends the database sessions of an interrupted migrator. PostgreSQL finishes a running statement after its client is gone, and a retry must not run it a second time beside the first.
- Refuses a database whose `pg_search` is newer than the image's, naming the image to use.
- Looks for indexes that a pending migration builds with `Npgsql:CreatedConcurrently` and that already exist, since the migration would fail on the taken name. An invalid one that nobody is building is what an interrupted build leaves behind, and is dropped. One that another session is building, or that is valid, is never dropped: the run stops with a message naming the index and the migration.
- Applies the pending migrations, logging each as it starts and ends, and then gives new columns their planner statistics.

A lost connection to a server that is starting is retried for a minute. Any other failure ends the run; run it again and it resumes at the first migration not recorded.

- The Worker and MCP hosts never migrate the EF model.
- The MassTransit transport's schema is not part of the EF migrations. `web` and `worker` create it when they start (`MassTransit__RunMigration=true`), which is why `worker` also waits for `web` to be healthy.
- Migrations apply additively. There's no down-migration path in production — `Down` exists in the file but only the unapplied `Up` set is ever applied.

### Migrations that can be interrupted

A statement with `suppressTransaction` first commits everything before it in the same migration. When such a statement is interrupted, the migration runs again from its beginning, so what stands before it must accept being repeated (`ADD COLUMN IF NOT EXISTS`, not `AddColumn`), and a raw `CREATE INDEX CONCURRENTLY` must first drop its own invalid leftover.

## Postgres extensions

The initial migration declares two extensions, both required:

- `vector` — pgvector; stores SEC chunk embeddings on `Chunk.Embedding` (`vector` column).
- Disabled embedding (`EmbeddingConfig.Enabled=false`) leaves the column null, but the extension is still required because the column type references it.
- `pg_search` — ParadeDB BM25; powers full-text search over SEC chunk content via a BM25 index.
- Declared via the EF annotation `Npgsql:PostgresExtension:pg_search` plus the index method override (`NpgsqlIndexBuilderExtensions.HasMethod(..., "bm25")`).

Both extensions ship out-of-the-box in the `paradedb/paradedb:0.26.3-pg18` Docker image used by `db` in `docker-compose.yml`. On a non-ParadeDB Postgres install, `MigrateAsync` will fail at `CREATE EXTENSION pg_search` with a clear error.

The `Equibles.ParadeDB.EntityFrameworkCore` package provides the `UseParadeDb()` extension that wires the BM25 method into the Npgsql provider's index DSL.

## BM25 indexes

The SEC `Chunk` table carries a BM25 index over `(Id, Content, DocumentType, DocumentId, Ticker, ReportingDate)`:

- Declared on the [`Chunk`](../../src/Equibles.Sec.Data/Models/Chunks/Chunk.cs) entity with the `[Bm25Index(...)]` attribute from `Equibles.ParadeDB.EntityFrameworkCore`; a field's tokenizer options sit on the property with `[Bm25Text(...)]` (the `Ticker` field uses the `raw` tokenizer with `Fast = true`, so a class-share ticker such as `BRK-B` stays one token for exact filters).
- `RagSearchTools` queries it for vector-free keyword search; `SearchDocument(searchMode: "exact")` performs in-document literal search.
- First creation is slow (multi-minute on a fully-populated table); subsequent migrations that touch the index incur the same cost.

## `NULLS NOT DISTINCT` unique indexes

Several unique indexes use the Postgres 15+ `NULLS NOT DISTINCT` behaviour so `NULL` values count as duplicates for uniqueness:

```csharp
NpgsqlIndexBuilderExtensions.AreNullsDistinct(
    b.HasIndex("CommonStockId", "InstitutionalHolderId", "ReportDate", "ShareType", "OptionType"),
    false);
```

Without this, `OptionType=NULL` rows wouldn't conflict with each other, and the import pipeline would happily insert duplicate "no option" 13F holdings. The fluent index is declared in the owning module's `IModuleConfiguration.ConfigureEntities` (`HoldingsModuleConfiguration` for the index above), not in the entity attribute (Postgres index syntax doesn't have an `[Index]` analogue for this flag).

## Migration history

The snapshot is the source of truth for the entire EF model. New migrations should never edit existing migration files — instead, add a new `<timestamp>_<Name>` migration that adjusts the schema and re-generates the snapshot.

The one exception is an edit that leaves the resulting schema identical and only makes a retry safe: a new migration cannot help there, because the failing one blocks every migration after it, and installs that applied it never run it again. `AddHoldingValueSourceAndPendingIndex` and `AddFinancialFactSource` were edited this way, from `AddColumn` to `ADD COLUMN IF NOT EXISTS` with the same type and default.

`Migrations/EquiblesDbContextModelSnapshot.cs` and `<Name>.Designer.cs` are generated. Hand edits get overwritten on the next `dotnet ef migrations add`.

## Common errors

- **`PendingModelChanges` at host startup** — a module's `IModuleConfiguration` is in the runtime model but not in the migration snapshot.
- Most common cause: forgetting `AddMessaging()` in a host that calls `AddAllModules()`; see [Architecture → Host composition](architecture.md#host-composition) for the explicit-call requirement.
- **"relation does not exist" after adding a new module** — the new module's `Equibles.<Module>.Data` was not added to `Equibles.Migrations.csproj` and `DesignTimeDbContextFactory`.
- Fix: make both edits, then run `dotnet ef migrations add`.
- **`CREATE EXTENSION "pg_search" does not exist`** — running against vanilla Postgres instead of ParadeDB. Use the `paradedb/paradedb` Docker image (see `docker-compose.yml`).
- **Migration timeout** — only a Web host that migrates at startup has a default limit, one hour for each statement. Raise it with `DatabaseMigrations__CommandTimeoutSeconds` (`0` for none), or run the host with `--migrate` first, which has none.
