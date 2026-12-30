# MCP Tools

Catalog of the MCP tools exposed by each `*.Mcp` project and the wiring path through [`Equibles.Mcp`](../../src/Equibles.Mcp) into [`Equibles.Mcp.Server`](../../src/Equibles.Mcp.Server). Names match what an AI assistant sees in `tools/list`.

## Wiring path

- [`EquiblesMcpBuilder`](../../src/Equibles.Mcp/EquiblesMcpBuilder.cs) wraps the MCP server builder and tracks registered modules + middleware.
- The MCP host calls [`services.AddEquiblesMcp(mcp => { ... })`](../../src/Equibles.Mcp/Extensions/ServiceCollectionExtensions.cs) once.
- That call invokes `services.AddMcpServer().WithHttpTransport()` and hands a fluent `EquiblesMcpBuilder` to the configuration lambda.
- Each module ships an `AddXxx(EquiblesMcpBuilder)` extension under `Equibles.<Module>.Mcp.Extensions.McpBuilderExtensions` that calls `builder.AddModule<AssemblyMcpModule<MarkerType>>()`.
- [`AssemblyMcpModule<TMarker>`](../../src/Equibles.Mcp/AssemblyMcpModule.cs) calls `builder.WithToolsFromAssembly(typeof(TMarker).Assembly)`.
- That call discovers every `[McpServerToolType]` class in the module assembly and registers its `[McpServerTool]`-attributed methods.
- The host pipeline mounts the transport at `/mcp` with `app.MapMcp("/mcp")`.
- [`ApiKeyMiddleware`](../../src/Equibles.Mcp/Middleware/ApiKeyMiddleware.cs) gates that path via `UseWhen(ctx.Request.Path.StartsWithSegments("/mcp"))`.

## Tool catalog

One section per module. Each tool name is exactly what the MCP client sees; the parenthetical class is the source file under `src/Equibles.<Module>.Mcp/Tools/`.

### `mcp.AddHoldings()` — institutional 13F-HR

`InstitutionalHoldingsTools`:

- `GetTopHolders` — top institutional holders of a given ticker for a `ReportDate`, each with its holder type from regulatory records (last column); `holderTypes` keeps only the listed types (`adv`, `era`, `ia`, `bank`, `ins`, `bd`, `fund`, `plan`, `nonus`, `hc`, `unk`) while percentages stay over all institutions. Each row also shows the holder's style band for the newest measured quarter on or before the report date, and `styles` keeps only the listed bands (`idx`, `sys`, `conc`, `divact`, `unk`); a holder not measured that quarter shows a dash and is left out by any style filter.
- `GetInstitutionalOwnershipHistory` — historical ownership trend (shares, value, holder count) per quarter.
- `GetInstitutionPortfolio` — full portfolio of one institution for a `ReportDate`. Each common-share row carries `Held (qtrs)` (consecutive quarters held, read from the `HolderStockPresence` masks, a `+` when the run reaches the corpus start) and `Est. cost/share` (the `HolderPositionCostBasis` slot for that quarter, restated onto today's share basis like the Shares column; `before history` and `unpriced` say why there is none). Both read through `HolderPositionFactsReader` and stay `—` until the quarter is computed.
- `SearchInstitutions` — punctuation-independent all-token name/CIK search with a sparse any-token fallback, largest within the recently-active 13F bucket first. Rows include CIK, latest report date, reported 13F AUM, tracked position count, location, and holder type; `holderTypes` filters by type in the search itself. Verified flagship aliases include Fidelity/FMR, Vanguard, and BlackRock; institution-scoped tools stay strict, reject an ambiguous partial name, and return candidate CIKs.
- `GetTopInstitutionalBuyersSellers` — biggest absolute share additions and reductions for a ticker vs. the prior `ReportDate`; flags new and sold-out positions.
- `GetMarketWide13FActivity` — market-wide leaderboard for a quarter, selected by `bucket`: `top-buys`, `top-sells`, `new-positions`, `sold-out-positions`; Δ value includes the quarter's price move on held shares, so Δ shares is the position-change measure.
- `GetInstitutionSummary` — portfolio header for one filer at a `ReportDate`: AUM, position count, top-10 / top-25 concentration, QoQ turnover, latest / prior dates, then its holder profile from regulatory records (entity type and the record that decided it, Form ADV adviser facts with their monthly roster history and the newest Schedule D 7.B.(1) private funds dated by filing, registered funds advised, LEI, SIC), the parent 13F filer that reports its holdings when one is evidenced, and any earlier or later CIK its 13F reports continue under, then its style, turnover and horizon bands for the newest measured quarter on or before the `ReportDate`, each with the measurement and threshold behind it.
- `GetInstitutionStyleHistory` — one filer's measured quarters, newest first (`maxPeriods`, default 8, at most 40): style, turnover and horizon bands with equity value, stock count, active share against the 13F aggregate, top-10 weight, effective positions, trailing annual turnover and value-weighted holding period, the latest quarter's reasons, the thresholds, and the CIK that filed earlier or later quarters across a CIK change. Closed quarters only.
- `GetHolderMix` — a stock or ETF listing's 13F holders split by one `dimension` (`type`, `style`, `turnover`, `horizon`, `aum`, `client`, `pf`, `country`) over the last `maxPeriods` calendar quarters (default 4, at most 12): each bucket's share of common shares per quarter, and for the latest quarter its like-for-like change, new and exited filers and filer count, plus the active holders' like-for-like change beside the index-like books'. Read live from the 13F rows; the open quarter of a primary stock reads as the combined view.
- `GetInstitutionSectorAllocation` — one filer's portfolio grouped by industry / sector for its latest 13F report; stocks lacking a classification collapse into an "Unclassified" row.
- `GetInstitutionBeneficialOwnership` — one filer's Schedule 13D and 13G stakes: its latest filing on each listed security it disclosed, with event and filing dates, shares (restated onto today's split basis), percent of class, the change since its previous filing on that security, a 13D's Item 4 purpose when the deployment describes it, and a status from `Schedule13DGStatus`: current, unconfirmed (no filing in 24 months; the schedule stays in force, so the stake is kept and never assumed sold), below 5% (the final amendment that ends the filer's duty), exited (no shares) or security retired (the issuer no longer trades in the US). Current and unconfirmed stakes list by default; `includeHistory` adds the rest. A filer that files only 13D or 13G resolves like any other.
- `GetInstitutionQuarterlyActivity` — one filer's position changes vs. the prior quarter, bucketed into Initiated / Increased / Reduced / Exited; optional `bucket` filter to a single bucket.
- `CompareInstitutionPortfolios` — 13F portfolio overlap between two filers at their latest common `ReportDate`: Jaccard similarity, dollar-weighted overlap, and a side-by-side stock table with per-fund shares + percent of portfolio.
- `GetInstitutionConsensusHoldings` — combined portfolio of 2-25 filers at their latest common `ReportDate`; stocks ranked by holder count then combined value, with optional `minInstitutions` floor.
- `GetMostHeldStocks` — cross-sectional ranking of stocks by institutional 13F breadth for a quarter, ordered by filer count (default), quarter-over-quarter change in filer count (warming / cooling), or total reported value; includes Δ filers, total value, Δ value, and the stock's share of the 13F universe. `sort=conviction` and `sort=crowding` rank the primary listings of the newest closed quarter with holder signals (`HolderSignalsReader.RankQuarter`); a requested quarter not computed yet snaps to the newest one before it, with a note.
- `GetInstitutionCloneBacktest` — backtest cloning a filer's reported 13F portfolio against a benchmark over a trailing window, rebalancing on the SEC filing lag; uses raw closing prices for each exact listing, excludes dividends, and returns price return, price CAGR, max drawdown, and price-return alpha. Returns are unavailable when the benchmark, or holdings that together exceed 0.05% of a portfolio, cross a captured split without a certified price basis; the reply then names the stock and the split date, adds the last confirmed figures when the filer has a recent score for that window and benchmark, and never shortens the requested window to hide it. Below that the figures leave such holdings out, and the reply names them with their largest share of a portfolio. A listing that ended before a rebalance is not bought. One that ends while the clone holds it stays at its last traded close until the next rebalance or the end of the window; the reply lists each such unresolved exit with its weight and assumes no sale, payout or loss. A company that only changed ticker is named as such.

`StockOwnershipTools` (read through `StockOwnershipReader`, which `HoldingsMcpModule` registers with `AddStockOwnership`):

- `GetOwnershipSignals` — one listing's `StockQuarterlyHolderSignals` row for the newest closed quarter computed at `CalculationVersion` 7 or later, beside the quarter before: filers, conviction holders (the issuer among a filer's ten largest), filers at 5% or more, average and median weight, crowding (shares of high-turnover filers and Form ADV private-fund advisers over shares outstanding, with its percentile among the quarter's listings that at least `MinimumRankedFilers` (10) filers hold), private-fund adviser ownership, 13F shares over shares outstanding and over the estimated free float (shares outstanding less insiders' Forms 3 to 5 balances, 13F filers excluded), Herfindahl, the largest ten holders' share, tenure bands and value-weighted tenure, the estimated holder cost per share with its coverage, the cost gap and the value held at a loss, active holders' like-for-like change, top-fifth FundScore managers' net buying (newest quarter only) and Schedule 13D and 13G filers on record. Then the company's `StockQuarterlyHolderOverlap` peers (operating companies only, one per issuer, shared by every class; an exchange-traded listing has none) and the filers with the highest weight in the listing (read live through `InstitutionalHoldingRepository.Get13FListingValuesAt`). A multi-class or foreign issuer, a secondary listing, a count dated more than two quarters before the quarter end (`CountIsStale`) or one below the 13F shares held (`HeldBeyondCount`) takes no percentage of shares outstanding, and the output says why.
- `GetHolderTargets` — `HolderTargetsReader`: the 13F filers of the overlap quarter holding the company's overlap peers (else the sector's 20 largest operating-company primary listings by 13F value) and no listing of the issuer that quarter (by the presence masks), each peer counted once across its classes and never through a fund listing; a fund (`FundSecurities`) has no targets, ranked by dollars in the peers (`sort=peerValue`) or the peers' share of the filer's book (`sort=peerWeight`), with book size, the three largest peer positions, style band and holder type. Cached 30 minutes per listing, keyed on the quarter's `ComputedAt`.
- `GetAllHolders` — every disclosed holder of a stock or ETF listing: 13F filers, Schedule 13D and 13G filers, insiders (Forms 3, 4, 5, primary listing only) and registered funds (each series' latest N-PORT). `view=default` shows one row per holder from its freshest filing (as-of date, then filing date, then 13F before 13D/G before insider) and nests its other filings, the 13D/G and insider rows its 13F report contains (by CIK and the confirmed `HolderRollup` reporting parent, unless the child filed its own 13F for that quarter) and the fund series its adviser reports (`FundSeriesHolderLink`); zero balances, insider filings older than 24 months and 13D/G filings older than the 13F quarter that covers them are hidden. `view=all` or a `source` filter (`13f`, `13dg`, `13d`, `13g`, `insider`, `fund`, `nonus`) lists rows flat with stale ones flagged; `view=ultimate` groups the summed holders by ultimate parent. Shares are restated onto today's split basis and change compares each row with the same holder's previous filing in the same source; `holderTypes` filters by type. A 13D row notes its Item 4 purpose when the deployment registers an `IBeneficialOwnershipPurposeSource`. A non-US row nests under a 13F filer only on an exact LEI, and one that states only a percentage of voting rights shows a dash for shares and `% Out` and the percentage in its notes.
- `GetOwnershipSummary` — shares and % of shares outstanding held by 13F institutions, insiders (single-class issuers only, leaving out 13F filers, contained holders and the filers and persons of any 13D or 13G naming a 13F filer, followed through filings naming one another), 13D/G-only blocks (uncontained, naming no such covered CIK, not filed by a counted insider, filings naming one another's filers counted once) and the remainder, flagged when negative, with no shares outstanding, % or remainder for a foreign private issuer, whose count is in ordinary shares; funds are shown, never summed. Splits the 13F shares by holder type, style and location; `view=ultimate` adds the largest ultimate parents.
- `GetBeneficialOwnership` — each filer's latest Schedule 13D or 13G for a listing, largest block first, with its change since the filer's previous 13D or 13G and every reporting person's amount, percent and voting and dispositive powers, plus a 13D's Item 4 purpose when the deployment describes it; persons are never additive.

### `mcp.AddInsiderTrading()` — Forms 3 / 4 / 5

`InsiderTradingTools`:

- `GetInsiderTransactions` — recent transactions for a ticker, filterable by transaction code. Above the rows it states totals over every match, not only the page: each type's transactions, insiders and value (Buy and Sell state their value per insider), then for Buy and Sell each insider's days with several prints, holdings combined, and each insider's value over all matching dates (`InsiderTransactionTotals`). A `MIC:TICKER` listing outside the US reads the insider regimes the host's `IListingInsiderSource` covers for it (`monthlyTotals` reads a regime's monthly totals instead), and is answered as uncovered where the host registers no source.
- `GetInsiderOwnership` — current insider ownership summary for a ticker.
- `SearchInsiders` — punctuation-independent all-whole-word search of SEC-filed owner names with a sparse any-word fallback, plus verified public-name aliases such as Jensen Huang → filed `HUANG JEN HSUN`.
- `GetForm144ProposedSales` — recent proposed insider sales for a ticker from SEC Form 144 notices: seller, relationship to the company, shares and aggregate market value to be sold, percent of shares outstanding, approximate sale date, broker, and filer remarks such as a stated 10b5-1 plan.
- `GetInsiderTradingPlans` — the trading plans a company's directors and officers adopted or terminated, as its 10-Q and 10-K disclose them under Regulation S-K Item 408(a): insider and title as stated, action, Rule 10b5-1 or other arrangement, adoption, termination and expiration dates, length in days, shares covered and the report's description of the terms. Read from the report's own tags by `InsiderTradingPlanWorker`.

### `mcp.AddSec()` — SEC filings

`DocumentTextTools`:

- `ReadDocumentLines` — read a slice of a normalized SEC document by line range.

`RagSearchTools` (BM25 lexical ranking is always available; embeddings add semantic ranking; exact mode does literal matching):

- `SearchDocuments` — hybrid BM25 and semantic search across indexed SEC documents, optionally scoped by `ticker` (a bare ticker is the US listing; `MIC:TICKER`, such as `XPAR:AIR`, reads that listing's issuer); without embeddings it retains ranked BM25 results. `match: phrase` returns only excerpts containing the exact phrase.
- `SearchDocument` — semantic or exact literal search inside a specific document. A host that registers a `PassageWordCounts` list, as `Equibles.Mcp.Server` and `Equibles.Web` do, ranks that document's own passages in memory by the BM25 index's word splitting and formula, with the list saying how common each word is. Query syntax, a text over 500 characters, a document over 2,000 passages and a failed read go to the index, as every search does in a host without a list.
- `ListFilings` — list stored filings newest first, market-wide or for one company (a bare ticker or `MIC:TICKER`, whose list includes its ESEF reports and any filing registers the host's `IListingFilingSource` covers for it), with date, document-type, exact 8-K item-number, and register `query`/`regime` filters. The Reporting For column shows `—` when the filing states no period. When the host registers an `IDocumentExcerptLinkBuilder`, rows add a Link column with each filing's public page.

`FailToDeliverTools`:

- `GetFailsToDeliver` — FTD records for a ticker over a date range.

`FormDTools`:

- `GetFormDOfferings` — recent exempt offerings (Regulation D private placements) for a company from SEC Form D notices: offering amount, amount sold (dollar figure or `Indefinite`), minimum investment, investor count, claimed exemptions, and amendment flag.
- `SearchFormDOfferings` — Form D offerings market-wide, including private companies and funds with no listing: the latest notice of each offering (by SEC file number), filtered by issuer name words or CIK, industry group and filing dates.

`CrowdfundingTools`:

- `SearchCrowdfundingOfferings` — Regulation Crowdfunding offerings market-wide, the latest C or C/A of each, filtered by issuer name or CIK, funding portal name or CIK, security type, state, target amount range and filing dates.
- `GetCrowdfundingOfferings` — every crowdfunding notice (C, C/A, C-U, C-AR, C-TR, C-W and amendments) of one filer by CIK or ticker, or of one offering by SEC file number, newest first, with the reported financials.

`NportTools`:

- `GetFundsHoldingStock` — reverse lookup: the registered funds and ETFs holding a given stock, matched by CUSIP plus ISIN-only lines without a valid CUSIP for US listings (and by ISIN for a listing outside the US, `MIC:TICKER`), against each fund series' most recent NPORT-P report (so an exited position never shows as current). Returns registrant and series, reporting period, position size, USD value, share of the fund's net assets, and payoff profile (Long/Short), largest positions first.

`FundDirectoryTools`:

- `SearchFunds` — punctuation-independent all-token search of the tracked registered-fund directory by series, ticker, or registrant, with a sparse any-token fallback; verified share-class aliases such as VOO/VFIAX resolve their SEC series. Returns profile id, net assets, stored holding count, full reported count when available, and latest report date, largest first; some multi-series trust reports retain only tracked-stock positions. An empty result is a coverage result: NPORT-P covers registered management investment companies and ETFs organized as unit investment trusts, money market funds and small business investment companies do not file it, and fixed-income-only trust series can be absent because directory entry requires a tracked-stock match.
- `GetFundProfile` — one registered fund's profile and largest stored holdings from its latest NPORT-P report, or from the report dated in `month` (`YYYY-MM`), addressed by the same exact identifiers and verified aliases as `SearchFunds`; uses the directory's `LatestNportFilingId` and reads the report facts, stored count and holdings page in one database statement. A month without a report answers the report dates stored. Coverage is full only for equal stored/reported counts, partial for fewer stored rows, and unknown for missing or inconsistent counts. A row the report marks as mostly securities-lending cash collateral is labelled in its category cell, and one line totals those rows over the whole stored schedule. A derivative is named by its filed terms, and a page holding one carries a notional column in the contract's own currency. A page where a row states a debt section (N-PORT Item C.9), or that mixes rows read as having none with rows never read, carries one debt-terms column, worded by `NportDebtTerms` as on the web tab: it tells a row never read from one with no section and one whose terms are unavailable, and a line under the table counts the shown rows never read.

`NCenTools`:

- `GetFundNcenReports` — operational data for a fund, ETF or closed-end fund from SEC Form N-CEN annual reports: registrant classification, Investment Company Act file number, reporting period, first/last-filing flags, the latest filing's named service providers, an exact filed-name provider timeline, and the net asset value and market price per share a closed-end fund states for its fiscal year end with the premium or discount they imply. Uses the same exact fund identifiers and verified aliases as the directory. Per-share figures require a matching accession, reporting period and registrant. A series must match its SEC series ID. A standalone N-2 filing must cover one fund without a series ID. A ticker must identify the issuer's single qualifying common security. Each report and amendment uses only its own positive amounts. Missing or ambiguous matches show "not available" and missing amounts in matched reports show "not stated". N-CEN is registrant-level and currently ingested through tracked issuer feeds, so a series in an untracked multi-series trust can resolve but still have no N-CEN report on record.

`InvestmentAdviserTools`:

- `SearchInvestmentAdvisers` — punctuation-independent all-token search of tracked SEC Form ADV legal/business names with a sparse any-token fallback; returns CRD, main office, regulatory AUM, and employee count, largest by assets first.
- `GetInvestmentAdviser` — full Form ADV profile for one adviser by Organization CRD number: legal and business names, SEC file number, main office, website, regulatory AUM (discretionary, non-discretionary, total), employee count, and fee structure.

### `mcp.AddFinancialFacts()` — XBRL facts

`FinancialFactsTools`:

- `GetFinancialFact` — time series for one XBRL concept (e.g. `us-gaap:Revenues`) on one ticker, with the exact period start/end and a coverage warning when the alias materially trails the company's other structured facts. A missing fourth quarter of an additive flow is the shown year less its three shown quarters, only where one concept states all four as shown, with each period's version chosen by source priority and filing vintage first (`FourthQuarterProof.Witness`, `FilingVintage`). Where the year was restated, or its report restated the year before it, the three quarters must also be stated alike by the best filing since the latest change to the annual basis, even when a later report repeats the annual value (`FilingVintage.Refuses`); otherwise the fourth quarter stays absent, unproven rather than known to be wrong. For an unchanged year, the same tag can also prove three revised quarters if each was refiled after the year and their sum exactly matches an unchanged nine-month total repeated at or after the last of those filings. The repeated total dates the calculation (`FilingVintage.ConfirmedNineMonths`). Only figures a filing states count: a depreciation sum confirms nothing, and a bank's sum only where one filing states both of its lines for every period and each line is confirmed by itself (`BankSumParts`). A remainder ten times the largest quarter is refused as another scale, and the quarter leaves when the year shown is replaced by another figure (`DerivedFourthQuarter.WithoutReplacedYears`). A host that registers `AsFirstFiledRevenueQuarterOptIn` shows that quarter of revenue as first filed instead, marked "(derived, as first filed)": the year from its own annual report less the first three quarters as first filed. The option only adds a quarter that is missing or marks one at the same figure: one shown without it keeps its amount, one that later filings confirm keeps its sources and date too, and a noted figure keeps its place (`FirstFiledReleaseChecks.TakesOver`). A quarter that left with a year a later report restates is one it can add, where that year's own report and the release prove it. It shows none where a quarter was revised before or after that report, the report recasts the year before, or the year is of another scale or sign than its quarters (`FirstFiledFourthQuarter`). Revenue, like the other nonnegative lines, never derives below zero. A year a later annual report restates under another revenue tag shows that report's figure, only where its stored income statement presents the row as the headline and states the exact period (`LaterReportRevenue`); quarters keep the year as its own report filed it, and a line under the table names the restated years, whose quarters may not add up to them. A bank that prints its total noninterest income but tags it `OperatingIncomeLoss` gets that quarter's or year's revenue from its own stored income statement (`BankStatedTotals`): net interest income plus the printed total. The line has to be named total noninterest income under that heading, every column of the consolidated statement has to close on it to the last digit, and the filing's own facts have to state the same figures for the same dates. It only fills periods a finished reading leaves empty, in years without revenue on another measure, so nothing is worked out from it, a fourth quarter included. Each figure carries the filing and day that prove it, a later report's comparative column too, and a period its filings total differently stays empty in the current reading. A comparative quarter keeps the first unambiguous fiscal label for its exact span, established by the time the filing proves the total. The earliest-available reading keeps a proven printed total when the standard tag first appears in a later filing. The operating-income line itself stays as tagged. A bank statement that expressly identifies the standard noninterest tag as a component can supply its separately printed total once the same column reconciles it. A history established on net interest keeps that measure when a later filing also states a before-interest total for the same year. Direct tag reads still show the filed figures, and a quarter is worked out only from compatible components. A statement quarter can use a complete compatible filing chain, and cannot use a fee or a component the filing contradicts. A host that registers an `INotedFigureSource` has the figures it holds outside its facts shown for the periods no other row covers, each with its filing, a mark and the host's note under the table. They come from no selection and enter none: every other row, its label and its notes stay as they are without them. A fact stored for the period comes first even where the reading shows none for it. A per-share figure or a share count is printed as the host gives it, and is restated for later splits only from the share basis date the host states (`NotedFigure.ShareBasisDate`). A figure whose dates do not fit its fiscal period is left out with a logged warning. `asOriginallyReported` reads the earliest filing on record for each period and never moves its date, form or accession. The `Source Report` column (`SourceReports`, and `SourceReport` on each captured row) compares the period's end with the period the stored filing says it covers (`Document.ReportingForDate`): equal is the period's own report, or an amendment of it by its form, and an end at least a quarter later is a later report. Everything else, a filing that is not stored or states no period included, reads `earliest available`. Filing dates and the other figures in the filing are never used to decide it. A bank's quarter whose two lines are tagged in two reports (`BankSplitQuarter`) carries the date, form and accession of the later one, in every tool and in each fourth quarter worked out from it, since neither report shows the total alone. Interim sums stand beside an annual total only where that report's own two lines add up to it within one unit of their rounding, each interim is on the year's scale, and no filing under any fiscal stamp states the year at another figure (`BankAnnualBasis`). A fourth quarter taken from such a total leaves with it when another figure replaces the year. Where a bank's tagged figure is smaller than one proven component (`BankSumProof.WithholdsRevenueComponent`), no figure is shown, and a line under the table, or the empty answer, names those periods instead of saying that no revenue line is tagged.
- `CompareFinancialFact` — same concept compared across multiple tickers, by fiscal year or (`basis` `calendar`) lined up by calendar year. Annual revenue reads the same later-report rule as `GetFinancialFact`. A bank's printed total (`BankStatedTotals`) is compared as the history shows it. It never reads an `INotedFigureSource`: a company with only a noted figure is skipped as having no data. A bank whose tagged figure cannot cover the total is skipped with that reason.

Hosts reading a single bank quarter can call `BankTopLineFacts.Components.ReadQuartersOnAnotherBasis` with the canonical rows already read at the same knowledge date and filing mode. It returns separately supported net quarters, both filing facts, and the before-interest annual figure that explains their exclusion from the series. Use the quarter on its own basis. The series and its derived totals keep their existing basis.

Both tools and API hosts using the shared concept catalog can read these additional balances when the host supplies EDINET or DART exchange disclosures. The catalog does not download reports.

- `shares-issued` gives the legal count of ordinary shares including treasury stock, as filed on each period end. A publisher must prove a single class and use the custom QName `edinet:SingleClassOrdinarySharesIssued` or `dart:SingleClassOrdinarySharesIssued`. An IFRS note cannot establish that scope. A later split leaves both counts as filed. For example, 100 shares before a two-for-one split and 200 afterwards do not establish growth. Never compute changes or ratios across incompatible bases or substitute these counts for `shares-outstanding`.
- EDINET lines include `short-term-loans-payable`, `current-portion-of-long-term-loans-payable`, `long-term-loans-payable`, `current-portion-of-bonds`, `bonds-payable`, `commercial-paper`, `current-borrowings-excluding-bonds` and `noncurrent-borrowings-excluding-bonds`.
- DART lines include `dart-short-term-borrowings`, `short-term-borrowings`, `current-portion-of-long-term-borrowings`, `other-current-borrowings-and-current-portion-of-other-noncurrent-borrowings`, `long-term-borrowings-gross`, `current-bonds-issued`, `current-portion-of-convertible-bonds` and `noncurrent-portion-of-noncurrent-bonds-issued`. The two short-term lines keep the DART and IFRS account identifiers separate.
- Each borrowing line uses its reported currency and answers only for itself. No sum of these lines supplies `short-term-debt` or `long-term-debt`. Use `interest-expense` for the income statement charge. A cash-flow interest add-back alone cannot supply it. The existing `depreciation`, `amortization-of-intangibles` and `depreciation-and-amortization` concepts retain their own scopes.

API hosts should return the period end with every issued count, use `FactSplitRestatement.AsFiled` to label its split basis, and include `RegulatorBalances.IssuedBasisNote` in histories and comparisons. A known historical basis is distinct from unresolved split attribution. The MCP capture carries the date, `AsFiled`, the note and any refusal of a one-year or five-year change across a split.

Both tools tell an `INotedFigureSource` the day they answer for (`NotedFigureReadContext.KnownOn`, null for today) before it chooses its figures, so a filing after a statement's `asOf` day cannot take away what was open then; what was filed after that day is still left out. Of the figures for one flow period, those with the latest end count. Where filings date the period up to seven days apart and the host proves it with a key (`NotedFigure.PeriodGroup`), the form, concept and filing decide among all of them, and the row prints the chosen filing's own dates. A fact stored for any of those days comes before all of them. A key joins no balances and no two fiscal labels. Reports that date the same year under labels of their own are one row in a history, the earliest label's, also where only another label's key ties their dates, as long as the two rows start and end within seven days of each other. One whose figures lie further apart is refused with a logged warning, and they are read as without it. A statement takes a figure of a near day only from a group of its own fiscal label; another label's figure counts there only where it ends on the statement's day. One filing with both ends or two starts is read by the later end, then by the earlier start. If it is given two different amounts for the same concept, label and dates of a group, neither is shown and a warning is logged.

When an answer includes a preliminary earnings-release figure, that figure takes precedence over a noted figure
for the same line and reporting span. The tools choose the preferred note before applying release precedence,
and resolve the overlap before counting history results or choosing the statement period. A release pointer or a
preliminary figure excluded by the request leaves the noted figure eligible. A quarter and a year-to-date span can
end on the same day and cover different periods.

`FinancialStatementTools`:

- `GetFinancialStatement` — full income statement / balance sheet / cash flow for a ticker + fiscal period, anchored to one actual period end. Quarterly currency flows are discrete quarters; a missing quarter is derived only by exact subtraction of compatible cumulative facts and marked in the `Basis` column. Only an explicit `period="Q4"` offers a fourth quarter for a year with no Q4 stamp: reported fourth quarters come first (a discrete quarter filed under the year's stamp is promoted), then each additive line without one is its concept's year less its three quarters in one currency and accounting basis, never a proven revenue total less an unproven part (`StatementFourthQuarter`), revenue as first filed under the same registration (basis "Derived quarter (as first filed)"), where a second revenue tag stands in for a withheld one only if it states the same year and did so before the restatement, or filings since state its quarters alike; EPS, share counts and ratios need a reported quarter, and the Q4 balance sheet is the sheet stated at the year's measured end. An explicit revenue statement can use the filed nine months where repeated first-half figures disagree with the first two quarters beyond rounding and the third quarter in the nine-month filing confirms the total exactly (`StatementNineMonths`). Under proven revenue totals only the year and those nine months have to compare, since the result is made of nothing else. Both statement calculations from nine months are dropped where either of the next two annual reports changed the year or those nine months. This does not change any discrete quarter or the fact history. The default period never lands on a derived fourth quarter. A bank's revenue line shows the printed total (`BankStatedTotals`) the fact history shows; read as of a past day, only from a report filed by then. A figure the filing gives only outside its income statement (a note total over costs the statement states in parts) is listed last with the basis `Outside the statement`. With an `INotedFigureSource` registered, a line nothing else fills shows the figure the host holds outside its facts for that exact period, with the host's own basis, its filing and the host's note; no other line, derived quarter or half-year is worked out from it, and a period only such figures state is offered too.

`RevenueBreakdownTools`:

- `GetRevenueBreakdown` — revenue disaggregated by business segment, geography, and product/service from the dimensional XBRL facts the issuer tags in its own filings (US GAAP or IFRS axes, amounts in the reporting currency as filed), plus reported segment operating income and a mechanically derived same-folded-member/exact-period operating-margin table: annual fiscal years only, latest restated source values, one table per axis the company reports; missing cells are never estimated.

### `mcp.AddCongress()` — congressional trading

`CongressTools`:

- `GetCongressionalTrades` — disclosed securities transactions for a ticker across all members; the Asset column identifies stock, option, bond, or another filed instrument.
- `GetMemberTrades` — disclosed securities transactions by one member of Congress, including the filed Asset instrument and the member's party on each transaction date.
- `SearchCongressMembers` — punctuation-independent all-token roster search with a sparse any-token fallback, plus verified public-name aliases such as Dan Crenshaw → filed Daniel Crenshaw; optional chamber filter. Each row carries the member's current party (its latest term).
- `GetMemberNetWorth` — a member's net-worth history from annual financial disclosures, reported as yearly min–max bands (electronic filings only).

### `mcp.AddFred()` — FRED economic indicators

`FredTools`:

- `GetEconomicIndicator` — observations for a FRED series (e.g. `DGS10`, `UNRATE`), with units, frequency, and seasonal-adjustment metadata; `transform` `yoy` adds each observation's change from a year earlier.
- `GetLatestEconomicIndicators` — latest snapshot across the curated macro indicators.
- `SearchEconomicIndicators` — punctuation-independent all-token search across tracked series IDs, titles, and categories with a sparse any-token fallback, plus standard aliases such as fed funds rate, jobless claims, payrolls, yield curve, and core CPI. Each result includes seasonal adjustment, latest observation date, and exact UTC series-sync time; an empty result says only that the curated tracked set has no match.
- `GetEconomicCalendar` — scheduled and recent US and Canadian macro release dates (CPI, Employment Situation, GDP, FOMC decision days, …), narrowed by `country` and the FRED series each updates; defaults to the next 30 days. A window past the stored dates of a High or Medium release names that release and its last stored date.

### `mcp.AddStockPrices()` — daily OHLCV + technical indicators

`StockPriceTools`:

Price functions resolve the exact authoritative listed symbol. Primary and secondary U.S.
exchange listings keep independent series, so `GOOG` never substitutes `GOOGL` and `BRK-A`
never substitutes `BRK-B`; dot share-class spelling such as `BRK.A` resolves to `BRK-A`.

- `GetStockPrices` — daily OHLCV + `AdjustedClose` for a ticker over a date range. A stored `AdjustedClose` at or below zero spoils every earlier one of its listing, so readers take the value from `AdjustedCloseBoundary` (`LoadAdjustedCloseBoundaries` for many listings), never from the column; the withheld part prints as a dash, and `Close` never fills it. `interval` rolls the rows up into ISO weeks or months through `PriceBarAggregation`, given the days from `StoredBarSplitBoundaries` that no bar may combine sessions across: a US series' splits without an applied price reconciliation or with an immaterial ratio, every split of a listing elsewhere, and every split of unknown attribution. A verdict on closes alone does not lift one, since it proves nothing about volume. A divided week or month returns its latest traded part, partial, with its place in `PriceBar.Segment`; `includeAllSegments` returns every part. A host that verifies stored prices can register `IPriceDiscrepancySource` to divide a US listing's bars at confirmed price discrepancies as well, which are always named as such and never as splits; none is registered here, and an unconfirmed step divides nothing.
- `GetLatestClosingPrices` — latest dated close for one or more tickers. Change requires the preceding local session. A host can supply dated closures and special sessions for each released pair through `IVenueSessionCalendarSource`. Outside its coverage the regular trading week applies and missing weekdays never count as holidays. Only a flat zero-volume copy of the preceding close on a confirmed closure can be skipped. `ICloseSessionGapSource` can also name a missing session and withhold the change.
- `GetDividendHistory` — declared cash-dividend history by ex-date for an exact stock or ETF listing; share classes and fund series of one filer never share payments. Where the source classifies its payments, each row names its kinds and the part that returns capital. A payment converted from the currency it was declared in shows the declared amount and the official rate in a "Converted From" column.
- `GetTechnicalIndicators` — up to 10 technical indicators for a ticker over a date range, in one table aligned by date: `indicators` takes ids with optional parameters, such as `rsi, sma(50), macd(12,26,9), bbands(period=20,stdDev=2)`. Each indicator warms up on its own fixed span of earlier history, so a value never depends on the range's start or on the other indicators asked for; a value whose look-back crosses a captured split is left out, unless it reads prices alone and the stored closes were judged to run through that split. The catalogue lives in `TechnicalIndicatorCatalog` (`Equibles.Prices.Repositories.Technicals`). `market` (default `stock`) reads another daily market, by its name or one of its aliases, when a deployment registers an `ITechnicalIndicatorMarket` for it; this repository registers none.
- `ListTechnicalIndicators` — every indicator `GetTechnicalIndicators` serves, with its parameters, bounds, defaults and columns.

### `mcp.AddShortData()` — FINRA + SEC FTD

`ShortDataTools`:

- `GetShortVolume` — daily short-volume time series (FINRA).
- `GetShortInterest` — bi-monthly short-interest reports for a ticker.
- `GetShortInterestSnapshot` — latest short-interest snapshot across tickers.
- `GetLargestShortVolume` — stocks with the largest daily short volume for a single trading day (defaults to the latest available), sorted by short volume descending.
- `GetShortSqueezeScores` — stocks ranked by a composite short-squeeze score (0–100, highest first): the equal-weight mean of peer-relative percentiles for short interest as a percent of shares outstanding, days to cover, and the recent change in the short share of total volume, computed across every stock reporting short interest at the latest FINRA settlement date (`ShortSqueezeScoreManager.Compute`).

`OffExchangeVolumeTools`:

- `GetOffExchangeVolume` — weekly off-exchange (dark-pool / OTC) volume per ticker from FINRA OTC/ATS Transparency data: ATS volume and trade count, non-ATS OTC volume and trade count, and the ATS + non-ATS OTC total. Responses containing a week before 2025-08-11 warn that the historical row may include volume from a case-variant sibling security that can no longer be re-imported.

### `mcp.AddCftc()` — CFTC Commitments of Traders

`CftcTools`:

- `GetCftcPositioning` — non-commercial / commercial / non-reportable positions over time for a contract.
- `GetLatestCftcPositioning` — latest weekly snapshot across all tracked contracts.
- `SearchCftcMarkets` — token-AND search of the curated CFTC contract set by name/code, plus common contract names and standard futures symbols such as WTI/CL and ES.

### `mcp.AddCboe()` — CBOE indicators

`CboeTools`:

- `GetPutCallRatios` — put/call ratios by category (equity, index, total, VIX, ETP).
- `GetVixHistory` — daily VIX OHLC history (1990-present once backfilled).

### `mcp.AddGovernmentContracts()` — federal contract awards

`GovernmentContractsTools`:

- `GetGovernmentContracts` — federal contract awards (USAspending.gov) won by one public company, with the government-named recipient, awarding agency, total value, outlays when reported, period dates, and description.
- `GetTopGovernmentContractors` — rank public companies by total federal contract dollars awarded over a date range.

### `mcp.AddFdaCatalysts()` — FDA advisory-committee meetings

`FdaCatalystTools`:

- `GetFdaAdvisoryCommitteeMeetings` — scheduled FDA advisory-committee (AdComm) meetings from the FDA.gov calendar — the regulatory catalyst dates that move biotech and pharma stocks.

## Tool implementation conventions

- Every tool method runs through [`McpToolExecutor.Execute`](../../src/Equibles.Mcp/McpToolExecutor.cs), which wraps the body in a try/catch and logs failures.
- Failures are reported via the injected `ErrorManager` so they show on the Status dashboard.
- On failure, `McpToolExecutor.Execute` returns a safe `"An error occurred while executing <ToolName>..."` string instead of throwing across the MCP boundary.
- Tool classes carry `[McpServerToolType]`; tool methods carry `[McpServerTool(Name = "...")]` + a `[Description]` so the MCP client gets a usable schema.
- Tools return Markdown-formatted strings (tables for tabular data, headings for grouped output). The MCP transport ferries strings; no binary payloads.
- Tools call repositories directly for reads. Writes are not exposed through MCP — the surface is intentionally read-only.
- Date parameters accept `YYYY-MM-DD`; `null` / missing defaults to "latest available" (each tool documents its own default in its `[Description]`).

## Auth

- `IApiKeyValidator` ([`Equibles.Mcp.Contracts.IApiKeyValidator`](../../src/Equibles.Mcp/Contracts)) controls whether the API-key check is enforced.
- The MCP host registers [`SimpleApiKeyValidator`](../../src/Equibles.Mcp.Server/SimpleApiKeyValidator.cs), which reads `McpApiKey` from configuration.
- When `McpApiKey` is empty or unset, `IsEnabled = false` and `ApiKeyMiddleware` lets every request through.
- When enabled, requests must include `Authorization: Bearer <key>`. Malformed or missing headers get a 401 with a JSON body — never an unprocessed pass-through.
- Custom validators can replace `SimpleApiKeyValidator` by registering a different `IApiKeyValidator` implementation in the host's `ConfigureServices`.

## Adding a new MCP tool

- Add the method to the existing `*Tools` class for that module (single tool class per module is the established pattern; only split when the surface grows past ~5 methods).
- Apply `[McpServerTool(Name = "ToolName")]` + `[Description("…")]` on the method, `[Description("…")]` on every parameter.
- Wrap the body in `McpToolExecutor.Execute(...)` so failures are logged + surfaced via `ErrorManager` instead of crashing the MCP request.
- Return Markdown; prefer ≤8 columns for chat readability, but retain required attribution or evidence fields when parity needs a wider table.
- No host change required — `AssemblyMcpModule<TMarker>` discovers the new method via `WithToolsFromAssembly` on the next startup.
