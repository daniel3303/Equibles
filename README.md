# Equibles

[![CI](https://github.com/daniel3303/Equibles/actions/workflows/ci.yml/badge.svg)](https://github.com/daniel3303/Equibles/actions/workflows/ci.yml)
[![CodeQL](https://github.com/daniel3303/Equibles/actions/workflows/codeql.yml/badge.svg)](https://github.com/daniel3303/Equibles/actions/workflows/codeql.yml)
[![codecov](https://codecov.io/github/daniel3303/Equibles/graph/badge.svg?token=ggkiHVv92U)](https://codecov.io/github/daniel3303/Equibles)
[![License: AGPL-3.0](https://img.shields.io/badge/License-AGPL--3.0-blue.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Docker](https://img.shields.io/badge/Docker-Ready-2496ED?logo=docker&logoColor=white)](docker-compose.yml)
[![Self-Hosted](https://img.shields.io/badge/Self--Hosted-Ready-success?logo=serverless&logoColor=white)](docker-compose.yml)
[![MCP](https://img.shields.io/badge/MCP-Compatible-8A2BE2?logo=data:image/svg+xml;base64,PHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciIHZpZXdCb3g9IjAgMCAyNCAyNCIgZmlsbD0id2hpdGUiPjxwYXRoIGQ9Ik0xMiAyQzYuNDggMiAyIDYuNDggMiAxMnM0LjQ4IDEwIDEwIDEwIDEwLTQuNDggMTAtMTBTMTcuNTIgMiAxMiAyem0wIDE4Yy00LjQyIDAtOC0zLjU4LTgtOHMzLjU4LTggOC04IDggMy41OCA4IDgtMy41OCA4LTggOHoiLz48L3N2Zz4=)](https://modelcontextprotocol.io)

**Equibles is a self-hosted, open-source financial data MCP server** — an open-source alternative to a Bloomberg Terminal, built for AI agents rather than humans. It scrapes, stores, and serves SEC filings and XBRL financials, 13F institutional holdings, insider and congressional trades, FINRA/SEC short data, FRED economic indicators, CFTC and CBOE positioning, fund filings, government contracts, and daily stock prices, and exposes them over the Model Context Protocol, so Claude, ChatGPT, Cursor, or any agent can query them directly. Its stock universe covers US listings plus verified listings on the major European exchanges. Runs on your own hardware with Docker, for free, forever.

**This is the open-source core of [Equibles](https://equibles.com).** [Equibles Cloud](https://equibles.com/mcp) runs this exact core and adds more tools on top: earnings call transcripts and audio, real-time quotes, options chains with Greeks, LLM-extracted KPIs and guidance, buybacks, IPO filings, executive changes, valuation multiples, index composition, portfolio tracking, and a US-market screener. It also lists Chinese and Hong Kong shares beside the European ones. Same protocol, same tool names, nothing to run — see [what's included](#whats-included).

> **Don't want to run anything?** Point your AI assistant at `https://mcp.equibles.com/mcp` and get a free API key at [equibles.com/mcp](https://equibles.com/mcp) — 100 requests/day, no card. Per-client setup guides live at [daniel3303/stock-market-mcp-server](https://github.com/daniel3303/stock-market-mcp-server).

See [`docs/`](docs/README.md) for the user guide and technical documentation.

## What's Included

Everything marked **Self-hosted** is stored and served by this repo — **74 MCP tools**, no account or key to use them. The repo collects the data itself, except daily prices, dividends and splits, which a self-hosted install reads from [your own Equibles account](#prices-from-your-equibles-account); a few sources ask for a free API key of their own. [Equibles Cloud](https://equibles.com) runs this exact core over the same protocol with the same tool names, and adds more tools on top.

| Domain | Data Source | Self-hosted | [Equibles Cloud](https://equibles.com) | Description |
|--------|------------|:---:|:---:|-------------|
| **SEC Filings** | SEC EDGAR | ✅ | ✅ | Annual, quarterly and current reports (10-K, 10-Q, 8-K, 20-F, 6-K, 40-F), proxies (DEF 14A, DEFA14A, PRE 14A), registration statements (S-1, S-3, S-3ASR, S-4, F-1, F-3, F-3ASR, F-4) and final prospectuses (424B4), tender offers (SC TO, SC 14D9) and late-filing notices (NT 10-K, NT 10-Q, NT 20-F), with full-text search |
| **Financial Statements** | SEC XBRL | ✅ | ✅ | Parsed income statement, balance sheet, and cash flow facts per fiscal period |
| **Holdings** | SEC 13F-HR | ✅ | ✅ | Institutional ownership — who owns what, how much, and trend over time |
| **Fund Filings** | SEC NPORT / N-CEN / Form D / Form C | ✅ | ✅ | Fund portfolio holdings, registered-fund operations (service providers, fund types, advisers by CRD), exempt offerings (Form D private placements from every filer since 2008) and Regulation Crowdfunding offerings (Form C family since 2016) |
| **Investment Advisers** | SEC Form ADV | ✅ | ✅ | SEC-registered and exempt reporting advisers — assets under management, main office, employee count, fee structure |
| **Insider Trading** | SEC Forms 3/4/5/144 | ✅ | ✅ | Director, officer, and 10% owner transactions, annual ownership statements, and proposed (Form 144) sales |
| **Congressional Trading** | House/Senate disclosures | ✅ | ✅ | Securities transactions by members of Congress, including the filed stock, option, bond, or other instrument |
| **Short Data** | SEC / FINRA | ✅ | ✅ | Fails-to-deliver (SEC), daily short volume and short interest (FINRA) |
| **Economic Indicators** | FRED (Federal Reserve), Bank of Canada, Statistics Canada, European Central Bank, Central Reserve Bank of Peru | ✅ | ✅ | US and Canadian interest rates, inflation, employment, GDP, yield spreads, ECB euro reference and policy rates, €STR, euro-area AAA spot rates, monthly EU national 10-year yields, and daily gold and silver quotations |
| **Stock Prices** | Your [Equibles account](#prices-from-your-equibles-account) | ✅ | ✅ | Daily OHLCV prices with technical indicators (SMA, RSI, MACD) |
| **European Listings** | ESMA/FCA FIRDS + exchange directories | ✅ | ✅ | Verified share listings on Euronext (Paris, Amsterdam, Brussels, Dublin, Oslo, Milan, Lisbon), Xetra, Nasdaq Stockholm, Helsinki and Copenhagen (main market and First North), BME, GPW and the London Stock Exchange (main market and AIM), keyed by ISIN and venue, with daily prices in the listing's own currency; every market with a directory adapter runs automatically; the price, dividend, financial-statement and fund-holding MCP tools accept them as `MIC:TICKER` (`XPAR:AIR`; see `docs/equity-identity.md`) |
| **Futures Positioning** | CFTC | ✅ | ✅ | Commitments of Traders (COT) data for 30+ futures contracts |
| **Market Indicators** | CBOE | ✅ | ✅ | VIX volatility index (1990+) and put/call ratios by category |
| **Government Contracts** | USAspending.gov, open.canada.ca | ✅ | ✅ | US federal contract awards to public companies (amounts, awarding agencies, dates, NAICS/PSC codes) and Government of Canada contracts over C$10,000 to companies listed in Canada, reported since fiscal 2017-2018 |
| **FDA Catalysts** | FDA.gov | ✅ | ✅ | Advisory-committee (AdComm) meeting calendar — scheduled FDA panel dates, center, and title that act as regulatory catalysts for biotech/pharma stocks |
| **Earnings Call Transcripts** | Company webcasts | — | ✅ | Full quarterly-call transcripts with speaker attribution, searchable alongside filings |
| **Earnings Call Audio** | Company webcasts | — | ✅ | The recorded call itself, playable and aligned to the transcript |
| **Earnings Briefs, Guidance & Narrative Shift** | Earnings calls + releases | — | ✅ | Verifier-approved quarter summaries, call quotes, derived narrative changes, management guidance revisions, and reported results versus prior company guidance |
| **Live Quotes** | Licensed market feed | — | ✅ | Real-time US equity quotes |
| **Options Chains** | Licensed options feed | — | ✅ | Chains by expiration and strike with bid/ask, volume, open interest, implied volatility, and delta/gamma/theta/vega |
| **Company KPIs** | Filings + earnings releases | — | ✅ | Operating metrics a company reports but XBRL never standardised, plus GAAP-to-non-GAAP bridges |
| **Guidance** | Earnings releases + calls | — | ✅ | Management's forward guidance, its ranges, and how it moved between quarters |
| **Buybacks & ATM** | 8-K / 10-Q | — | ✅ | Authorised repurchase programs and at-the-market equity programs, with amounts and dates |
| **IPO Feed** | SEC S-1 / F-1 | — | ✅ | New registrations with offer terms, underwriters, risk factors, and pre-IPO financials |
| **Investor Relations** | Company IR sites | — | ✅ | Upcoming events, conference appearances, and IR newsroom releases |
| **Executives** | SEC 8-K / DEF 14A | — | ✅ | Appointments and departures, plus Summary Compensation Table figures |
| **Valuation Multiples** | Derived | — | ✅ | Current and historical P/E, P/S, P/B, EV/EBIT, EV/EBITDA and more, with the periods each was computed from |
| **Screener** | Derived | — | ✅ | Filter every US listing on valuation, margins, growth, ownership, short data, and dividends, and browse European, Chinese and Hong Kong listings by market |
| **Smart Money** | Derived | — | ✅ | Insider sentiment scores, super-investor portfolios, and market-wide congressional activity |
| **Risk Flags** | SEC filings | — | ✅ | Going-concern language and customer-concentration disclosures |
| **Market Context** | Derived | — | ✅ | Correlated stocks, plus market calendar and open/closed status |
| **Index Composition** | SEC N-PORT + fund holdings files | — | ✅ | Constituents and membership-change history for the S&P 500/400/600, Nasdaq-100, Russell 1000/2000, and the Dow, plus rule-based addition and deletion forecasts |
| **Portfolios** | Your own account | — | ✅ | Track holdings and watchlists across stocks and options, with cost basis and realized/unrealized P&L. The only tools on the server that write |

## Why Some Data Is Cloud-Only

Nothing above is held back from this repo. The cloud-only rows are data whose *production* needs infrastructure you would not stand up at home:

- **Transcripts and audio** — earnings calls are webcasts, not filings. Each one has to be discovered and recorded by a browser fleet, then put through GPU speech-to-text with speaker diarization, every call, every quarter.
- **Live quotes and options chains** — licensed real-time feeds, plus an always-on streaming service to fan them out. Neither the licence nor the uptime fits in a container on a laptop.
- **KPIs, guidance, buybacks, IPO terms, executives, risk flags** — pulled out of filings, proxies, and earnings releases by LLM extraction lanes with verification passes and a human review queue, which needs sustained inference capacity.
- **Investor-relations events and news** — collected from thousands of company IR sites, needing the same stealth browser fleet as the webcasts.
- **Multiples, screener, smart money, market context** — derived, and only meaningful over a fully backfilled corpus of the whole market rather than the tickers you happen to have scraped so far.
- **Index composition** — assembled from every tracking fund's N-PORT schedule plus each fund's own holdings file fetched daily, which needs the full NPORT corpus and a fetcher that keeps re-learning where those files moved to.
- **Portfolios** — not scraped data at all: it is your own, stored against your account. The self-hosted build has no accounts, so there is nothing to store it against.

Beyond the data, the cloud is already backfilled and kept current, and it is managed — no scrapers to babysit. This repo is free forever under AGPL-3.0; the cloud has a free tier at 100 requests/day with no card.

Start on [the free tier](https://equibles.com/mcp), and self-host whenever you'd rather own the stack.

## Quick Start

### Docker Compose (recommended)

The fastest way to get everything running. Requires Docker.

```bash
git clone https://github.com/daniel3303/Equibles.git
cd Equibles
cp .env.example .env
# Edit .env and set SEC_CONTACT_EMAIL (required by SEC EDGAR fair access policy)
docker compose up
```

This starts:

| Service | Port | Description |
|---------|------|-------------|
| **db** | 5432 | ParadeDB (PostgreSQL + pgvector + pg_search) |
| **migrate** | — | Brings the database up to date, then exits; the services below start once it has succeeded |
| **web** | 8080 | Web portal for browsing data |
| **mcp** | 8081 | MCP server for AI assistants |
| **worker** | — | Scrapers (SEC, FINRA, Congress, FRED, Bank of Canada, Statistics Canada, European Central Bank, Central Reserve Bank of Peru, Equibles account prices, CFTC, CBOE, USAspending, open.canada.ca contracts, FDA, FIRDS, European exchange directories) |

Data scraping starts automatically. SEC filings, holdings, insider trades, and congressional trades will begin populating within minutes.

## Configuration

All settings can be configured via a `.env` file in the project root (recommended for Docker) or environment variables.

**Worker database load**

The worker allows up to three database-heavy jobs at once in each process, including holdings
snapshot rebuilds and fund ownership refreshes. It also spaces the first cycles of background jobs
that use startup pacing by three seconds. Real-time ingestion bypasses both limits.

Set `WorkerCycleGate__MaxConcurrentCycles` to change the number of slots and
`WorkerCycleGate__StartupPaceIntervalMilliseconds` to change the startup interval. Set either
variable to `0` to disable its limit independently.

**FINRA Short Data (free API key required):**

The FINRA scraper (short volume and short interest) requires a free API key. Without it, the scraper skips gracefully and all other scrapers run normally. Fails-to-deliver data comes from SEC and works without FINRA credentials.

To get a key:

1. Go to the [FINRA API Console](https://gateway.finra.org/app/api-console) and sign in (a Google account works)
2. Open the **API Credentials** menu and create a new **API Key**
3. Copy the **Client ID** and **Client Secret**
4. Set `Finra__ClientId` and `Finra__ClientSecret` in your `.env` file or environment variables

> The older `developer.finra.org` "Teams & Apps" flow has been retired — use the API Console above.

**FRED Economic Data (free API key required):**

The FRED scraper requires a free API key from the Federal Reserve Bank of St. Louis. Without it, the scraper skips gracefully and all other scrapers run normally.

To get a key:

1. Register at [fred.stlouisfed.org/docs/api/api_key.html](https://fred.stlouisfed.org/docs/api/api_key.html)
2. Copy the 32-character API key
3. Set `Fred__ApiKey` in your `.env` file or environment variables

<a id="prices-from-your-equibles-account"></a>
**Prices from your Equibles account:**

The worker reads daily prices, dividends and splits for the tickers you name from your [Equibles](https://equibles.com) account through the Equibles API. A new install has no prices until an account is connected. Every request counts against your account's daily API limit, so name the tickers to sync: a US listing by its ticker, a listing on another exchange as `MIC:TICKER`:

```env
# .env
EquiblesApi__Tickers__0=AAPL
EquiblesApi__Tickers__1=MSFT
EquiblesApi__Tickers__2=XLON:BP
```

Then sign the install in, one of two ways:

- **Connect button:** open **Status**, find **Equibles Price Sync** and click **Manage**, then **Connect your Equibles account**. Approve the code it shows on equibles.com. The install gets read-only access, which you can revoke from your Equibles dashboard.
- **API key:** create a key on equibles.com and set `EquiblesApi__ApiKey=eq_...`.

The first sync of a ticker reads its history back to `Worker__MinSyncDate`; each later sync reads only the last few sessions. Without `EquiblesApi__Tickers`, the sync uses `Worker__TickersToSync`. `EquiblesApi__QuotaReserve` (default 10) keeps that many requests of the daily limit unspent for your own API and AI assistant use. Each company's industry and sector come from your account's stock profile, read about once a month per ticker, share counts come from SEC filings, and market capitalization comes from your account's valuation, read with the profile and moved each day with the latest close. The profile also gives a company's website when its filings and Wikidata name none. A listing on another exchange is stored in the unit it is quoted in (pence for most London lines), and a session its exchange's own trade feed wrote is kept as the feed wrote it.

On the Pro plan, `EquiblesApi__WholeMarket=true` mirrors every US listing of the install instead of the named tickers. Each new session comes from the market's daily file; with a re-read of the last stored session that is about 28 requests a day. A stock whose prices your account adjusted for a split or dividend, about 120 on a typical day, is fetched again whole. Each listing also costs about one request every two days in upkeep: a weekly read of its dividends and splits, and a monthly re-read of its history. The first sync reads each listing's history, about 8 requests a listing, so it spreads over a few days: `EquiblesApi__WholeMarketDailyRequests` (default 20,000) caps what the sync spends in a day. On another plan the install keeps syncing its named tickers.

To mirror other markets as well, name their countries: `EquiblesApi__WholeMarketCountries__0=GB`, `EquiblesApi__WholeMarketCountries__1=JP`, and so on. Every verified listing of each country in the install's catalog is then mirrored the same way, in the unit it is quoted in, from that market's daily file (one request for each 1,000 listings); its last three sessions are read again each day, since some exchanges' closes land a day or two late. A country's first sync costs about 8 requests a listing (Germany has about 3,600 listings, India about 6,800), and it waits each day until the US listings' upkeep is done; once synced, Germany costs about 2,000 requests a day, nearly all of it its listings' upkeep.

A US listing that leaves the install's directory (a delisting, a merger, a ticker change) is read once more for the sessions it traded since the last sync, and its last dividends and splits, from the account's history of that retired listing. While the account still prices the ticker as trading, nothing is written and it is asked again the next day, for up to a month after the listing's last stored session. A listing on another exchange is not read after it leaves.

Only a listing the install's directory shows as trading can be added to the sync. One that had already left when you named it gets no price history, and neither do the sessions the account does not hold. Price tools answer from what the install has stored: for a retired listing they say whether any daily history is stored, or which dates it covers.

**Ticker Filtering (optional):**

By default, all tickers are synced. To limit data syncing to specific stocks, set a single ticker list that applies to all scrapers:

```env
# .env — sync only these tickers (applies to all scrapers)
Worker__TickersToSync__0=AAPL
Worker__TickersToSync__1=MSFT
Worker__TickersToSync__2=GOOGL
```

When not set, all stocks are synced.

**Minimum Sync Date (optional):**

By default, all scrapers start from January 2020. Set a more recent date for faster initial sync, or go as far back as 2000-01-01 for more historical data:

```env
# .env — start syncing from 2024 instead of 2020
Worker__MinSyncDate=2024-01-01
```

**Embedding (opt-in):**

| Setting | Default | Description |
|---------|---------|-------------|
| `Embedding__Enabled` | `false` | Set to `true` to enable vector embedding generation |
| `Embedding__Provider` | `Ollama` | `Ollama` (`/api/embed`) or `OpenAI` (`/v1/embeddings` — vLLM, Text-Embeddings-Inference, or OpenAI) |
| `Embedding__BaseUrl` | — | Embedding endpoint (e.g., `http://localhost:11434`) |
| `Embedding__ModelName` | — | Model name (e.g., `qwen3-embedding:0.6b`) |
| `Embedding__ApiKey` | — | Bearer token, if the server requires one (e.g. vLLM `--api-key`) |
| `Embedding__BatchSize` | `10` | Texts per embedding batch |

**Update notifications (optional):**

| Setting | Default | Description |
|---------|---------|-------------|
| `CHECK_FOR_UPDATES` | `true` | When `true`, the web portal checks GitHub Releases and shows a banner when a newer version is available. Set to `false` to disable. |

**Authentication (optional):**

| Setting | Default | Description |
|---------|---------|-------------|
| `AUTH_USERNAME` | — | Web portal username (auth disabled if empty) |
| `AUTH_PASSWORD` | — | Web portal password (auth disabled if empty) |
| `MCP_API_KEY` | — | MCP server API key (auth disabled if empty) |

When set, the web portal requires login and the MCP server requires `Authorization: Bearer <key>` header. When unset, everything is open access (default).

## Updating

The web portal checks GitHub Releases on a schedule and shows a banner when a newer version is available (disable with `CHECK_FOR_UPDATES=false`). To update to the latest release:

**Docker Compose:**

```bash
git pull
docker compose up -d --build --remove-orphans
```

Include any optional Compose override files in the upgrade command so those services remain enabled.

**From source:**

```bash
git pull
dotnet build Equibles.sln
```

Database migrations are applied automatically: with Docker Compose by the `migrate` service, which the other services wait for however long it takes (`docker compose logs -f migrate`), and from source by the web portal when it starts. See [Upgrade to the latest release](docs/guide/how-to-upgrade.md) for the details. Review the [changelog](CHANGELOG.md) for notable changes before upgrading.

The `db` service runs a pinned ParadeDB image. A database created by a newer image cannot run on an older one (releases up to 1.6.1 ran `paradedb/paradedb:latest`), so the `migrate` service stops and names the image to set as `PARADEDB_IMAGE` in `.env`. Set it and run the update command again; your data is untouched.

## Web Portal

The web portal at `http://localhost:8080` provides a browser-based interface for exploring data:

- **Stocks** — Browse and search all tracked companies, view price charts with technical indicators (SMA, EMA, RSI, MACD, Bollinger Bands), golden/death-cross and price-streak badges, performance versus SPY, plus per-stock tabs for institutional holdings, short data, SEC filings, financial statements, insider trading, proposed (Form 144) sales, fund holdings (NPORT), fund operations (N-CEN), exempt offerings (Form D), and congressional trades
- **Institutions** — Browse institutional holders (hedge funds, asset managers), view detailed profiles with portfolio breakdowns, industry allocation, quarterly activity, backtesting, and side-by-side comparisons. Filers are scored on risk-adjusted performance (alpha vs. a benchmark) and a Smart Money Index page aggregates the highest-scoring funds into a consensus signal. Includes a holdings screener with filters (filer count, value, float %, location, AUM/position-count, industry) and CSV export
- **Advisers** — Browse SEC-registered and exempt reporting investment advisers (`/advisers`), ranked by assets under management, with per-firm profiles (regulatory AUM, main office, employee count, fee structure)
- **Insider Trading** — Dashboard showing the top insider buys, sells, and biggest transactions over the last 90 days
- **Short Activity** — Most-shorted leaderboard (`/most-shorted`, ranked by FINRA short interest) and largest daily short volume (`/short-volume`), each with a date selector, server-side sort, and pagination
- **Economy** — Browse US and Canadian economic indicators from FRED, the Bank of Canada and Statistics Canada, ECB euro reference rates, policy rates, €STR, euro-area AAA spot rates, monthly national convergence yields and the Central Reserve Bank of Peru's gold and silver quotations, grouped by category (interest rates, inflation, employment, GDP, etc.) with charts and statistics
- **Futures** — CFTC Commitments of Traders positioning data for 30+ futures contracts (commodities, indices, currencies) with commercial/non-commercial position charts
- **Market** — CBOE market indicators: VIX volatility index with OHLC charts, put/call ratios (equity, index, total, VIX, ETP)
- **Search** — Global search across stocks, institutions, insiders, and congress members with category filtering and date ranges
- **Status** — System health, worker status, data counts, and error log

## MCP Server

The MCP server exposes financial data tools for AI assistants (Claude, ChatGPT, etc.):

- **Institutional Holdings** — Top holders, ownership history, institution portfolios and summary, sector allocation, quarterly activity, most-held stocks, consensus holdings, fund overlap, market-wide 13F activity, holder flows by kind of filer and sector, institution search
- **Insider Trading** — Insider transactions, ownership summary, proposed (Form 144) sales, insider search
- **Congressional Trading** — Trades for a ticker, trades by one member, member search
- **SEC Documents** — Full-text search, semantic search, document browsing, keyword search within filings
- **Financial Statements** — XBRL fact time series per ticker, cross-ticker fact comparison, full income statement / balance sheet / cash flow per fiscal period
- **Fund & Adviser Filings** — Fund portfolio holdings (NPORT), registered-fund operations (N-CEN), exempt offerings (Form D), crowdfunding offerings (Form C), and SEC-registered and exempt reporting investment-adviser lookup and search (Form ADV)
- **Short Data** — Daily short volume, market-wide largest daily short volume, bi-monthly short interest, and the latest short-interest snapshot across tickers
- **Economic Indicators** — FRED, Bank of Canada, Statistics Canada, European Central Bank and Central Reserve Bank of Peru lookup, a snapshot for one stored country or area (US by default), indicator search across categories
- **Stock Prices** — Daily OHLCV history with adjusted close, latest close across one or more tickers, and on-demand technical indicators (28, from moving averages, MACD, ADX and the Ichimoku Cloud to RSI, Williams %R, Bollinger Bands, Keltner Channels, ATR and Money Flow Index)
- **Futures Positioning** — COT positioning data, latest snapshot across all contracts, contract search
- **Market Indicators** — VIX historical data, put/call ratios by type (equity, index, total, VIX, ETP)
- **Government Contracts** — Federal contract awards won by a ticker (awarding agency, amount, period dates) and a ranking of the top public-company contractors by total federal dollars over a date range, for the US (USAspending.gov) or Canada (open.canada.ca proactive publication of contracts since fiscal 2017-2018, in Canadian dollars)
- **FDA Catalysts** — Scheduled FDA advisory-committee (AdComm) meetings over a date range — the regulatory catalyst dates that move biotech and pharma stocks (FDA.gov)

### Output Format (GCF, opt-in)

By default the table tools return markdown tables. [Graph Compact Format](https://gcformat.com)
is used instead when it is smaller, otherwise it falls back to markdown. GCF carries the same
cells the markdown table would show, with the column names factored into a single header and
the per-cell `|` padding and separator row dropped.

It reaches the answers rendered through `MarkdownTable.Render`, which today is the short-volume
and short-interest tools, off-exchange volume, fails-to-deliver, congressional trades and member
disclosures, the FRED series and calendar tools, CFTC positioning, CBOE ratios, FDA advisory
meetings, government contracts, and the institution and adviser search tools. Tools that assemble
their answer with `MarkdownTable.Start` and append rows themselves are **not** encoded, because
those answers continue past the table with truncation notes and footnotes; that includes the
price, financial-statement, insider, dividend, 13F-portfolio, fund-filing and filing-search
tools. Routing them through the shared renderer is tracked separately.

Ask for it **per request**, which is what a shared server wants, with either the
`X-Equibles-Output-Format: gcf` header or an `?output_format=gcf` query parameter (the query
parameter is there for clients whose only configuration is a URL). `markdown` is accepted the
same way, so a caller can opt out of a server that defaults to GCF. An unrecognized value is
ignored rather than refused, and the server's own default applies.

Set `EQUIBLES_OUTPUT_FORMAT=gcf` to make GCF the **process-wide** default instead. A request
that names a format wins over it; one that names nothing gets it.

Per-request selection relies on each tool call arriving as its own HTTP request, which is how
the streamable HTTP transport works in both its stateless and session modes: the format is read
off that request and applies to it alone. A transport that instead dispatched calls on a
connection opened earlier would carry whatever the opening request asked for.

How much it saves depends on the shape of the answer. The table compresses, the prose around
it does not, so a small table inside a long preamble saves least and a wide table of many
short values saves most. Measured end to end against a deployed server on real answers from
three of the covered tools, 30 sessions of daily short volume, 25 congressional trades and 24
monthly observations of a FRED series, the answer text is **7 to 13% shorter** in characters.

That is the text your client hands the model, not the HTTP payload. JSON escapes every
quotation mark the encoder adds, so the transport bytes can grow on the same answer whose text
shrank.

It is deliberately conservative: **every cell value is preserved verbatim** (the compact-USD,
comma-grouped, adaptive-decimal and em-dash formatting is untouched — GCF only changes the
framing, not the numbers a model reads), and any row that does not match the header's column
shape falls back to the markdown table, so a result is never dropped or garbled. Output is
unchanged for a caller that asks for nothing on a server that sets nothing. GCF is
MIT-licensed and its encoder is
zero-dependency.

### Connecting to Claude Desktop

Add this to your Claude Desktop config file (`claude_desktop_config.json`):

**macOS**: `~/Library/Application Support/Claude/claude_desktop_config.json`
**Windows**: `%APPDATA%\Claude\claude_desktop_config.json`

```json
{
  "mcpServers": {
    "equibles": {
      "url": "http://localhost:8081/mcp"
    }
  }
}
```

Restart Claude Desktop and the Equibles tools will be available. You can then ask questions like "Who are the top institutional holders of AAPL?" or "Search Apple's latest 10-K for revenue growth discussion."

### Connecting to Claude Code

Add the MCP server to Claude Code:

```bash
claude mcp add equibles --transport http http://localhost:8081/mcp
```

### Connecting to ChatGPT Desktop

Add this to your ChatGPT Desktop config file:

**macOS**: `~/Library/Application Support/com.openai.chat/mcp.json`
**Windows**: `%APPDATA%\com.openai.chat\mcp.json`

```json
{
  "servers": {
    "equibles": {
      "url": "http://localhost:8081/mcp"
    }
  }
}
```

Restart ChatGPT Desktop and the Equibles tools will be available.

### Connecting to OpenClaw

In OpenClaw, add an MCP server with the URL `http://localhost:8081/mcp` (HTTP transport).

### Other MCP Clients

Any MCP-compatible client can connect to `http://localhost:8081/mcp` (HTTP transport).

### Running over stdio

Clients that launch a server as a subprocess can run it over stdin/stdout instead of HTTP:

```bash
dotnet build src/Equibles.Mcp.Server
dotnet run --no-build --project src/Equibles.Mcp.Server -- --stdio
```

Build first: a plain `dotnet run` restores and prints build output on stdout, which corrupts the protocol stream. The server reads `ConnectionStrings:DefaultConnection` as usual, so point it at the same database the worker fills. Logs go to stderr. The API key and the per-request output-format header and query parameter do not apply; set `EQUIBLES_OUTPUT_FORMAT=gcf` in the subprocess environment instead.

## Tools

This self-hosted build exposes 74 tools over MCP. The hosted server at `https://mcp.equibles.com/mcp` runs this same core and [adds more on top](#whats-included). Full catalog and client setup: [daniel3303/stock-market-mcp-server](https://github.com/daniel3303/stock-market-mcp-server).

<!-- markdownlint-disable MD036 -->

**13F institutional holdings**

- GetInstitutionCloneBacktest — backtest cloning a filer's 13F portfolio vs a benchmark
- GetTopHolders — top institutional holders of a stock (13F-HR), with each holder's type and measured style, filterable by both
- GetInstitutionalOwnershipHistory — institutional ownership trend across quarters
- GetAllHolders — every disclosed holder of a stock in one list (13F, 13D/13G, insiders, funds), one row per holder with its other filings and contained disclosures nested, or grouped by ultimate parent
- GetOwnershipSummary — who owns a stock: institutions, insiders, 13D/G-only blocks and the remaining float as % of shares outstanding, with funds shown but never summed
- GetBeneficialOwnership — a stock's Schedule 13D and 13G filers, each latest filing with every reporting person
- GetHolderMix — who holds a stock by holder type, measured style, turnover, horizon, book size, client base, private funds or location, with each bucket's like-for-like change; or registered funds by N-CEN fund type (index funds, index ETFs, active ETFs, active funds) as a share of shares outstanding
- GetOwnershipSignals — who holds a stock and how across every 13F book: conviction, crowding, ownership of the estimated free float, holder concentration, holding periods, the holders' estimated cost and share held at a loss, and holder-overlap peers
- GetHolderTargets — shareholder targeting: 13F filers that hold a stock's holder-overlap peers but not the stock, ranked by money in the peers, with style and holder type
- GetHolderTypeFlows — market-wide money in and out of US equities by kind of 13F filer for a closed quarter, optionally split by sector, with net flow as a share of each bucket's prior book
- GetLatest13FFilings — the newest 13F filings loaded, with each one's SEC filing date and load time, and how many filings are loaded per recent filing day
- GetInstitutionPortfolio — an institution's 13F portfolio, with how long each position has been held and its estimated cost per share
- SearchInstitutions — strict-first tokenized name/CIK search with filing date, 13F AUM, position count, and holder type
- GetTopInstitutionalBuyersSellers — biggest adds/reductions on a stock this quarter
- GetMarketWide13FActivity — market-wide 13F leaderboards of stocks and ETFs
- GetMostHeldStocks — stocks and ETFs by institutional breadth, conviction or crowding
- GetInstitutionSummary — filer summary (value, concentration, turnover, holder profile, style bands)
- GetInstitutionStyleHistory — a filer's measured style, turnover and horizon bands quarter by quarter
- GetInstitutionSectorAllocation — allocation by sector
- GetInstitutionQuarterlyActivity — initiated/increased/reduced/exited vs prior quarter
- GetInstitutionBeneficialOwnership — an institution's Schedule 13D and 13G stakes, each with its dates and a status (current, unconfirmed, below 5%, exited, security retired)
- CompareInstitutionPortfolios — portfolio overlap between two institutions
- GetInstitutionConsensusHoldings — consensus portfolio of 2–25 institutions

**Insider trading**

- GetInsiderTransactions — insider transactions from Forms 4/5
- GetInsiderOwnership — insider ownership ranked by shares
- GetForm144ProposedSales — proposed sales from Form 144
- GetInsiderTradingPlans — Rule 10b5-1 and other trading plans insiders adopted or terminated, from 10-Q and 10-K disclosures
- SearchInsiders — strict-first whole-word filed-name search with verified public-name aliases

**SEC filings search**

- SearchDocuments — hybrid keyword+semantic search across all filings, optionally scoped by ticker
- SearchDocument — search within a single filing
- ListFilings — browse filings market-wide or for one company, with date/type/8-K item filters
- ReadDocumentLines — read a line range from a filing

**Funds, ETFs & advisers**

- SearchInvestmentAdvisers — strict-first tokenized adviser-name search (Form ADV)
- GetInvestmentAdviser — ADV profile by CRD
- GetFundNcenReports — fund ops from N-CEN with exact directory-identifier resolution
- GetFundsHoldingStock — funds holding a stock
- GetFormDOfferings — one company's private placements (Form D)
- SearchFormDOfferings — private placements by any filer, one row per offering (Form D)
- SearchCrowdfundingOfferings — Regulation Crowdfunding offerings by issuer, funding portal, security, state or amount (Form C)
- GetCrowdfundingOfferings — every crowdfunding notice of an issuer or offering, with reported financials (Form C, C-U, C-AR)
- GetFailsToDeliver — SEC FTD data
- SearchFunds — strict-first tokenized fund/registrant/ticker search with verified share-class aliases
- GetFundProfile — fund profile + NPORT-P holdings, latest or for an earlier month, with explicit reported-versus-stored coverage counts

**Fundamentals (XBRL)**

- GetFinancialStatement — income/balance/cash-flow statement anchored to one period end; quarterly currency flows are reported discrete quarters or exact derived remainders, never YTD totals
- GetFinancialFact — one concept over time with exact spans and stale-alias coverage warnings
- CompareFinancialFact — a concept across companies
- GetRevenueBreakdown — revenue by segment/geography/product plus reported segment operating income and derived margin

**Economic data (FRED, Bank of Canada, Statistics Canada, European Central Bank, Central Reserve Bank of Peru)**

- GetEconomicIndicator — read history by stored ID or a standard name such as `core CPI`, `ECB deposit rate`, `ECB refi rate`, `ECB marginal lending rate` or `€STR`
- GetLatestEconomicIndicators — read one stored country or area at a time, excluding discontinued series. The default is `US`. Use `EZ` for euro-area series, `DE` for Germany or `PE` with `Commodities` for gold and silver. Available codes depend on imports.
- SearchEconomicIndicators — find IDs across countries. Try `ECB policy rates`, `euro area AAA yield curve` (daily 2, 3, 5, 7, 10 and 30-year spot rates) or `Germany 10Y yield`. `Bund` finds Germany’s monthly 10-year convergence yield only. Use the returned ID for history. Exact IDs take priority. A missing named series or unsupported qualifier gives no match. Other searches try all words before broadening to any word.
- GetEconomicCalendar — US and Canadian macro release calendar with actual and previous values

**Futures (CFTC COT)**

- GetCftcPositioning — COT positioning for a contract
- GetLatestCftcPositioning — latest COT snapshot
- SearchCftcMarkets — strict-first tokenized search by name, code, or standard futures symbol

**Volatility (CBOE)**

- GetPutCallRatios — put/call ratios
- GetVixHistory — VIX daily OHLC

**FDA calendar**

- GetFdaAdvisoryCommitteeMeetings — scheduled FDA advisory-committee meetings

**Congressional trading**

- GetCongressionalTrades — trades for a ticker
- GetMemberTrades — a member's trades
- GetMemberNetWorth — member net worth history
- SearchCongressMembers — strict-first tokenized roster search with verified public-name aliases

**Short data (FINRA)**

- GetShortVolume — daily short volume
- GetShortInterest — bi-monthly short interest
- GetShortInterestSnapshot — market-wide snapshot
- GetLargestShortVolume — largest daily short volume
- GetShortSqueezeScores — composite squeeze scores
- GetOffExchangeVolume — dark-pool/OTC volume

**Stock prices**

- GetStockPrices — daily OHLCV plus the stored auxiliary adjusted close when it differs
- GetLatestClosingPrices — latest close/change/volume
- GetDividendHistory — stored cash dividends for an exact stock or ETF listing
- GetTechnicalIndicators — several of 66 technical indicators in one call (simple, exponential, weighted, Hull, volume-weighted, double, triple, triangular, Kaufman, T3, smoothed and McGinley moving averages, linear regression, MACD, PPO, APO, ADX, Aroon, Vortex, Ichimoku, Parabolic SAR, Supertrend, Chandelier exits, traditional, Fibonacci and Camarilla pivot points, RSI, Connors RSI, stochastics, Williams %R, CCI, CMO, momentum, rate of change, TRIX, KST, Coppock, DPO, TSI, the Fisher transform, other oscillators, balance of power, Bollinger, Keltner and Donchian channels, moving-average envelopes, ATR, normalized ATR, true range, standard deviation, historical volatility, choppiness, the mass index, OBV, the A/D line, price volume trend, the Chaikin oscillator, MFI, CMF, relative volume, the force index, ease of movement, the volume oscillator)
- ListTechnicalIndicators — every indicator with its parameters and columns

**Government contracts (USAspending, open.canada.ca)**

- GetGovernmentContracts — federal contract awards for a company
- GetTopGovernmentContractors — largest public-company contractors

<!-- markdownlint-enable MD036 -->

## Vector Embeddings (advanced, opt-in)

Vector embeddings enable semantic search over SEC filings (e.g., "find revenue growth discussion in Apple's 10-K"). This requires downloading the Ollama runtime (~2GB) and the Qwen3-Embedding-0.6B model (~640MB).

```bash
docker compose -f docker-compose.yml -f docker-compose.embedding.yml up
```

This adds Ollama and configures the existing web, MCP, and worker services to use it:

| Service | Port | Description |
|---------|------|-------------|
| **embedding** | 11434 | Ollama server with Qwen3-Embedding-0.6B model |
| **embedding-pull** | — | One-shot model download before the worker starts |
| **worker** | — | The existing worker, with embedding generation enabled |

Without the embedding override, BM25 full-text search via ParadeDB still works out of the box — vector search is purely additive.

**Bundled Ollama is the default** because it needs no GPU and runs anywhere. For bulk embedding at scale, point `Embedding__Provider=OpenAI` at a batched server such as [vLLM](https://docs.vllm.ai) or [Text-Embeddings-Inference](https://github.com/huggingface/text-embeddings-inference) — they continuously batch on the GPU and are far faster than Ollama for large corpora. See [docs/guide/how-to-use-external-embedding-endpoint.md](docs/guide/how-to-use-external-embedding-endpoint.md).

## Screenshots

<table>
  <tr>
    <td width="50%"><strong>Stock Detail</strong><br><img alt="Stock detail page showing price charts, moving averages, and technical indicators for AAPL" src="docs/screenshots/stock-detail.png"></td>
    <td width="50%"><strong>Stocks</strong><br><img alt="Stocks page with search and ticker listing" src="docs/screenshots/stocks-list.png"></td>
  </tr>
  <tr>
    <td width="50%"><strong>Economic Data</strong><br><img alt="Economic indicators grouped by category" src="docs/screenshots/economy.png"></td>
    <td width="50%"><strong>Economic Indicator Detail</strong><br><img alt="Federal Funds Rate chart and observations" src="docs/screenshots/economy-detail.png"></td>
  </tr>
</table>

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md) for development setup, project architecture, and how to extend the platform. Contributors must sign the [Contributor License Agreement](CLA.md) — this is handled automatically by a bot when you open a pull request.

## License

[AGPL-3.0](LICENSE)

## Author

Daniel Oliveira

[![Website](https://img.shields.io/badge/Website-FF6B6B?style=for-the-badge&logo=safari&logoColor=white)](https://danielapoliveira.com/)
[![X](https://img.shields.io/badge/X-000000?style=for-the-badge&logo=x&logoColor=white)](https://x.com/daniel_not_nerd)
[![LinkedIn](https://img.shields.io/badge/LinkedIn-0077B5?style=for-the-badge&logo=linkedin&logoColor=white)](https://www.linkedin.com/in/daniel-ap-oliveira/)
