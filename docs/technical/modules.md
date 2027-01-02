# Modules

Index of the financial-domain modules in `src/`. Each row is one logical domain; the layered projects per domain follow the suffix shape documented in [Architecture → Module shape](architecture.md#module-shape).

## Index

| Module | Source | Key entities (`*.Data`) | Scraper (`*.HostedService`) | MCP tools (`*.Mcp`) |
|---|---|---|---|---|
| **SEC** ([`Equibles.Sec.*`](../../src/Equibles.Sec.Data)) | SEC EDGAR | `Document` (every synced document form in `SecForms`: periodic and current reports, proxies, registrations, tender offers, late notices), `InsiderTransaction` (Forms 3/4/5), `FailToDeliver`, `Chunks/*`, `FormDFiling` (Reg D exempt offerings from every filer), `CrowdfundingOffering` (Regulation Crowdfunding notices), `NportFiling` (fund holdings), `NCenFiling` (fund operations), `FormAdvAdviser` (registered and exempt reporting investment advisers, with their roster history in `FormAdvAdviserVersion` and Schedule D private funds in `FormAdvPrivateFundFiling`), `FundSeries` (NPORT-P fund-series directory) | `SecScraperWorker`, `DocumentChunkWorker`, `DocumentProcessorWorker`, `FtdScraperWorker`, `FormAdvScraperWorker`, `FundSeriesRefreshWorker`, `CrowdfundingOfferingWorker`, `FormDMarketWideWorker` | `Equibles.Sec.Mcp` |
| **SEC Financial Facts** ([`Equibles.Sec.FinancialFacts.*`](../../src/Equibles.Sec.FinancialFacts.Data)) | SEC EDGAR XBRL | `FinancialFact`, `FinancialConcept`, `FinancialDimensionSet` (+ `FinancialDimensionSetMember`) | `FinancialFactsScraperWorker`, `XbrlFactsExtractionWorker` | `Equibles.Sec.FinancialFacts.Mcp` |
| **Holdings** ([`Equibles.Holdings.*`](../../src/Equibles.Holdings.Data)) | SEC 13F-HR | `InstitutionalHolder`, `InstitutionalHolding`, `ProcessedDataSet`, `ProcessedFiling`, `HoldingManagerEntry` | `HoldingsScraperWorker` (bulk), `Holdings13FRealtimeWorker` (per-filing) | `Equibles.Holdings.Mcp` |
| **Insider Trading** ([`Equibles.InsiderTrading.*`](../../src/Equibles.InsiderTrading.Data)) | SEC Forms 3 / 4 / 5 / 144 | `InsiderOwner`, `InsiderTransaction` (with `TransactionCode`, `AcquiredDisposed`, `OwnershipNature` enums), `Form144Filing` (proposed-sale notices) | piggy-backs on SEC — `InsiderTradingFilingProcessor` runs inside `DocumentScraper` (no scraper project of its own) | `Equibles.InsiderTrading.Mcp` |
| **Congress** ([`Equibles.Congress.*`](../../src/Equibles.Congress.Data)) | House / Senate disclosures | `CongressMember`, `CongressionalTrade` (filed asset type + subholding), `CongressionalTradeImportPartition`, `CongressLegislator`, `CongressMemberTerm` | `CongressionalTradeScraperWorker`, `CongressionalAnnualDisclosureScraperWorker`, `CongressLegislatorSyncWorker` | `Equibles.Congress.Mcp` |
| **FRED** ([`Equibles.Fred.*`](../../src/Equibles.Fred.Data)) | Federal Reserve Bank of St. Louis FRED API; release dates also from the US agencies' own schedules (`UsSchedules`) | `FredSeries`, `FredObservation`, `FredSeriesCategory` | `FredScraperWorker` | `Equibles.Fred.Mcp` |
| **Prices** ([`Equibles.Prices.*`](../../src/Equibles.Prices.Data), [`Equibles.EquiblesApi.*`](../../src/Equibles.EquiblesApi.HostedService)) | The install's Equibles account | `DailyStockPrice` in `ListedDailyStockPrice` (OHLCV + `AdjustedClose`, independently keyed per authoritative listed ticker) | `EquiblesPriceSyncWorker` | `Equibles.Prices.Mcp` |
| **FINRA Short Data** ([`Equibles.Finra.*`](../../src/Equibles.Finra.Data)) | FINRA API | `DailyShortVolume`, `ShortInterest` | `FinraScraperWorker` | `Equibles.Finra.Mcp` |
| **Equity Markets** ([`Equibles.EquityMarkets.*`](../../src/Equibles.EquityMarkets.Data)) | ESMA and FCA FIRDS, Euronext and Xetra instrument directories, GLEIF | `EquityMarketRegistration` (one pass-state row per catalog market), `FirdsInstrumentRecord` (ISIN × venue equity universe with termination dates), `FirdsImportRun` | `FirdsUniverseWorker`, `EquityMarketDirectoryWorker` (writes verified listings into `Equibles.CommonStocks`) | — |
| **CFTC** ([`Equibles.Cftc.*`](../../src/Equibles.Cftc.Data)) | CFTC Commitments of Traders | `CftcContract`, `CftcContractCategory`, `CftcPositionReport` | `CftcScraperWorker` | `Equibles.Cftc.Mcp` |
| **CBOE** ([`Equibles.Cboe.*`](../../src/Equibles.Cboe.Data)) | CBOE | `CboeVixDaily`, `CboePutCallRatio` (with `CboePutCallRatioType` enum) | `CboeScraperWorker` | `Equibles.Cboe.Mcp` |
| **Government Contracts** ([`Equibles.GovernmentContracts.*`](../../src/Equibles.GovernmentContracts.Data)) | USAspending.gov | `GovernmentContract` (with `GovernmentContractAwardType` enum), `GovernmentSubcontract`, `GovernmentSubcontractParty`, `GovernmentSubcontractOwnerList` | `GovernmentContractsScraperWorker`, `GovernmentSubcontractsWorker` | `Equibles.GovernmentContracts.Mcp` |
| **FDA Catalysts** ([`Equibles.FdaCatalysts.*`](../../src/Equibles.FdaCatalysts.Data)) | FDA.gov advisory-committee calendar | `FdaCatalyst` (with `FdaCatalystType` enum) | `FdaCatalystScraperWorker` | `Equibles.FdaCatalysts.Mcp` |

## Cross-cutting modules

These do not own a financial-domain dataset; they support every other module.

| Module | Role |
|---|---|
| `Equibles.CommonStocks.*` | Stock + ticker + industry/sector taxonomy that every domain references via `CommonStock.Id`. Owned by `CompanySyncService` in `Equibles.Sec.HostedService`. |
| `Equibles.Errors.*` | `Error` entity + `ErrorManager` + `ErrorReporter` — captures scraper/MCP/HostedService failures for the Status dashboard. |
| `Equibles.Media.*` | `File` storage abstraction for raw documents (PDFs, HTML, ZIPs). |
| `Equibles.Search` + `Equibles.Search.Abstractions` | `ISearchProvider` contract + assembly-scoped discovery via `AddEquiblesSearch()`. Each domain module that wants to participate ships a provider class. |
| `Equibles.Messaging` | MassTransit configuration on the Postgres SQL transport; OSS ships no transactional outbox — events publish directly and consumers are idempotent. |
| `Equibles.Plugins` | Optional plugin assembly loader called as the very first startup step in every host. |

## Module nuances

- **Exact-listing prices use isolated storage.** Current readers and writers map `DailyStockPrice` to `ListedDailyStockPrice`; a schema-only `LegacyDailyStockPrice` mapping retains the untouched pre-listing `DailyStockPrice` table in the EF model without exposing it through current price repositories, so a retiring worker cannot see or corrupt sibling series during a rolling deployment.

- **Insider Trading has no `.HostedService` project.** Forms 3 / 4 / 5 are SEC filings and arrive through the SEC pipeline.
- [`InsiderTradingFilingProcessor`](../../src/Equibles.Sec.HostedService/Services/InsiderTradingFilingProcessor.cs) runs inside `DocumentScraper`.
- It parses the form and writes through the Insider Trading repositories.
- **Holdings has two scrapers.** `HoldingsScraperWorker` does the periodic bulk pull; `Holdings13FRealtimeWorker` watches EDGAR for new 13F-HR submissions and ingests them as they post.
- Both scrapers share the same `ProcessedDataSet` / `ProcessedFiling` deduplication bookkeeping.
- **SEC filing and search workers.**
- `SecScraperWorker` pulls filings.
- `DocumentChunkWorker` makes pending filings searchable by text independently of vector generation.
- `DocumentProcessorWorker` generates embeddings and processes the archive between batches of live work.
- `FtdScraperWorker` pulls fails-to-deliver data.
- `Equibles.Sec.FinancialFacts.HostedService` is a separate worker that pulls the XBRL fact stream from the same EDGAR root.
- **Group documents by period on `Document.StatedReportingForDate`.**
- It is a read-only generated column: the period the filing covers, or `NULL` when the filing states none.
- `Document.ReportingForDate` stores that absence as `-infinity`, so `extract(year from "ReportingForDate")::int` raises an error as soon as one such row is read.
- Use `Document.StatedPeriod` to interpret a materialized raw value. Use the indexed raw column for SQL range
  predicates and exclude `DateOnly.MinValue` from the dates that can satisfy a period window.
- A filing without a stated cover period supplies no report date for fiscal year-end inference, XBRL cover-count
  fallback or an insider trading plan's reporting period.
- A stated period can be in the future: a proxy statement can state the date of a coming meeting.
- **SEC Financial Facts ships two XBRL extractors in `Equibles.Sec.FinancialFacts.BusinessLogic/Parsers/`.** `StandaloneXbrlParser` consumes older filings' dedicated `.xml` instance documents; `InlineXbrlParser` consumes the embedded iXBRL of modern `.htm` filings. Both emit the same `ParsedXbrlFact` shape (concept + period + unit + `xbrldi:explicitMember` dimensions) that maps onto `FinancialFact` plus the `FinancialDimensionSet` its `DimensionsKey` names. They are fed by `XbrlFactsExtractionWorker`, which sweeps documents whose raw XBRL envelope was captured at ingest/backfill time ([#1118](https://github.com/daniel3303/Equibles/issues/1118)) and persists the *dimensional* facts the Company Facts API drops — segment / geography / product cuts such as `srt:ProductOrServiceAxis` → `aapl:IPhoneMember` ([#877](https://github.com/daniel3303/Equibles/issues/877)). The API import stays authoritative for the consolidated (no-dimension) context; extractor rows are discriminated by `FinancialFact.DimensionsKey` and `FinancialFact.Source`, and the extractor fills a consolidated fact only where the API lacks it (foreign reports, and 10-Q/10-K accessions the API never processed — see [Scrapers](scrapers.md)). The sweep is version-stamped per document (`Document.XbrlFactsVersion`) so bumping `XbrlFactExtractionService.CurrentVersion` together with `TargetedReplayFloor` reprocesses the corpus, and is configured by the `XbrlFactsExtraction` section (sleep interval, batch size).
- **A cover's class evidence is per filing: `IssuerCoverEvidence`.**
- One row per stored document (one registrant's copy of one accession), with an `IssuerCoverRegistration` per 12(b) row and an `IssuerCoverShareCount` per tagged share count. `IssuerSecurityRegistration` stays the latest statement of each symbol.
- `ClassMember` is set only when `ClassEvidence` is `Stated`: the row's own XBRL context is valid, was read whole and names exactly one share class. A title, symbol, equal amount, row printed without tags or current listing never fills it.
- `NotStated`, `Unresolved` and `Ambiguous` are answers, not gaps to fill. A field named in `Conflicts` is no proof: contexts that say the same thing state it with different values, or its tag is not valid XBRL.
- `CoverEvidenceReader` resolves every name by the namespace in scope where it is written, never by prefix, and keeps a share count only in a proven `xbrli:shares` unit with a valid number, scale and format. It is apart from the reader of `IssuerSecurityRegistration`, which recovers titles from flawed pages and goes by prefix.
- `DimensionsKey` is the key the same filing's `FinancialFact` rows carry for the same context members. Match a class within one accession only: a member can name another security in the next filing.
- A combined filing's rows go to the registrant the cover proves. Where it proves none, every registrant's copy keeps the row as `Unresolved`; SEC's ticker directory is not asked.
- No `IssuerCoverEvidence` row, or one with `ReaderVersion` `0`, means the cover was not read. A read row without children means the cover states nothing for that registrant.
- The row names the capture it was read from (`XbrlContentId`) and is deleted with that file, so a recapture withdraws it in the same transaction. Write it only through `CoverEvidenceWriter`, which holds the document's row and drops a read of any other capture.
- **The `*.Mcp` project is optional.**
- A module without AI-assistant-facing tools ships only `.Data` + `.Repositories` (+ `.BusinessLogic` when needed); the current set is `Errors`, `Media`, `CommonStocks` — internal infrastructure.
- The MCP host calls `mcp.AddXxx()` only for modules that expose tools.
- **Module dependencies are declared in the `.Data` extension method.**
- Example: `Equibles.Sec.Data.Extensions.ModuleBuilderExtensions.AddSec()` calls `AddCommonStocks()` and `AddMedia()` before adding itself.
- Any host that registers SEC gets the prerequisites without listing them.

## Reading a module quickly

Open the module's folder and look at:

1. `<Module>.Data/Models/` — entities; the `[Index]` attributes show the access patterns the schema is tuned for.
2. `<Module>.Data/<Module>ModuleConfiguration.cs` — entity registrations the DbContext picks up.
3. `<Module>.Data/Extensions/ModuleBuilderExtensions.cs` — `AddXxx()` extension; shows the module's dependencies.
4. `<Module>.Repositories/` — the read surface, all `IQueryable<T>`-returning.
5. `<Module>.HostedService/<Module>ScraperWorker.cs` — the cron-style outer loop; delegates the actual import to a `*ImportService` in `Services/`.
6. `<Module>.Mcp/Tools/` — `[McpServerToolType]` classes; the AI-assistant-facing surface.
