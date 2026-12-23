# Frequently asked questions

Short answers to recurring questions about running Equibles. For step-by-step instructions, see the [how-to guides](README.md#how-to-guides).

## How do I disable the "update available" banner on the web portal?

The web portal checks GitHub Releases on a schedule and shows a banner when a newer version is published. To turn the check off, set `CHECK_FOR_UPDATES=false` in your `.env` file (or environment) and restart the `web` service. The banner stays hidden until you flip the setting back to `true`. To actually upgrade when an update is available, see [Upgrade to the latest release](how-to-upgrade.md).

## How much disk space does Equibles need?

Plan for about 5 GB to start, growing over time as scrapers backfill more history. The database (held in the `db-data` Docker volume) is by far the largest consumer; the cached SEC filings are smaller. Pulling the full default range (2020 onwards) for every U.S. ticker is the baseline — restricting to a [chosen list of tickers](how-to-restrict-ticker-sync.md) or [a later sync start date](how-to-change-sync-start-date.md) keeps it much smaller, while extending back to 2000 makes it substantially larger. Enabling the [embedding stack](how-to-enable-embedding-search.md) adds roughly 2.6 GB more (~2 GB Ollama image, ~640 MB Qwen3-Embedding-0.6B model, plus per-chunk vectors).

## How do I wipe the database and start over?

Run `docker compose down -v` from the project root. The `-v` flag deletes the `db-data` Docker volume along with the containers, so the next `docker compose up` starts with an empty database and the scrapers backfill from scratch using whatever `Worker__MinSyncDate` and `Worker__TickersToSync` are currently set in `.env`. This is destructive — if you want to keep a copy of the current data first, take a snapshot using [Back up and restore your database](how-to-back-up-and-restore.md) before running the command.

## What data sources does Equibles pull from and how often do they update?

Equibles scrapes several public and free-tier data sources automatically. Each scraper runs on its own schedule inside the `worker` container:

| Source | What it provides | Default sync interval |
|--------|-----------------|----------------------|
| **SEC EDGAR filings** | Company filings (10-K, 10-Q, 8-K, …) | Ten-second default minimum between latest-filings polling attempts; active scrape cycles add latency |
| **SEC EDGAR financial facts** | Company facts reported in XBRL | Every 24 hours |
| **SEC EDGAR FTD** | Failure-to-Deliver data | Every 24 hours |
| **SEC EDGAR 13F** | Institutional holdings (who owns what) | Every 24 hours (daily backfill) plus a 6-hour incremental check |
| **Your Equibles account** | Daily stock prices (OHLCV), dividends and splits | Every 6 hours |
| **FRED** | U.S. economic indicators (GDP, unemployment, CPI, …) | Every 24 hours, and within minutes of a major scheduled release such as jobs, CPI or GDP (requires a [free API key](how-to-set-up-fred-api-key.md)) |
| **FINRA** | Short-sale volume data | Every 24 hours (requires a [free API key](how-to-set-up-finra-api-key.md)) |
| **U.S. Congress** | Congressional securities transactions (House disclosures) | Every 12 hours |
| **CBOE** | Options and volatility data | Every 24 hours |
| **CFTC** | Commitments of Traders reports (futures positioning) | Every 24 hours |
| **USAspending.gov** | Federal government contract awards won by public companies | Every 24 hours |
| **FDA.gov** | FDA advisory-committee (AdComm) meeting calendar — regulatory catalyst dates for biotech and pharma stocks | Every 24 hours |

The SEC latest-filings feed uses a ten-second default minimum polling interval, and document processing checks for queued work every 15 seconds. Financial-facts and Failure-to-Deliver imports run on separate daily schedules. You don't need API keys for SEC, Congress, CBOE, CFTC, USAspending, or FDA — those work out of the box. FRED and FINRA require free API keys; without them those scrapers are simply skipped. Stock prices need a connected Equibles account.

## I started the stack but the web portal is nearly empty — is something wrong?

Probably not. Equibles ships with no data and fills itself in by scraping, so the first few minutes look sparse. SEC filings and institutional holdings start appearing within minutes of the first `docker compose up`, and the rest backfills over the following hours as each scraper works through its history. Give it time before assuming a problem.

If one area stays empty much longer than the others, check whether it needs an API key: economic indicators need a [FRED key](how-to-set-up-fred-api-key.md) and short-sale volume needs a [FINRA key](how-to-set-up-finra-api-key.md) — without them those two scrapers are skipped while everything else still runs. You can watch progress and spot errors on the [status page](how-to-view-status-and-errors.md). To make the initial backfill faster and lighter, restrict the [tickers synced](how-to-restrict-ticker-sync.md) or set a [later start date](how-to-change-sync-start-date.md).

## Can I run Equibles without Docker?

Yes, but Docker is strongly recommended. Equibles requires [ParadeDB](https://www.paradedb.com/) — a PostgreSQL distribution that bundles the `pgvector` and `pg_search` extensions — not a plain PostgreSQL server. The database migrations create BM25 full-text indexes and vector columns that only work when those extensions are installed. If you run against vanilla PostgreSQL, startup will fail with `CREATE EXTENSION "pg_search" does not exist`.

To run without Docker, you would need to: install ParadeDB (or install PostgreSQL with `pgvector` and `pg_search` manually), install the .NET 10 SDK, build the solution with `dotnet build`, and run each host project (`Equibles.Web`, `Equibles.Mcp.Server`, `Equibles.Worker.Host`) separately. The `docker-compose.yml` is the reference for which environment variables each service expects. This path is not officially documented or supported — Docker Compose handles all of this in one command.

## How do I export data from the web portal?

Several pages in the web portal have a **Download CSV** button that exports the data you're currently viewing. Look for it in these places:

| Page | What it exports |
|------|----------------|
| **Stock profile → Holdings tab** | All institutional holders of that stock for the selected report date (holder name, shares, value, percentage). |
| **Institution profile** | The institution's full 13F portfolio for the selected quarter (ticker, shares, value, percentage). |
| **Holdings Screener** | The filtered screener results matching your current query (whatever columns the screener shows). |
| **Holdings Activity** | Quarter-over-quarter position changes (new positions, increased, decreased, sold) for the selected report date. |

The download starts immediately when you click the button — no extra steps. The file is a standard CSV that opens in Excel, Google Sheets, or any spreadsheet tool.

## Can I use Equibles with AI tools other than Claude and ChatGPT?

Yes. Equibles exposes its data through the [Model Context Protocol (MCP)](https://modelcontextprotocol.io/), which is an open standard. Any AI tool that supports connecting to an MCP server over HTTP can use it — you just point the tool at `http://localhost:8081/mcp` (add an `Authorization: Bearer <key>` header if you've [set an API key](how-to-secure-mcp-api-key.md)). The [connect-an-assistant tutorial](tutorial-connect-ai-assistant.md) walks through Claude Desktop, Claude Code, and ChatGPT Desktop specifically, but the same URL and tools work with Cursor, Windsurf, Cline, Continue, and any other MCP-compatible client. Check your tool's documentation for where to add an MCP server URL.

## How do I change the default ports?

Edit the port mappings in `docker-compose.yml`. Each service has a `ports:` entry in `"host:container"` format — change the number on the left (the host port) while leaving the number on the right (the container port) unchanged. The defaults are:

| Service | Default host port | What it serves |
|---------|------------------|----------------|
| `db` | 5432 | PostgreSQL (ParadeDB) |
| `web` | 8080 | Web portal |
| `mcp` | 8081 | MCP server |
| `embedding` | 11434 | Ollama (only with the embedding override) |

For example, to move the web portal to port 9090, change `"8080:8080"` to `"9090:8080"` under the `web` service, then run `docker compose up -d`. If you change the MCP port, remember to update your AI assistant's config to match (see [Connect an AI assistant](tutorial-connect-ai-assistant.md)).

## What are the minimum system requirements?

| Requirement | Minimum | Recommended |
|-------------|---------|-------------|
| **Docker** | Engine 20.10+ or Docker Desktop (with `docker compose` v2) | Latest stable |
| **RAM** | 2 GB free | 4 GB free (8 GB if enabling the [embedding stack](how-to-enable-embedding-search.md)) |
| **Disk** | 5 GB free | 10 GB+ (grows as scrapers backfill history) |
| **CPU** | Any modern x86-64 or ARM64 | 2+ cores for comfortable scraping speed |
| **OS** | Linux, macOS, or Windows (via Docker Desktop / WSL 2) | Any that runs Docker |
| **Network** | Outbound HTTPS access to SEC EDGAR, the Equibles API, and other data sources | No inbound ports required unless you expose the portal externally |

You do **not** need .NET, Node.js, or PostgreSQL installed locally — Docker provides everything. See the [install tutorial](tutorial-install.md) for setup steps.

## What is a 13F filing?

A 13F is a quarterly report that large institutional investment managers (hedge funds, mutual funds, pension funds, insurance companies, etc.) are required to file with the SEC. Any manager with at least $100 million in qualifying assets must disclose their U.S. equity holdings — which stocks they own, how many shares, and the dollar value — within 45 days of each calendar quarter end. Equibles ingests these filings automatically and uses them to power the [Institutional Holders](tutorial-explore-stock.md) tab on stock profiles, the [Holdings Screener](how-to-use-holdings-screener.md), the [Holdings Activity](how-to-view-holdings-activity.md) page, and [institution portfolios](how-to-browse-institutions.md).

## Does Equibles support non-US stocks?

Yes, for European listings. Equibles imports verified share listings from the official directories of Euronext (Paris, Amsterdam, Brussels, Dublin, Oslo, Milan and Lisbon), Xetra, Nasdaq Stockholm, Helsinki and Copenhagen, BME, GPW and the London Stock Exchange. Each listing is keyed by ISIN and venue and carries daily prices in its own trading currency. See [Equity identity](../equity-identity.md) for how listings are verified.

Foreign companies that file with the SEC (20-F, 40-F, 6-K) and their ADRs are covered by the SEC datasets. The other datasets cover the US only, among them 13F holdings, insider and congressional trades, FINRA short data, FRED indicators, CFTC and CBOE data, fund filings and government contracts. The MCP price, dividend, financial-statement, fund-holding, document-search and filing-list tools accept a European listing as `MIC:TICKER` (for example `XPAR:AIR`), while a bare ticker always means the US listing. [Equibles Cloud](https://equibles.com) adds Shanghai, Shenzhen, Beijing and Hong Kong listings.

## Does Equibles provide real-time data?

No — Equibles is designed for research and analysis, not live trading. Stock prices from your Equibles account are end-of-day and sync every few hours. SEC filing discovery uses a ten-second default minimum between polling attempts, but active scrape cycles, SEC publication timing, and downstream processing mean a filing can take minutes to become available in Equibles. Institutional holdings from 13F filings are quarterly and arrive with a 45-day lag. Short volume from FINRA and economic indicators from FRED are published daily or less frequently by those agencies. For the exact sync cadence of each data source, see [What data sources does Equibles pull from?](#what-data-sources-does-equibles-pull-from-and-how-often-do-they-update).
