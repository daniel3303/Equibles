# Operations

Running and maintaining a self-hosted Equibles deployment. Configuration catalog, compose profiles, upgrading, monitoring, and storage.

## Configuration loading

- Every host (Web, MCP, Worker) reads configuration in this order, later sources overriding earlier ones: `appsettings.json` → `appsettings.<Env>.json` → environment variables.
- `docker-compose.yml` passes the values from your `.env` file (via `${VAR:-default}` substitution) into each service as environment variables.
- The typical operator never edits `appsettings.json` directly.
- Nested settings use the double-underscore form: `Sec__ContactEmail` becomes `Sec:ContactEmail` in the .NET config tree; array entries use a numeric segment: `Worker__TickersToSync__0`.

## Required

| Variable | Why | Where it's read |
|---|---|---|
| `SEC_CONTACT_EMAIL` | SEC EDGAR's fair-access policy requires a contact email in the User-Agent header. Without it, EDGAR requests get rate-limited or blocked entirely. | Web + Worker hosts (`Sec__ContactEmail`). |

`docker compose up` will start without it, but every SEC scraper cycle will fail and log errors. Set it before the first deploy.

## Optional API keys

| Variable | Source | Effect when unset |
|---|---|---|
| `Finra__ClientId` + `Finra__ClientSecret` | [FINRA API Console](https://gateway.finra.org/app/api-console) | The FINRA short-volume / short-interest scrapers skip gracefully. Fails-to-deliver still works (it's SEC-sourced). |
| `Fred__ApiKey` | [fred.stlouisfed.org](https://fred.stlouisfed.org/docs/api/api_key.html) | The FRED economic-indicator scraper skips gracefully. |
| `MCP_API_KEY` | Self-generated | MCP server is open access (no `Authorization: Bearer` required). |

## Authentication

| Variable | Effect |
|---|---|
| `AUTH_USERNAME` + `AUTH_PASSWORD` | When both are set, the Web portal requires login. When either is empty, the portal is open. |
| `MCP_API_KEY` | When set, MCP requires `Authorization: Bearer <key>`. When empty, MCP is open. |

- Auth is environment-driven on purpose — credentials never live in the repo or in the database.
- `/healthz` on the Web host stays anonymous so Docker Compose health checks still pass when auth is enabled.
- Data-protection keys persist to `/app/keys` (the `web-keys` named volume) so the auth cookie survives container restarts.

## Worker tuning

| Variable | Default | Effect |
|---|---|---|
| `Worker__MinSyncDate` | `2020-01-01` | Earliest date scrapers will fetch from on a fresh install. Set as far back as `2000-01-01` for full history, or to a recent date for a faster first run. Ignored once the DB has data — subsequent runs resume from `max(date) + 1`. |
| `Worker__TickersToSync__N` (array) | unset → all tickers | Restrict every scraper to a list of tickers. Each entry as a separate env var: `Worker__TickersToSync__0=AAPL`, `Worker__TickersToSync__1=MSFT`, etc. |
| `ClassDistributionReview__Enabled` | `false` | Set `ClassDistributionReview__Enabled=true` in `.env` to check up to eight payments against SEC filings after a successful daily year-end refresh for departed filers. The worker can reclassify confirmed payments as shares. A missing or invalid value leaves the review off. Profile and year-end refreshes continue either way. |
| `PrintedMoneyScaleCheck__Enabled` | `true` | The worker records whether the units European reports print agree with the scale of their money tags. It reads stored reports only and changes no figure. Set it to `false` to turn the check off. |
| `PrintedMoneyScaleCheck__PerShareEnabled` | `false` | Opt into recording printed per-share observations in the same worker and batch budget. Requires the money check to be enabled. It changes no reported amount. |
| `Sec__MaxResponseMegabytes` | `256` | Ceiling on a buffered SEC EDGAR response, in MiB. A missing, invalid, or non-positive value keeps 256. Lower it on memory-constrained hosts so a runaway response cannot exhaust the process. |

## Per-scraper tuning

Each scraper has its own option section. All scraper option binds live in [`src/Equibles.Worker.Host/Program.cs`](../../src/Equibles.Worker.Host/Program.cs). The most useful keys:

| Section | Purpose |
|---|---|
| `Finra` | FINRA API credentials (`Finra__ClientId`, `Finra__ClientSecret`). |
| `FinraScraper` | FINRA worker cadence + filtering. |
| `Fred` | FRED API key (`Fred__ApiKey`). |
| `FredScraper` | FRED worker cadence + series-list filtering. |
| `FtdScraper` | SEC Fails-To-Deliver worker cadence. |
| `FinancialFactsScraper` | XBRL fact ingestion cadence. |
| `FinancialFactsPersistence` | `InsertBatchSize` (default `1000`): rows per `FinancialFact` upsert for both the Company Facts importer and the dimensional-fact extractor. Peak memory scales with it; lower it (e.g. `FinancialFactsPersistence__InsertBatchSize=250`) on memory-constrained hosts. |
| `XbrlFactsExtraction` | `BatchSize` (default `100`): captured envelopes per batch of the facts sweep. `CoverEvidenceReplayPerCycle` (default `0`, off): stored reports whose cover is read again each cycle for its share-class evidence. `ArchivedReportsPerCycle` (default `0`, off): archived reports of departed SEC filers whose facts are read each cycle. See [Scrapers](scrapers.md). |
| `EquiblesPriceSync` | Price sync cadence from the Equibles account (`SleepIntervalHours`). |
| `CftcScraper` | CFTC COT worker cadence + contract subset. |
| `CboeScraper` | CBOE worker cadence. |
| `FdaCatalystScraper` | FDA advisory-committee calendar worker cadence + source calendar URL. |
| `DocumentScraper` | SEC document download cadence + concurrency. |
| `Worker` | Cross-cutting: `MinSyncDate`, `TickersToSync`. |

Read the matching `<Module>.HostedService/Configuration/<Module>ScraperOptions.cs` for the exact keys each section supports — they vary by source and don't share a common schema.

## Import recovery

- Company Facts reserves an attempt before parsing and database persistence. Interrupted attempts back off from one hour to one day; only a completed import advances the success checkpoint. Lower `FinancialFactsPersistence__InsertBatchSize` if the host still cannot finish a batch.
- CUSIP discoveries retain old/new identifiers in `HoldingsCusipRescan`. The worker scans retained SEC archives, checkpoints each completed archive, and queues affected managers through the ordered filing recovery path. Quarterly import markers remain intact; the unpublished filing window uses the existing realtime replay.
- Pending identity scans: `SELECT count(*) FROM "HoldingsCusipRescan" WHERE "CompletedAt" IS NULL;`. Completed scans can still have pending imports: `SELECT count(*) FROM "HoldingsImportFailure" WHERE "ResolvedAt" IS NULL;`.
- Legacy `__rescan-pending__` requests have no saved CUSIPs and still require one conservative full replay. Recovery remains recurring reconciliation; an empty queue is not a reason to remove it.

## Embedding override (opt-in)

Vector embeddings power semantic search over SEC documents. Disabled by default to keep the base install lean.

```bash
docker compose -f docker-compose.yml -f docker-compose.embedding.yml up
```

The override adds two services and configures the existing web, worker, and MCP hosts:

| Service | Image | Role |
|---|---|---|
| `embedding` | `ollama/ollama` | Ollama runtime on port `11434`. |
| `embedding-pull` | `ollama/ollama` | One-shot init container that runs `ollama pull qwen3-embedding:0.6b` after `embedding` becomes healthy. |
| `worker` | Equibles worker image | The existing scraper host, with `Embedding__Enabled=true` + the Qwen3-Embedding-0.6B endpoint. |
| `mcp` | Equibles MCP image | The existing MCP server, configured to embed semantic-search queries through the same endpoint. |
| `web` | Equibles web image | The existing web portal, configured to use the same semantic-search endpoint. |

Embedding-related variables (override only if running Ollama elsewhere):

| Variable | Default |
|---|---|
| `Embedding__Enabled` | `false` (or `true` with the embedding override) |
| `Embedding__Provider` | `Ollama` (`/api/embed`); set `OpenAI` for a `/v1/embeddings` server (vLLM / TEI / OpenAI) |
| `Embedding__BaseUrl` | `http://localhost:11434` (`http://embedding:11434` with the bundled override) |
| `Embedding__ModelName` | `qwen3-embedding:0.6b` |
| `Embedding__ApiKey` | — (bearer token, if the server requires one) |
| `Embedding__BatchSize` | `10` |

`Provider` selects the request shape only — the bundled override runs Ollama (no GPU required). For high-throughput bulk embedding, point `Provider=OpenAI` at a continuously-batching server such as vLLM or Text-Embeddings-Inference; see `docs/guide/how-to-use-external-embedding-endpoint.md`.

The MCP server's `RagManager` reads the same `EmbeddingConfig` binding for query-time embedding; the worker reads it for chunk-time embedding. Without both bound to a working endpoint, `RagSearchTools` returns empty results.

## Logging

| Variable | Default | Levels |
|---|---|---|
| `MINIMUM_LOG_LEVEL` | `Warning` | `Verbose`, `Debug`, `Information`, `Warning`, `Error`, `Fatal` |

Bumping to `Information` is useful for diagnosing slow scraper cycles; `Debug` is firehose-level.

## Update notifications

| Variable | Default | Effect |
|---|---|---|
| `CHECK_FOR_UPDATES` | `true` | The Web portal polls GitHub Releases on a schedule and shows a banner when a newer version is available. Set to `false` to disable the check entirely (recommended for air-gapped deploys). |

## Compose services

| Service | Image | Ports | Role |
|---|---|---|---|
| `db` | `paradedb/paradedb:0.26.3-pg18` (override with `PARADEDB_IMAGE`) | `5432:5432` | Postgres + pgvector + pg_search. Required. |
| `migrate` | built from `src/Equibles.Web/Dockerfile` | — | Applies pending migrations and exits (`--migrate`). Everything below waits for it to succeed. |
| `web` | built from `src/Equibles.Web/Dockerfile` | `8080:8080` | Web portal. Refuses to start on a database that is behind its code. |
| `mcp` | built from `src/Equibles.Mcp.Server/Dockerfile` | `8081:8080` | MCP transport at `/mcp`. |
| `worker` | built from `src/Equibles.Worker.Host/Dockerfile` | — | Background scrapers. Also waits for `web` to be healthy, because `web` creates the message transport's schema at startup. Runs with `init: true` and `restart: unless-stopped`; the image health probe restarts a confirmed heartbeat stall. |
| `embedding` (embedding override) | `ollama/ollama:latest` | `11434:11434` | Ollama for embeddings. |
| `embedding-pull` (embedding override) | `ollama/ollama:latest` | — | Pulls the Qwen3-Embedding-0.6B model once and exits. |
| `cloakbrowser` (stealth override) | digest-pinned `cloakhq/cloakbrowser` | internal only | Optional stealth browser reached by the existing worker. |

Both optional files extend the service named `worker`; neither defines another worker. To enable both capabilities, merge both overrides:

```bash
docker compose -f docker-compose.yml -f docker-compose.embedding.yml -f docker-compose.stealth.yml up
```

After upgrading from the retired profile-based layout, run `docker compose down --remove-orphans` once before starting the new stack so its old `worker-embedding` or `worker-stealth` container cannot keep running.

## Upgrading

```bash
git pull
docker compose up -d --build --remove-orphans
```

- Compose removes the previous `web`, `mcp` and `worker` containers, runs the `migrate` service for as long as its migrations take, and starts the new ones once it has succeeded. A failing migration makes the command fail and leaves them stopped. See [Migrations](migrations.md#applying-migrations) for details.
- To keep the previous version serving meanwhile, run `docker compose build` and `docker compose run --rm migrate` before `docker compose up -d --remove-orphans`. The old code then runs against the changing schema, which is safe for the data but can put errors in its logs and pages. See the [upgrade guide](../guide/how-to-upgrade.md).
- `docker compose up -d --no-deps web` skips the migrate service, so `web` checks for itself and exits when migrations are pending.
- Include any optional `-f docker-compose.<capability>.yml` arguments in upgrade commands so `--remove-orphans` preserves those services.
- BM25 / pgvector indexes can take minutes, a backfill of a large table more than an hour. No statement has a time limit unless you set `MIGRATION_COMMAND_TIMEOUT_SECONDS`.
- Read [`CHANGELOG.md`](../../CHANGELOG.md) before a major version bump — breaking changes (rare) get a callout there.
- The Web portal's update banner (when `CHECK_FOR_UPDATES=true`) tells you when a newer release is available.

## Volumes

Named volumes survive container rebuilds:

| Volume | Mounted at | Holds |
|---|---|---|
| `db-data` | `/var/lib/postgresql` on `db` | Everything — your data. |
| `web-keys` | `/app/keys` on `web` | Data-protection keys for auth cookies + anti-forgery. |
| `ollama-data` (embedding override) | `/root/.ollama` on `embedding` | The downloaded Qwen3-Embedding-0.6B model (~640 MB). |

A `docker compose down` keeps these volumes. `docker compose down -v` deletes them — only use when you want to wipe the database.

## Backups

- Snapshot the `db-data` volume with your usual Postgres tooling: `docker compose exec db pg_dump -U postgres equibles | gzip > equibles-$(date +%F).sql.gz`.
- Restoring is the reverse: `gunzip -c equibles-….sql.gz | docker compose exec -T db psql -U postgres equibles`.
- The other volumes (`web-keys`, `ollama-data`) are regenerable.
  - Losing `web-keys` invalidates outstanding auth cookies (users have to log in again).
  - Losing `ollama-data` means re-downloading the embedding model.

## Monitoring

- **Status dashboard** at `~/Status` on the Web host — recent worker errors, per-domain row counts, version banner.
- The dashboard reads from the `Error` table that every scraper writes to via `ErrorReporter` (see [Scrapers → Error reporting](scrapers.md#error-reporting)).
- **Health check** at `~/healthz` on the Web host — anonymous; Compose uses it as `web`'s health probe. The start period is one minute in `docker-compose.yml`, where `web` never migrates, and ten in the image, for installs where it does.
- **Worker heartbeat** — the worker writes `<pid> <counter>` to `/dev/shm/worker-heartbeat` every 15 seconds. The image health probe treats a missing file as unhealthy without killing. If the same PID keeps the same counter for about 10 minutes, the probe logs to stderr and SIGKILLs that PID (never PID 1). Compose runs the worker with `init: true` and `restart: unless-stopped`, so Docker starts a new container after that kill. `db`, `web`, and `mcp` also use `restart: unless-stopped` so a host reboot brings the stack back; `migrate` stays `restart: "no"`. `WORKER_HEALTHCHECK_STALE_PROBES` overrides the consecutive-probe threshold for tests and tuning and is unset by default.
- **Migration progress** — `docker compose logs -f migrate` names each migration as it starts and ends.
- **Container logs** — `docker compose logs -f <service>`. Logs honor `MINIMUM_LOG_LEVEL`.
- **Postgres metrics** — standard Postgres tooling (`pg_stat_*` views) against the `db` service.

## Air-gapped deploys

- Set `CHECK_FOR_UPDATES=false` to stop the GitHub Releases poll.
- Do not apply the embedding override unless your network can reach the upstream Ollama image and the Qwen3-Embedding-0.6B model. Pre-pulling and saving via `docker image save` works.
- Most scrapers will simply error if their upstream is unreachable — those errors land on the Status dashboard, not the container's stderr alone.

## Common operational issues

- **Migration takes a long time on first boot** — expected; BM25 + pgvector indexes build during the first run of the `migrate` service. `docker compose logs -f migrate` names the migration it is in; let it finish.
- **`migrate` exited with an error** — nothing else was started. Read `docker compose logs migrate`, fix the cause and run `docker compose up -d` again: it resumes at the migration that failed.
- **`web` exits saying the database is behind this build** — it was started without the `migrate` service, or `migrate` was not rebuilt with it. Run `docker compose up -d --build`.
- **MCP returns 401** — `MCP_API_KEY` is set but the client isn't sending `Authorization: Bearer <key>`. To open access, unset `MCP_API_KEY` and `docker compose up -d`.
- **No data in the portal after `docker compose up`** — scrapers take minutes to hours for the initial backfill, longer the further back `Worker__MinSyncDate` goes.
- Watch the Status page for progress; data starts showing up as soon as the first cycle of each scraper writes a row.
- **`CREATE EXTENSION "pg_search" does not exist`** during migration — you're running against a vanilla Postgres image instead of `paradedb/paradedb`. See [Migrations → Postgres extensions](migrations.md#postgres-extensions).
- **FINRA / FRED scrapers always error** — their API key is set incorrectly. Unset both vars to let them skip gracefully (the rest of the platform runs without them).

## Plain-text file compression

- `FileStorage:CompressTextFiles=true` compresses new filesystem `text/plain` files with gzip, including database-to-filesystem backfill writes. MIME matching ignores case, surrounding whitespace and parameters. Other formats retain their existing bytes.
- Deploy reader support to every host before enabling this setting. It defaults to false; turning it off affects future writes only. Older binaries cannot read the new `FileSystemGzip` provider and are not a valid rollback after compressed rows exist.
- `File.Size`, name, extension and content type describe the original bytes. `ContentHash` and `RelativePath` identify the compressed bytes. Reads verify the physical hash and logical length and return the original bytes through the normal file manager; compressed streams remain seekable.
- This applies to the media store, not arbitrary files written directly to disk. Existing `FileSystem` rows remain readable and require a separate verified migration to gain compression.
- A migration must preserve file IDs, verify every compressed copy, make it durable before changing rows, and queue replaced blobs for the ordinary cross-database reference checks and deletion grace period. Never overwrite or directly delete an original blob: other rows can share it.

## File store in an S3-compatible bucket

- `FileStorage:ObjectStore:Enabled=true` (with `FileStorage:Enabled=true`) keeps the content-addressed file store in a bucket instead of under `FileStorage:RootPath`. Set `ServiceUrl` (empty for AWS S3), `Region`, `Bucket`, `AccessKey` and `SecretKey`; `KeyPrefix`, `ForcePathStyle` (default true), `MaxConcurrentUploads` (default 8), `RequestTimeout` (default 15 minutes) and `LookupTimeout` (default 1 minute) are optional.
- An object's key is the row's `RelativePath` and its bytes are exactly the file the disk store holds, so a bucket filled from a copy of the root (for example `rclone copy`) serves the existing rows. Rows keep their `FileSystem` or `FileSystemGzip` provider; nothing in the database changes.
- Copy only the tier folders (`blob/`, `audio/`), not the root's `.trash/` folder, the disk sweep's `.blob-sweep-state.json` or leftover `.*.tmp` files: the bucket sweep knows none of them. Before the switch, compare every row's `RelativePath` with a listing of the bucket. A row whose file is absent from both the bucket and its disk path may sit in the disk's `.trash/` tree under the same relative path, where the disk sweep would have restored it; copy it from there to its key.
- Rows do not record which store holds their bytes, so every host of a deployment must switch together: stop the writers, copy until the bucket holds every file a row names, switch every host, start. A host left on the old setting misses files the others wrote.
- A save uploads before it returns, and a failed upload fails the save, so no row is committed over bytes the bucket did not take. A buffered batch uploads a few files at a time and its sync waits for all of them.
- Turn bucket versioning on before enabling the deletion sweep (`BlobSweep:Enabled`). The sweep trashes a blob with a removal the bucket can undo, restores every trashed blob a row names on each run, and refuses to remove anything from a bucket that keeps no versions. It never removes bytes for good: add a lifecycle rule that expires noncurrent versions (and expired delete markers) after the time a restore should have. `BlobSweep:TrashRetentionHours` does not apply to a bucket.
- That rule's delay is the only time a restore has, and it runs whether or not the sweep does: make it much longer than the longest outage the sweep could have (weeks, not days). A run that cannot finish logs a warning after three days, and a queue that cannot be worked no longer holds the restores back.
- Enable `BlobSweep` on one host only. Two hosts sweeping one bucket lose no bytes, but they share one saved position and one deletion queue, and fail each other's runs.
- The sweep keeps its progress in the bucket under `.bucket-sweep-state.json`. The root on disk is neither read nor changed once the bucket is enabled, so it can stay as a backup copy.
- A lookup, a listing page, a removal and the wait for a download's first reply each give up after `LookupTimeout` in total, retries included (raise it for a service whose listing pages are slow); `RequestTimeout` bounds uploads and whole-object downloads. A bucket that refuses, fails, times out or cannot be reached throws an `IOException`, as a disk store that is away does; only a missing object is a `FileNotFoundException`, never a missing bucket.
