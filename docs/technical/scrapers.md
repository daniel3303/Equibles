# Scrapers and Integrations

## European ESEF report history

- ESEF capture matches source LEIs to verified issuers without a SEC CIK.
- Future reporting periods in index metadata are rejected before selection; completed reports must not be masked by an erroneous future date.
- A reporting period later than the index's stated receipt date remains invalid even after that period becomes historical.
- Future receipt dates are excluded before selection and cannot become stored filing dates.
- Select one report per source-stated reporting period, newest first, using the existing deterministic country and validation ordering.
- Capture at most one missing period per issuer per cycle; issuers missing their latest report take priority over historical backfill.
- Stored reports and terminal size refusals do not block earlier periods or consume download budget.
- An HTML size refusal makes the index's exact `json_url` eligible on the next cycle; the refused HTML is not downloaded again.
- An inline report is read up to the client's 160 MB ceiling, JSON up to the 50 MiB envelope limit, both under the shared host pacing. An inline report past 50 MiB is stored only when it proves an annual report whose figures fit the envelope, with the original beside it; any other is recorded as refused at the 160 MB ceiling. A JSON size refusal closes that filing until its representation or ceiling changes.
- Preserve the HTML URL and ceiling independently when recording a JSON refusal; a changed JSON URL must not redownload unchanged oversized HTML.
- Require conflict-free facts at the indexed period and reject later supported issuer periods; a comparative alone cannot validate a misaddressed report.
- JSON capture retains the original bytes and source URL, with no invented retrieval text; unsupported or mismatched issuer/period evidence stays retryable.
- Structured recovery publishes only unqualified standard IFRS facts with an exact ISO 17442 issuer identity; dimensional, custom, unsupported numeric and timezone-bearing period shapes remain unavailable.
- xBRL-JSON values are already scaled; `decimals` describes precision, and midnight instant/end timestamps map to the preceding inclusive calendar date.
- Recovery is recurring reconciliation, not a one-time script; no extraction-version bump replays already captured HTML documents.
- An ESEF index entry does not establish annual reporting: tagged interim reports use the same format.
- Validate inline XML namespaces in scope before annual classification and fact extraction; ambiguous rebindings, spoofed instance namespaces and elements reached through an alias the shared parser cannot read keep the general type and refuse financial-fact publication. A second prefix declared for a structural namespace but used on no element (measure text such as `xbrl:shares` resolves through declared namespaces) is accepted. A default inline-XBRL binding is accepted for text blocks; a numeric fact without the literal `ix` prefix still refuses the report. A default dimension binding is accepted only on an `explicitMember`, which the parser reads through its in-scope default namespace. Two prefixes that differ only by letter case (`ref` and `REF`) are two prefixes: `EsefCaseOnlyPrefixes` renames one before parsing, in the reader and at import, because the HTML parser and the stored tag of a filer's concept both ignore case. No other report is copied. A new prefix is one the report names nowhere, so an undeclared one still resolves to nothing. A standard prefix such as `ifrs-full` stays with the one namespace that is that vocabulary by its whole address and release (`StandardXbrlPrefixes`); with none or two, and past the limits of `EsefRewriteBudget`, the report is refused.
- Every refusal names its rule and, where one is at fault, the prefix (`EsefRefusal`). The facts sweep logs a refused report once, spends its tries and reads it again only when `XbrlFactExtractionService.EsefRefusalReplayVersion` rises (a reading that then fails for another reason keeps its other tries); a failure of any other kind keeps its retries.
- Unit measures resolve from ISO 4217, `xbrli:pure`/`xbrli:shares`, or any other declared namespace (the XBRL Unit Type Registry or an issuer extension such as an employee count); a bare name that reads as a currency code, `pure` or `shares`, or one bare name declared in two namespaces, still refuses the report.
- Retain refused originals for diagnosis; the extraction guard prevents new unsupported facts but does not remove previously stored rows or replay the completed corpus.
- Classify a captured report as annual only with matching unqualified, conflict-free IFRS annual-duration and instant facts at its indexed end, and no later supported issuer facts.
- Keep other captured reports as the general `EsefReport` type; preserve their envelope, financial extraction, normalization replay and history deduplication.
- Initialize a missing fiscal calendar only when the currently captured report proves the latest indexed annual period; an unread latest report or an older backfill cannot supply that evidence.
- Existing fiscal metadata remains unchanged; correcting historical report types, fiscal calendars and fact labels requires a separate source-backed repair.
- Historical ingestion is recurring reconciliation: subsequent cycles discover missing periods, and a fully captured issuer makes no report requests.
- Capturing an XBRL envelope queues existing financial-fact extraction; capture counts alone do not prove published financial coverage.

How the `*.HostedService` workers ingest data, how the `Equibles.Integrations.*` HTTP clients talk to upstream APIs, and how the deduplication ledgers keep re-runs idempotent.

## Retained SEC originals

- Live capture and the original-document backfill share `AsFiledHtmlDocumentTypes.Supported`: 8-K, 10-K, 10-Q, 20-F, 40-F, 6-K and their amendments.
- Periodic reports retain their primary HTML and referenced images even without an HTML exhibit; 8-K stitching still requires a displayable exhibit.
- The backfill selects supported reports below the current builder version, with a known CIK, a stored or recoverable accession, and fewer than five failed attempts.
- Reporting dates do not limit the backfill; completed captures stay complete when a new form is added to the supported set.
- Original capture preserves the separate XBRL envelope and derived financial facts; image requests retain the shared SEC pacing and existing count/byte limits.

## Structured SEC submissions

Form 144, Form D, N-CEN and NPORT-P accept an `edgarSubmission` XML root with or without a
namespace prefix. The parser skips non-XML submissions and documents with a different root. It
reports malformed XML that has an `edgarSubmission` opening tag. Once a filing is stored, the issuer
feed can skip its accession before downloading the submission again.

## Two-layer shape

- **HostedService** — orchestration. Inherits `BaseScraperWorker`, decides what to fetch and when, persists rows through repositories / managers.
- **Integrations** — outbound HTTP. Plain client classes (`SecEdgarClient`, `FredClient`, `EquiblesApiClient`, …) that know nothing about EF, repositories, or workers — pure protocol code.

The split keeps the database concerns and the protocol concerns testable in isolation. An integration client returns DTOs; the HostedService maps DTOs onto entities.

## Worker base — [`BaseScraperWorker`](../../src/Equibles.Worker/BaseScraperWorker.cs)

Abstract `BackgroundService` that every scraper extends. Subclass surface:

| Member | Role |
|---|---|
| `WorkerName` | Log prefix + error-source label. |
| `SleepInterval` | Time between successful cycles (typically 24h). |
| `ErrorSource` | The `ErrorSource` smart-enum used when reporting failures. |
| `DoWork(stoppingToken)` | The actual work for one cycle. |
| `ValidateConfiguration()` | Optional gate; return `false` to short-circuit the loop on missing config. |

Built-in behavior:

- One try/catch per cycle. Unhandled exceptions go through `ErrorReporter.Report(ErrorSource, "<Worker>.DoWork", ...)` and the loop sleeps to the next cycle instead of crashing the host.
- `OperationCanceledException` during shutdown logs and exits cleanly — never reported as an error.
- `RequestRetrySoon()` — sets a flag mid-cycle that swaps the next wait from `SleepInterval` to `NotReadyRetryInterval` (default 2 minutes).
- Used when a dependency isn't ready yet (e.g. cold-start race where `CommonStock` hasn't been seeded).
- The flag resets at the start of every cycle.

### A cycle longer than the time between restarts

A worker whose cycle has several parts passes them to `RunSteps(steps, stoppingToken)` as [`WorkerStep`](../../src/Equibles.Worker/Steps/WorkerStep.cs)s instead of calling them in a row. The [ledger](../../src/Equibles.Worker/Steps/WorkerStepLedger.cs) stores the round in the worker's `BackfillState` row, so a restart continues at the first declared step the round has not finished. A step that a release adds or moves therefore runs at its place in the open round, before the steps that read it.

- Every round runs every step once, in the declared order. Each step decides for itself whether it has work.
- `Requires` names the earlier steps whose finished output a step reads. When one of them did not finish in the same round, the step is left out of that round. Declare nothing for a step that only comes later.
- Let a step's failure escape. It keeps its place and is tried three times, after one and five minutes; then it reaches the Errors page, the steps that do not read it still run, and the round closes as incomplete.
- A step that works in pieces calls `SavePlace` after each stored piece and starts from `Place`; a piece must be safe to repeat. A long step without a place starts over at every restart and holds back the steps after it. `PlaceOutlivesRound` keeps the place for the next round.
- The process that loaded the round last owns it. An older one finds its next write refused, stops the round and sleeps its `SleepInterval`.
- `HoldingsScraperWorker` is the reference use.

Subclass-specific extras (worth knowing because they show up in multiple workers):

- `WaitForNextCycle(interval, stoppingToken)` — override hook to interrupt the sleep on an external signal.
- [`HoldingsScraperWorker`](../../src/Equibles.Holdings.HostedService/HoldingsScraperWorker.cs) uses `WaitForNextCycle` to wake immediately when `HoldingsRescanSignal` fires after a `StockCusipChanged` event.
- Per-attempt retry delays exposed as `protected virtual` properties (e.g. `RetryDelays = [30s, 2m, 10m]`) so tests can collapse them without changing production.

## Integration clients — [`Equibles.Integrations.*`](../../src/Equibles.Integrations.Common)

Each upstream source has its own integration project:

| Project | Upstream |
|---|---|
| `Equibles.Integrations.Sec` | SEC EDGAR (filings, FTD, submissions JSON, XBRL companyfacts) |
| `Equibles.Integrations.Fred` | Federal Reserve Bank of St. Louis FRED |
| `Equibles.Integrations.EquiblesApi` | The install's Equibles account (`api.equibles.com`) |
| `Equibles.Integrations.Finra` | FINRA API |
| `Equibles.Integrations.Cftc` | CFTC Commitments of Traders |
| `Equibles.Integrations.Cboe` | CBOE indicators |
| `Equibles.Integrations.GovernmentContracts` | USAspending.gov federal contract awards |
| `Equibles.Integrations.Wikidata` | Wikidata SPARQL endpoint (company metadata discovery) |
| `Equibles.Integrations.Common` | Shared infrastructure — `RateLimiter` plus the `RetryBackoff` exponential-backoff formula and the `HttpRetry.Send` 429/5xx retry helper |

Every client follows the same shape: one interface + one implementation registered via `[Service(ServiceLifetime.Scoped, typeof(IXxxClient))]` (the AutoWire attribute from `Equibles.Core.AutoWiring`). The interface lives in `Contracts/`, the DTOs in `Models/`, and the wire/transport details in the client class itself.

### Rate limiting — [`RateLimiter`](../../src/Equibles.Integrations.Common/RateLimiter)

- `IRateLimiter` exposes `WaitAsync()` + `PauseFor(TimeSpan)`.
- Each client owns a `static readonly IRateLimiter` configured for its upstream's published (or reverse-engineered) limit.
- `WaitAsync()` blocks until the sliding-window counter allows another request; calls itself recursively after the delay so a long pause never silently lets a request through.
- `PauseFor(TimeSpan)` extends the no-go window — used when the upstream returns `429` to widen the cooldown beyond what the steady-state counter would impose.
- The pause is monotonic: a later, shorter pause never shortens an already-set later deadline.

### Retry pattern

Two retry shapes appear across the clients; pick by upstream behaviour:

- **Bounded exponential backoff** (FRED, CBOE) — `for attempt in 0..MaxRetries`, sleep `2^attempt` seconds on `429` / `5xx` / network failure.
- After the last attempt, give up with `HttpRequestException("Max retries exceeded …")`.
- **Auth-refresh + retry** (FINRA) — on `401` / `403`, invalidate the cached token / cookie, refresh, retry once.
- Distinct from the rate-limit retry because the failure mode is "session expired" rather than "too fast".

### New filings during an EDGAR backoff

`SecEdgarClient` retries a 5xx answer or a transport failure with doubling waits, over eight minutes for eight failures. While a departed filer's history pass waits this way, [`DocumentScraper`](../../src/Equibles.Sec.HostedService/DocumentScraper.cs) keeps reading new filings through `SecEdgarClient.RunDuringTransientBackoffs`.

- `FreshFilingPreemption.RunFresh` runs on the waiting flow, at once and then every `DocumentScraper:RecentFeedPollSeconds` (10 when the setting is not positive). Nothing runs in parallel, and full passes never run there.
- The waiting request keeps its attempts and its waits. It goes out late only when a fresh pass outlasts the wait.
- The poll and the fresh passes wait out their own failures as usual, and never start a second poll.
- A failed poll or fresh pass is logged and the request goes on. A host, cycle or caller stop ends both.
- Rate-limit pauses (a 429, or the 403 threshold page), archive slices and every other caller wait as before.
- When a fresh pass or poll ran during its download, a filing processor checks again that the filing is not stored yet.

Anything mid-cycle that the upstream guarantees is transient (e.g. a partial JSON response) is converted into a structured error and reported via `ErrorReporter`, not retried into oblivion.

## Bookkeeping

Workers that fetch from a paginated / batched feed maintain a dedup ledger so re-running the same cycle is idempotent.

### Holdings — `ProcessedDataSet` + `ProcessedFiling`

[`ProcessedDataSet`](../../src/Equibles.Holdings.Data/Models/ProcessedDataSet.cs):

- Keyed by SEC quarterly bulk-data-set file name (`form13fhr_2024q3_01.zip`).
- Marks a file as fully ingested so the next `HoldingsScraperWorker` cycle skips it.
- Stores a `SubmissionCount` for observability.
- Contains a sentinel row `BackfillGuardFileName = "__backfill-guard__"` — a name that never matches a real file.
- The sentinel keeps the table non-empty after `StockCusipChangedConsumer` clears real rows for a backfill, so `BackfillProcessedDataSets` doesn't re-seed history as "processed" before the backfill actually runs.

[`ProcessedFiling`](../../src/Equibles.Holdings.Data/Models/ProcessedFiling.cs):

- Keyed by accession number.
- Recorded by [`Holdings13FRealtimeWorker`](../../src/Equibles.Holdings.HostedService/Holdings13FRealtimeWorker.cs) for every individual 13F-HR submission already handed to the import pipeline.
- An amendment carries a new accession number, so it is still processed; a previously-handled original is never re-processed.
- Without this ledger, re-sweeping the daily index after an amendment's delete-by-period would upsert stale originals back over the amendment.
- Filings that produced zero tracked holdings are recorded too — otherwise the same empty filing would be re-downloaded every cycle.

### SEC — `Document` rows act as the ledger

`DocumentChunkWorker` polls for pending live documents every 15 seconds and drains the queue without taking a cycle permit. Each transaction claims a document with `FOR UPDATE SKIP LOCKED` and commits its searchable passages and `ChunkedAt` together.

`DocumentProcessorWorker` takes a permit for each batch. It checks new passages first, then looks back hourly for late commits. Once a day it also checks older passages for missing embeddings in ranges of 200,000 IDs, loading at most 1,024 candidates per step. Between steps it checks new passages again. The archive gets a turn when live embedding work drains.

Each queue keeps its own creation-time floor and last completed walk in `BackfillState`. The first walk initializes a missing floor one hour behind its start. Older finds leave that floor alone. An interrupted walk restarts from the beginning. A failed step waits 30 minutes and a second failure at the same position defers that batch to the next walk.

### SEC Financial Facts — per-stock filing watermark + per-document version stamp

The two SEC Financial Facts workers each keep their own ledger.

- [`FinancialFactsScraperWorker`](../../src/Equibles.Sec.FinancialFacts.HostedService/FinancialFactsScraperWorker.cs) walks every CIK-bearing company and pulls its SEC Company Facts. [`FinancialFactsImportService`](../../src/Equibles.Sec.FinancialFacts.HostedService/Services/FinancialFactsImportService.cs) records a per-stock [`FinancialFactsSyncStatus`](../../src/Equibles.Sec.FinancialFacts.Data/Models/FinancialFactsSyncStatus.cs) row (keyed by `CommonStockId`) holding `LastFiledDateSeen` and `LastCheckedAt`.
- When the API's max `Filed` date is no newer than `LastFiledDateSeen`, the current importer version and calendar fingerprint let the import skip the full-history re-upsert unless the payload supersedes filing-XBRL fills. It still refreshes fiscal-year naming evidence and the share count.
- A company with no recorded fiscal year end gets one from its own annual reports before its facts are labelled (`AnnualReportEvidence`): two reports have to agree, and a recorded year end is never replaced, one a source records while the import runs included. Where the year end changed, each stretch keeps its own calendar and none is recorded. Neither happens where the company's fiscal-year names do not follow its year ends (`FiscalYearNaming` reads other than 0). A company whose later report states another company's figures for a year it already reported (a merged shell, a predecessor) keeps the filings' own labels. A comparative under another tag than the year's own report uses for the same line stays with the filing that states it (`HeldComparatives`), since a reader would take the better-ranked tag. A comparative under the same tag stays with its own filing too where it moves the year's figure tenfold, across zero or to or from zero, where it repeats what its filing states for another period, or where its filing restates the year's weighted share count, which puts that filing's per-share figures on another basis; any other restatement takes its own year, and one that repeats the year's own figure keeps its filing's label only where SEC stamps that filing's rows as a fourth quarter. A comparative no report of its own year states stays with its filing too where that filing's own figures contradict it, or where another filing states it a thousand or a million times larger or smaller. Only full years and balances are labelled this way; a quarter or a six- or nine-month span keeps the label it has without a year end. All of this ends once a source states a year end, the same date included (`EquityIdentityManager.SetFiscalYearEnd`), and until then the filing-XBRL lane leaves the labels of Company Facts rows alone.

  Calendar recovery uses the strict annual filing read. Company disclosures settle the displayed fiscal-year label, including an intentional null, without changing stored years or eligibility for recovery. The importer refreshes the strict and seven-report majority candidates on the calendar it uses, even when no new filing arrives. A recovered fixed calendar retains its annual-source offset of zero if later strict evidence changes or becomes unsettled. When the year end remains blank, placement from stored reports requires a strict filing offset of zero.
- `LastCheckedAt` also gates the walk itself: each cycle only visits companies never checked or checked before the `RecheckIntervalHours` window (default 20h; never-checked first, then stalest first). Because the sweep restarts on every host restart and each visit downloads the full Company Facts JSON before the watermark can say "nothing new", the window is what makes a restart resume the aborted sweep instead of re-downloading the whole universe.
- [`XbrlFactsExtractionWorker`](../../src/Equibles.Sec.FinancialFacts.HostedService/XbrlFactsExtractionWorker.cs) sweeps documents whose captured XBRL envelope has not been processed at the current `XbrlFactExtractionService.CurrentVersion`, stamped per document via `Document.XbrlFactsVersion` — see [Modules → SEC Financial Facts](modules.md) for the dimensional-facts detail.
- [`PrintedMoneyScaleCheckWorker`](../../src/Equibles.Sec.FinancialFacts.HostedService/PrintedMoneyScaleCheckWorker.cs) records, for each European inline report, whether the unit its pages print agrees with the scale of its money tags. `PrintedMoneyScaleCheck` holds one row per document and goes with it. It is a record only: no figure is corrected or withheld on it, and extraction neither reads nor writes it.
  - A report is due while it has no row for its present content (`Document.XbrlContentId`) at `PrintedMoneyScale.Version`. Raise that version when the rule, its limits or the unit words change.
  - Reports whose stored total assets are about a thousand, a million or a billion times another report's go first, then the newest.
  - It reads stored reports only, one at a time and at most 20 a minute. A batch where nothing could be judged pauses it for an hour.
  - A report over the parser's 50 MB ceiling, or one that takes longer than 60 seconds, is stored as `NotJudged` and is final until its content or the version changes. Any other failure is tried up to five times.
  - `Mixed` is no agreement: some of its statements can be wrong. A heading printed again where a table continues counts as another statement in `ContradictingStatements`.
  - A full selection continues at the configured pace if at least one report was judged, even when another disappeared before its turn. A short selection waits for the next hourly cycle. Failed attempts go last only for the same content at the current or a later money rule version.
  - `Examples` is null unless a nonzero figure bound to a heading disagrees by a supported factor. A contradicted report keeps up to three examples from different headings for the dominant factor. Other verdicts with a disagreement keep one example. Each records `tag`, `unit`, `date`, `printed`, `printedUnit`, `filedScale` and `value`. Each text field is capped at 60 UTF-16 code units without splitting a surrogate pair.
  - `Examples[0].evidence` holds report `totals`, `occurrenceCount`, `conflictingOccurrenceCount`, `truncated` and up to 12 `occurrences` in reading order. Count each heading with a bound nonzero figure once. Reserve the first heading for each signed factor and the first wholly agreeing heading, then fill in reading order. Each retained entry has its heading `position`, `printedUnit`, `scale`, `totals` and first conflicting `example` or null. Neither a heading nor a span of figures identifies a named statement.
  - Both levels of `totals` give `bound`, `agreeing` and `factors` keyed by printed scale minus filed scale. Report totals include ±3, ±6 and ±9 even when absent. Heading totals omit absent factors. Each tally splits `instants` and `periods` and gives `firstFigure` and `lastFigure` (null when absent). Figure positions start at one among nonzero money figures, including unbound ones. A tie for the dominant count goes to the first factor encountered.
  - Set `PrintedMoneyScaleCheck__Enabled=false` to turn the whole worker off. The host binds both switches from the `PrintedMoneyScaleCheck` configuration section.
  - **Optional per-share observations** are off by default. With `PrintedMoneyScaleCheck__PerShareEnabled=true`, the same worker uses the same batch limit for both checks. Fresh money reads go first, then fresh per-share reads, then retries. Each selection reads one stored file once for one check. A per-share read is due only after the money check has judged that content at the current or a later version, including a silent verdict. A final unreadable report is never selected for per-share work. There is no date cutoff or request to a filing source.
  - `PerShareContentId`, `PerShareVersion` and `PerShareAttempts` identify a claim. A conditional update counts the attempt before the read and clears `PerShare`. Loading and completion both require an eligible document and readable money verdict for the claimed content. Completion also checks the issuer ID, the LEI used to read the figures, the per-share version and the outstanding attempt. A later identity or eligibility change does not invalidate a stored payload automatically. The record alone cannot prove that the current document qualifies. A newer per-share rule or different content gets a fresh budget. A money rule change alone preserves the observation. The fifth claim can finish. Five unfinished attempts exhaust that budget, even if the process stopped on the last one.
  - The terminal `PerShare` JSON has status `Observed`, `Empty`, `TooLarge` or `TimedOut`. Terminal outcomes reset the attempt count. The first two count as progress and carry totals for visible, unqualified IFRS per-share figures matching the issuer identifier, including known earnings lines tagged in plain currency. Each occurrence counts separately. Only a unit compatible with the tagged currency can establish scale agreement or disagreement. For example, US cents cannot settle euros. The record retains mismatched labels, but their scale evidence is inconclusive, as it is for conflicting labels and ambiguous separators. A positive scale alone is only a candidate. Precision-consistent thousandths have their own count.
  - `signs`, `units`, `formats` and `scales` count each kind of evidence separately. Up to eight examples give priority to distinct anomalies and then repeated anomalies, in reading order. `truncated` indicates omitted occurrences. Examples retain the one-based occurrence, period, concept, unit, printed digits, nearby text, unit witnesses, filed sign, scale, decimals, format and parsed value. Concepts are limited to 256 UTF-16 code units and other text to 96. An outside sign or pair of parentheses must start the amount in its cell or block. Earlier text or a figure in the same block can indicate a range or a comparative, even across inline wrappers. Ambiguous signs cannot prove a negative. These observations never correct or withhold a figure.
- [`ReportedStatementsParseWorker`](../../src/Equibles.Sec.FinancialFacts.HostedService/ReportedStatementsParseWorker.cs) rebuilds as-reported statements from captured R-file bundles below `Document.ReportedStatementsParserVersion`, then classifies stored statements below `ReportedStatementKindClassifier.CurrentVersion` again (`ReportedStatementKindSweep`).
  - For a recognized combined domestic periodic filing, the cover and captured XBRL establish whose rendered rows and columns are readable. The parser applies ownership before deciding a statement's kind, and takes the filing's fiscal identity from its pages as filed, so a withheld column never moves the label. A statement whose own period is not attributable is withheld whole, its comparatives included. A visible subgroup stays separate from the company's consolidated lines.
  - The parse worker also replays captured bundles whose shared-filing evidence or ownership basis has changed. A cover that names a second registrant saves that evidence, and a legacy statement with a stored legal-entity heading qualifies even when only one filing copy exists. Readers withhold earlier payloads while replay waits for the cover or captured XBRL. Missing local files exhaust that basis's retry budget. Captured XBRL that does not bear out the registrant the stored cover names is a failed attempt, so the filing stays withheld after its last one until the cover or the XBRL changes. Ordinary legacy filings keep their coverage until there is evidence of shared ownership.
  - A partial index carries the legacy document IDs with a structured legal-entity heading. Replay and cache eligibility can check for those filings without reading ordinary historical statement payloads.
  - Statement evidence follows both issuer and accession when facts are read in batches. A shared filing's revenue total needs confirmation in that issuer's own statement.
  - Projected columns require one start date across their attributable facts. A statement's own period and the duplicate-face comparison use that proven span. Repeated context IDs cannot establish a cover identity or supply projected values.
  - A kind comes from the statement's standard lines first, its short and long titles second, and its standard root element last, only where one of its lines supports the root: filers copy a root from a template. The titles' own answer is stored in `TitleKind`, because the long title is not. A title keeps standing where the statement also states lines of the kind it names, since some filers put several statements under one title.
  - `IsLimitedScope` marks a statement of part of the company, a supplement or a pro forma. A reader that means the company's own statement starts from `ReportedStatementQueries.OfTheCompany`, which leaves such a statement out where the whole company's has the same kind and date.
  - After a classifier change bump only `CurrentVersion`: the sweep reads the stored title and payload, and no reader waits for a new parse. It is done when `SELECT count(*) FROM "ReportedFinancialStatement" WHERE "KindVersion" < 1` (the current version) returns 0.
- The SEC XBRL capture keeps a filing's whole inline document set, every HTML submission document (`.htm`, `.html`, `.xhtml`, or the named primary) carrying inline markers joined primary first, so a 40-F or 6-K tagging its cover in the primary and its statements in an exhibit is parsed whole.
  - A filing with one inline document captures it unchanged.
  - Each joined document has its empty XHTML elements expanded first, because the joined roots are no longer one XML document.
  - A set over `SecDocumentEnvelopeParser.MaxInlineDocumentSetBytes` (the fact parser's 50 MB ceiling) keeps only its primary.
- [`XbrlDocumentSetRecaptureWorker`](../../src/Equibles.Sec.HostedService/XbrlDocumentSetRecaptureWorker.cs) repairs historical cover-only and misclassified inline captures. It re-reads the complete EDGAR submission, resets fact extraction if the capture changes, and records the applicable ceiling when a replay finishes. PDF- and XML-named inline captures parked at the previous ceiling get three more attempts, and a host stop spends none. Filings recorded as carrying no XBRL while the parser refused every wrapped inline document (`RefusedPending()`) go first, newest filed first. Once `XbrlDocumentSetRecaptureService.Pending()`, `MisreadPending()` and `RefusedPending()` are empty and all deployed capture writers classify wrapped documents correctly, retire the repair.
- Foreign annual and interim reports also fill missing standard consolidated facts from captured XBRL. Recovery requires an unqualified matching SEC CIK context and the official financial taxonomy namespace; duplicate context IDs and conflicting values are refused. A fact stated at several precisions is one fact when one amount rounds to every value (`XbrlDuplicateFacts`), and the most precise is stored; a value without a stated precision is exact. Only missing consolidated standard facts are filled that way: a filer's own concepts, a covered filing's precision, a figure restated from two currencies and the proof that a report is annual still refuse any two different values. Inserts never update an existing Company Facts natural key. Version 6 replays foreign reports only; unchanged domestic version-5 captures do not repeat their parsing work.
- SEC sometimes never processes a filing into Company Facts (CHEF's Q2 FY2026 10-Q, accession `0001517175-26-000028`, carried no Company Facts row months after filing). A 10-Q/10-K whose accession has no consolidated standard Company Facts row fills its consolidated facts from captured XBRL the same way, tagged `FinancialFact.Source = FilingXbrl`.
  - Only periods the fiscal calendar resolves are filled; the calendar-quarter fallback is never used for them. The context's CIK may be the issuer's primary or any secondary CIK (foreign fills too).
  - Steady state: extraction usually runs before Company Facts picks a new filing up, so most fresh 10-Q/10-Ks are filled first and taken over within a day; only a filing SEC never processes keeps its fills.
  - The next Company Facts import that emits the accession re-stamps the rows it states as `CompanyFacts` and deletes the fills it does not state, even when its watermark would otherwise skip the cycle. Extension, dimensional and foreign-form rows are untouched.
  - If Company Facts lands while a document is being filled, the extractor withdraws its fills itself; the partial index `IX_FinancialFact_FilingXbrlFill` keeps these probes cheap.
  - Fills bypass `FinancialFactImportQualityFilter` until Company Facts takes over.
  - Version 9 is a targeted replay: documents at version 8 rerun only when they are 10-Q/10-K filings filed since 2026-01-01 or newer than their issuer's `LastFiledDateSeen`, which includes every 10-Q/10-K of an issuer Company Facts never covered (`XbrlFactExtractionService.TargetedReplayFloor`). Foreign documents are not replayed, so the secondary-CIK fill reaches them only when they rerun for another reason. The next full-corpus bump raises the floor to the new version and retires the replay.
  - Version 19 re-reads every captured periodic report once (`XbrlFactExtractionService.PrecisionReplayVersion`), from the stored envelope, to add the facts dropped for being stated at two precisions. A report an earlier version gave up on, or stopped at for calendar evidence still missing, is read again too, once: `Document.XbrlFactsAttemptVersion` holds the version its attempts count for.
  - Version 22 judges the scale of a European report's consolidated figures in money per share, and of earnings per share tagged in plain money (`PerShareScaleGate`): one stated a thousand or a million times too large is corrected once another fact proves it, withheld while nothing settles it, and never corrected while another fact confirms it. An xBRL-JSON copy follows the inline copy of its report; a JSON report without one is judged against the issuer's other reports. A report storing a thousand times what a later one states is read again. A lone separator that cannot group digits is read as the decimal sign; a number with digits missing or doubled around its separators is counted in the log and gives no fact, and a row an earlier read stored from it is withdrawn (`UnreadableFigureGate`). `FinancialFactRefusal` keeps every filed value under the rule that refused it. The worker re-reads every European inline report once, newest first and in turn with everything else it has due, and the JSON reports another report contradicts (`PerShareScaleReplay`).
  - Version 23 also corrects a European per-share figure filed in pence or cents under a unit of pounds or euros, after its scale is settled. It takes two proofs: another tagged report states the same digits at one hundredth, and this report prints the minor unit with the figure (`PrintedPerShareUnitReader`) or the figure is a hundred times what its own profit and share count give. With fewer, the figure stays as filed; nothing is withheld for its unit. A printed minor unit proves nothing about a figure tagged with a negative scale, which has already turned it into the main one. Basic and diluted earnings of one period change together or not at all. A report is read again when another one later states a hundredth of its figure.
  - Version 24 lets a Polish EPS row prove cents in AUD, EUR or USD per share when the existing reader finds no unit. The nearest `xml:lang` must be `pl` or `pl-PL`. One text node must name the exact basic or diluted line and cents per share. A whole note number or a blank can precede the figures. Every figure must be unscaled and belong to that line and unit. A conflicting unit anywhere in the row blocks the proof. When only basic has the exact witness, diluted follows by `PairedLine` only with its own proof. Each period is judged separately.
  - The worker logs the distinct replay count before processing. Below version 23 the original selection still includes JSON. At version 23 it adds only captured inline ESEF reports storing exactly 100 times a nonzero figure in another accession for the same issuer, IFRS basic or diluted EPS concept, AUD, EUR or USD per share and start and end dates. Both facts must be unqualified. The scan uses stored figures, so it can include reports in any language. The worker reads retained markup. Inline reports last attempted before version 24 get a fresh allowance. An unrelated SEC replay leaves the remaining attempts unchanged. A corrected pair no longer qualifies.
  - Version 25 rechecks the other periods of a disputed xBRL-JSON per-share line. A comparison with another report can put nearby values of the same concept and unit in doubt. Each period needs its own evidence to choose a divisor. The report’s own profit and weighted shares can resolve an existing doubt. A split can explain a difference, and a change of share count by the same factor blocks that comparison. Neither puts other periods in doubt. Conflicting or missing proof leaves a disputed figure withheld. For a combined scale and cents error, the main-unit amount also needs independent corroboration on the same share basis. Basic and diluted earnings still settle their units together.
  - The worker selects live, captured European JSON documents below version 25 with a corrected or withheld per-share row for the same document, issuer, accession and form whose evidence names `UnscaledCopy` and excludes `InlineCopy`. The document’s successful read ends this replay even with zero fills. JSON reports last attempted before version 25 get a fresh allowance. A later SEC replay keeps the attempts already spent. A restart can rebuild the list from the ledger because settling another document defers changes to a pending JSON report. Subsequent settlement compares the filed values of both corrected and withheld periods. A lost comparison alone cannot release a refusal.
  - Version 25 adds no migration. Before a rollback, stop version 25 workers and preserve the affected document IDs and filed refusal evidence. Older readers can release unsupported periods and cannot identify the reports that need another read.
  - Version 27 changes when a European report's per-share figure leaves the currency it was filed in (`PerShareCurrency`). It is judged only where the report states its money in one currency and the figure in another. The figure takes the currency the page prints it in (`PrintedPerShareUnitReader`): beside the number in its own block or the next cell of its row, in its row label, or in the nearest per-share or unit heading above. Earnings per share printed without a currency take the report's; a dividend or a par value printed without one stays as filed. Two currencies filed for one line are never restated into the same one. A filed currency in which a report for another period states money is never replaced.
  - A figure restated on a page that counts in pence or cents, whose tag did not turn them into the main unit, is withheld until its amount is settled (`PerShareScaleGate`). A figure that keeps its filed currency is never withheld for its unit.
  - An xBRL-JSON copy has no page and follows the inline file of the same report. It reads what that file came to while it holds the issuer. An inline read sends a copy back before its own first write when the copy holds a currency decided against. The worker reads such copies before it ends the cycle, each once.
  - The read then removes the row an earlier read stored for that figure in a currency it decided against, found by report form, document, accession, concept, period and dimensions, never by `Source`: rows stored before 17 October 2026 carry the default. A figure this read did not build keeps its old row, and a currency the report itself states for the figure is never removed.
  - The worker selects the reports below version 27 by their stored money per share, whatever concept states it (`PerShareCurrencyReplay`): a currency none of the report's consolidated money facts uses, a row stored since 30 November 2026, when version 14 began to restate figures and left no other trace, or the same amount for the same line and period in another currency than another report of the company. It is a finite correction without a migration: remove it once it selects nothing and no older worker runs. It stands beside the replay of refused reports (`EsefRefusalReplayVersion`): a report due for both is read once and gets both, and one read at version 26 for the refusal alone is still due here. A report either replay selects gets fresh attempts from it; versions 28 and 29 give European reports none, so tries spent at version 26 or 27 stay spent. When the scan that lists the currency replay fails, a report with only some of its tries spent before version 27 is not read in that cycle, unless another replay or a changed calendar renews them: the read could use up the last one before the list says it is owed new ones. The next cycle scans again, and every other due document is still read.
  - Before rolling back from version 24 to 23, stop the newer workers and preserve a copy of the affected ledger rows. Remove only the new unit corrections and their following JSON copies from `FinancialFactRefusal` before restarting. Identify the inline rows by an `EvaluatorVersion` of 3 or more, `Rule = 'CorrectedPerShareScale'`, a non-null `beforeUnit`, `printedUnit = 'Minor'` and the Polish EPS row in the retained report. Match `InlineCopy` rows by the referenced accession, issuer, concept, unit and dates. Keep the corrected `FinancialFact` values. On a later read, version 23 can restore the hundredfold filed value if it finds a correction whose printed proof it cannot reproduce.
  - Do not roll the worker back behind version 22 without deleting the `FinancialFactRefusal` rows of `PerShareScaleRule` and `UnreadableFigureRule` first: an older balance-sheet gate takes them for its own, deletes them and stores the withheld values again, and the version stamp keeps the reports from being read anew.
  - Before rolling the worker back from version 23 to 22, delete the `FinancialFactRefusal` rows of `PerShareScaleRule` with a unit proof, which are those whose evidence holds a `beforeUnit` (`("Evidence" ->> 'beforeUnit') IS NOT NULL`), JSON copies included. Version 22 takes such a row for a scale correction that no longer holds and puts the filed value back, and it stops on the fault name `MinorUnit`, which it does not know, when a JSON copy has to follow one. The stored figures stay in the main unit without the rows.
- One rule decides who gets new attempts (`AttemptEntitlementReader`), for the sweep and for a reader that acts on a notification. It asks the sweep's own conditions by document id and answers `Due`, `NotDue` or `Unknown`.
  - `Due`: a replay that gives attempts reaches the document and its last attempt came before that replay's version. The attempts start at zero, once. Being due for a reading gives none, and a stored title "Common" (version 29) never does.
  - `NotDue`: the document is read with the attempts it has left, if any.
  - `Unknown`: the lookup failed, or the currency scan did. A document with spent attempts is not read and not stamped, and waits for the next cycle.
  - A changed calendar renews the attempts whatever the answer. A missing checkpoint is no change and leaves the stored fingerprint.
  - `BeginAttempt` takes the answer and returns false for a document that must not be read. It never lowers an attempt's version.
  - `ExtractionAttempt.TryClaim` then counts the attempt in the store, in one statement that only succeeds while the document is as it was loaded. Nothing opens a file without it, so two processes cannot open one more often than is counted. A process that dies while reading has spent the attempt.
  - `ExtractionAttempt.TrySave` records the result only while the stored document still has the capture and the attempt fields the claim left. `ExtractionAttempt.Release` gives the attempt back when the read is cancelled. Only the claim's own count goes back: once the filing was recaptured or sent back, what is stored is left alone. A clean-up that fails is logged and never replaces the outcome of the read. The archive reader claims and saves the same way, but a stop there counts as a try.
- A 10-Q/10-K several companies make together is one accession stored under each. [`RegistrantOwnership`](../../src/Equibles.Sec.FinancialFacts.BusinessLogic/RegistrantOwnership.cs) decides whose its facts are from the cover: untagged facts belong only to the filer the cover's untagged CIK names, and another registrant owns only the facts under its own `dei:LegalEntityAxis` member (matched by CIK, else by an unambiguous file number), stored without that member. `IssuerCoverStatement.RegistrantRole` and `RegistrantMember` keep the reading per filing.
  - A co-registrant whose member does not state total assets and total liabilities and equity at the report date gets nothing from the filing; a warning names the filing.
  - Company Facts lists such a filing under one registrant's CIK, not always the filer's. The import refuses a filing the company is a co-registrant of, deletes rows an earlier import stored from it, and waits for a shared filing whose cover is not read yet. A company with no stored copy is settled by the filer's copy.
  - `EquityIssuer.FilesAsCoRegistrant` is true while the newest such report is another company's. Its lines then hold a share count and market cap only under a common-share 12(b) title of their own.
  - Version 28 re-reads every captured copy of a shared 10-Q/10-K once (`XbrlFactExtractionService.RegistrantReplayVersion`), also where the other company's copy has no envelope, and removes the other companies' rows. Shared 20-F, 40-F and 6-K reports keep the earlier rules.
  - `Source` is reliable only for rows written after the column was added: older rows default to `CompanyFacts`, which the gate and the cleanup never misread because both consider only consolidated, non-extension rows on a 10-Q/10-K accession.
- What one SEC cover changes in the latest-symbol rows (`IssuerSecurityRegistration`) is one transaction: the rows and their full-title proof, the ticker evidence, the classification, and the filings sent back to be read again (`CoverWriteGuard`).
  - It locks the filing's own `Document` row first. When the stored filing no longer has the capture, issuer, accession, form or filing date that was read, or its capture can no longer be read as an SEC cover, nothing changes.
  - Filings sent back are not locked beforehand. Each goes back only while its `XbrlFactsVersion` is still above the version it would get, so a competing reset stands.
  - Two readings that send each other back can deadlock. On PostgreSQL's `40P01` or `40001` the whole transaction starts again in a new context, three tries in all. The third failure is the document's one failed attempt. No other error is retried.
- Each SEC cover the sweep reads also stores its 12(b) registrations and share counts as that filing states them (`IssuerCoverEvidence`, see [Modules](modules.md)).
  - Reports read before that existed are read again only when `XbrlFactsExtraction__CoverEvidenceReplayPerCycle` is above `0`, up to that many per cycle, after everything else the cycle does. Only 10-K, 10-Q, 20-F and 40-F reports and their amendments are read, and only of companies with a stored earnings-per-share fact on a share-class axis.
  - The replay (`CoverEvidenceReplay`) walks the companies by key and keeps its place in the `BackfillState` row `Cover evidence replay`. A cycle asks at most 5,000 companies, each about its own per-share facts through the index of the facts, and never searches the whole table.
  - A pass takes the reports stored before it began, oldest first within a company, and each at most once. New filings and further tries wait for the next pass, which begins the cycle after one ends. A try is counted before the report is opened, and five without success under one reader version end it.
  - Two workers can overlap: the later one takes the pass over and no report is opened twice in a pass.
  - The re-read parses the stored envelope, makes no EDGAR request and writes only the evidence. Facts, latest-symbol rows and `Document.XbrlFactsVersion` stay as they are.
  - `CoverEvidenceWriter.ReaderVersion` is its own version: raise it to read covers again without extracting facts, and leave it alone when `XbrlFactExtractionService.CurrentVersion` rises.
  - The log names companies asked, reports opened and read, and says when a pass is complete. Set the option back to `0` after a complete pass that opened none.
- Archived reports ([SEC archive storage](sec-archive-storage.md)) never join the sweep. `ArchivedReportExtraction` reads their facts only when `XbrlFactsExtraction__ArchivedReportsPerCycle` is above `0`, up to that many per cycle, after everything else the cycle does.
  - It takes captured 10-K, 10-Q, 20-F and 40-F reports and their amendments that state their period, of filers whose presentation listing no longer trades. Reports never read go first, annual ones ahead, newest first.
  - A fact is stored only when its own context names the CIK the archive took the report from. Facts of a combined filing's other registrants, and every fact qualified by legal entity, stay out.
  - A period is placed only by an annual span one of the issuer's annual reports ends on, or by the fiscal year end a report filed for that period declares, among the reports from four years before to one year after. The issuer's recorded year end is never used. A period two annual spans contain, or one nothing places, is not stored. Another report's unreadable file only withholds what it would have declared.
  - A report is read again when a report around it is archived or stored, an annual one among them is read, or the issuer's Company Facts import moves on. A fact of its own that the evidence now contradicts is removed. One that merely lost its evidence, as when a file cannot be read, stays.
  - `Document.XbrlFactsAttempts` counts a try before the report is opened, and a failed one changes no stored fact. Reports with failed tries wait behind all others, and new evidence gives no further tries; only an extractor version that raises `ArchivedReportExtraction.NewAttemptsVersion` grants a new attempt allowance (a live-only version bump does not renew exhausted or partially spent archive attempts).
  - Live work comes first: the run stops at the next report once a live document waits to be read, and the worker starts its next cycle early.
  - Live data stays as it is. A fact Company Facts or a live document stored under the same accession keeps its value and label. The live fiscal calendar and the live balance-sheet judgement ignore facts read from archived reports; an archived balance the evaluator refuses is left out and recorded nowhere. Nothing of an archived cover but its share count is stored, since its symbols and file number would settle live filings.
  - Set it back to `0` to stop. Stored facts stay; those of archived reports are the `FilingXbrl` rows of `FinancialFact` whose `DocumentId` is in `SecArchiveDocument`.
- `ShareCountScale` judges the scale of an SEC filer's weighted average and repurchased share counts over all its filings at once. No import applies it yet.
  - A count is read a thousand or a million times larger or smaller only on two proofs of different kinds that no filing takes part in twice: another filing's count of the same basis and period, and either earnings over earnings per share or, for repurchases, the other counts of the same programme. One proof refuses a count, and only when a guard speaks for it: the cover page count, the usual size of the filer's earnings, or the price paid. A recorded split about as large as the scale leaves the count as filed.
  - Whatever supports the count as filed stops a correction first: any filing's earnings with earnings per share, a cover page count near the period, or a repurchase it adds up with whose own price speaks for its filed scale. Two proofs against such a count refuse it (`FiledValueSupported`), because a filing can hold several figures at one wrong scale. Repurchases that merely add up support nothing: they add up at every scale.
  - A cover page count with a recorded split between it and the count's filing counts other shares, so it neither proves, guards nor supports. A split between the period's end and that filing within three times of the scale leaves open which shares the filing counts: the count is refused (`RecordedSplit`).
  - Another filing's cover page count is the second proof beside the count's own earnings per share when it is an instant of an original filing dated within 210 days of the period's end, both filings were read with their XBRL dimensions and none between them states a class of stock, no split is recorded from the first date involved to the last filing, and every cover page count in those days is within twice the proposal and twice of each other.
  - A filed precision of zero or more places is exact to that place. Only a figure without one is read as rounded by its own zeros.
  - The price guard takes out of a stored close only the splits the presented listing's prices were adjusted for (`StockSplit.IsPriceAdjustmentApplied`).
  - Each filing day is judged on what had been filed by then, so a verdict holds from one day to another and never rests on a later filing.
  - `ShareCountScaleGate.Settle` stores the verdicts of the families it is given and keeps each count as filed in `ShareCountScaleDecision`, one row for each stretch of days (`KnownFrom`, `KnownUntil`), with its precision, the factor and every dated input: the proofs, the guard with all it was chosen from, what supports the count as filed, and the splits. Counts left as filed have rows too. The stored count follows the last stretch. A decision is ended, never rewritten. `Undo` stores every count as filed again.
  - Run both while the issuer is held (`BalanceSheetRefusalGate.Hold`), and hand `Settle` the facts the import has just stored: only the import knows that a count equal to the gate's own correction came from a filing.
  - To see what it would do, run `tests/Equibles.FinancialFactsReplay` with `share-counts`.

### FTD / FINRA / FRED / CFTC / CBOE — "latest date" cursor

These sources publish a continuous time series rather than discrete filings. Each scraper resolves the start date via `SyncDateResolver.Resolve(latestInDb, workerOptions)`:

- If the database already has data → start from `latestInDb + 1 day`.
- Otherwise → `WorkerOptions.MinSyncDate` if set, else `2020-01-01`.

The cursor pattern means re-running is cheap (a single query for `max(date)` per cycle); duplicate ingestion is prevented by the per-source unique index (`[Index(nameof(CommonStockId), nameof(Date), IsUnique = true)]` etc.).

- Each venue retains oldest-attempt ordering across restarts, with four recent-price candidates per historical candidate and unchanged retry intervals.

### FDA catalysts — watermark-less re-read + upsert

[`FdaCatalystScraperWorker`](../../src/Equibles.FdaCatalysts.HostedService/FdaCatalystScraperWorker.cs) reconciles the forward-looking FDA advisory-committee calendar, which carries no historical watermark — every cycle re-reads the whole calendar rather than resuming from a `max(date)` cursor.

- [`FdaAdvisoryCommitteeCalendarImportService`](../../src/Equibles.FdaCatalysts.HostedService/Services/FdaAdvisoryCommitteeCalendarImportService.cs) parses the calendar, then upserts each meeting by its stable per-meeting slug (`FdaCatalyst.SourceReference`): an existing row refreshes its mutable fields, a new meeting inserts.
- The calendar is mutable — scheduled dates and venues shift before a meeting happens — so a `max(date)` cursor would skip edits to already-stored meetings. Re-reading every cycle keeps stored rows in sync.

### Government contracts — checkpointed windowed scan with parent fallback

[`GovernmentContractsImportService`](../../src/Equibles.GovernmentContracts.HostedService/Services/GovernmentContractsImportService.cs) walks USAspending in `WindowDays`-sized action-date windows (default 1 day), because the API requires a bounded range per request.

- A persisted checkpoint (`GovernmentContractsScanState.LastCompletedWindowEnd`) records the contiguous fully-scanned frontier. It advances only while every window this cycle has succeeded; the first failed window pulls it back behind that window.
- Each cycle resumes the day after the frontier, but never later than a trailing `RescanLookbackDays` window (default 7), so awards USAspending publishes late are still picked up. Without a checkpoint the start falls back to `SyncDateResolver` over `max(ActionDate)`. Every start is clamped to the 2007-10-01 epoch.
- Re-scanned awards de-duplicate against `LoadExistingKeys` by `AwardUniqueKey`, so only new awards insert.
- A 422 rejects only that window: it is reported and stepped over. Any other HTTP failure, or five consecutive window failures, aborts the cycle for the worker to back off.
- Unmatched awards are dropped, not stored. When the stored `MatchingVersion` is older than `RecipientMatchingVersion`, the next cycle pulls the checkpoint back to the epoch once so improved matching reaches history. Crossing version 3 also purges cached parentless answers so they are re-fetched.
- A recipient whose name matches no company gets one retry through its SAM parent from the recipient profile. The current parent and the `parents[]` history are grouped by registrant (DUNS, then UEI, then hash), and only a single registrant resolves; every name it has carried is tried by exact match.
- Entries naming the recipient itself (its own DUNS or UEI) are dropped when the current parent is a different registrant, since SAM records such eras during the owner's tenure. A subsidiary's pre-acquisition awards may therefore link to its current owner, as in USAspending's own roll-up.
- Parent answers cache in `GovernmentContractRecipientParent`, including "no usable parent". Readings stay fresh for 180 days; rows recording a failed profile fetch retry after 7 days. More than three failed profile fetches in one window fail the window instead of caching.

### Congress — fixed-window re-scan across both chambers

The two congressional scrapers re-read a fixed recent window every cycle instead of advancing a `max(date)` watermark, because members file and amend disclosures well after the reporting period — a monotonic cursor would step past a late filing and never pick it up.

- [`CongressionalTradeSyncService`](../../src/Equibles.Congress.HostedService/Services/CongressionalTradeSyncService.cs) re-reads trades from `MinSyncDate` (default: January 1 of the current year) to today from both the `SenateDisclosureClient` and `HouseDisclosureClient`, then matches each transaction to a tracked stock.
- One older chamber/year partition is replayed per cycle, newest missing year first down to the STOCK Act start in 2012. `CongressionalTradeImportPartition` is written only after the source index and every recordable filing complete, and stores the parser version so a later parser can reopen every year. Unavailable or malformed archives retry instead of becoming false empty years.
- `CongressionalFilingRecord.ParserVersion` replays filings after parser changes. The trade parser retains the filed instrument type and account/subholding, and treats a lone standard range floor as that disclosure bracket rather than as a zero-based band.
- The PTR filing ledger records `Verdict` alongside the source ID, filing date and extracted item count. `Parsed` (1) can yield zero items, including an exchange-only report. `UnreadablePaper` (2) records a House PDF that opens but has no extractable text or a Senate paper report identified by its GUID and submission date in the eFD search results. The Senate paper viewer is never fetched. `Unknown` (0) is the default for older ledger rows, legacy writers and annual disclosures. Treat a zero item count on paper or unknown rows as an unmeasured trade count.
- Missing files, unreadable downloads and failed parses keep retrying. The worker logs counts for parsed zero-item reports without rejected rows, unreadable paper reports and unknown verdicts. It logs the source ID, filing date and parser version for each recorded paper report. House partial parses retain their separate rejected-row evidence.
- House PTR parser version 11 and Senate PTR parser version 7 refill verdicts through the existing replay. The recent window reopens at most 1,000 stale filings per chamber per cycle. The archive reopens one chamber/year per cycle, which may re-fetch every stale House PDF or Senate electronic report in that year. The current versions activate once ticker evidence is ready and the worker runs without a ticker restriction.
- [`CongressionalAnnualDisclosureSyncService`](../../src/Equibles.Congress.HostedService/Services/CongressionalAnnualDisclosureSyncService.cs) re-reads annual financial disclosures across a span of coverage years (House per year, Senate by submitted date) and upserts each report by its stable key, so a late amendment refreshes the stored row rather than inserting a duplicate.

Use the filing ledger to identify paper reports for coverage review by kind, where 0 is House PTR and 2 is Senate PTR.

```sql
SELECT "Kind", "SourceId", "FilingDate", "ParserVersion"
FROM "CongressionalFilingRecord"
WHERE "Kind" IN (0, 2) AND "Verdict" = 2
ORDER BY "FilingDate" DESC, "Kind", "SourceId";
```

### Congress legislators: full roster snapshot

- [`CongressLegislatorSyncWorker`](../../src/Equibles.Congress.HostedService/CongressLegislatorSyncWorker.cs) runs weekly. [`CongressLegislatorSyncService`](../../src/Equibles.Congress.HostedService/Services/CongressLegislatorSyncService.cs) reads the public [congress-legislators](https://github.com/unitedstates/congress-legislators) roster (CC0), `legislators-current.json` and `legislators-historical.json`; the current file wins a BioGuide id both list.
- Only legislators with a term ending on or after 2012-01-01 are kept. `CongressLegislator` holds the name; `CongressMemberTerm` holds one row per chamber term and party, half-open `[StartDate, EndDate)`, so on January 3 the incoming member holds the seat.
- A mid-term party switch splits the term at the next party's start date; the roster writes the earlier party's end either as that date or as the day before. Segments that leave any other gap, overlap, or miss the term's start or end reject the whole legislator, as does a House term without a district; rejections are logged and written as one `CongressLegislators.Rejected` Errors row per run.
- Overlapping terms (a chamber switch) are trimmed so the earlier term ends when the later one starts, and a term the roster ends the day before the next one starts is extended to meet it; a legislator's terms never overlap. A final mid-session end (a resignation or death) is stored as published, so that last date reads as out of office.
- A current file with fewer than 500 records, or an empty historical file, aborts the run before any write. Otherwise one transaction upserts legislators, keeps the row of every term whose (BioGuide id, chamber, start) is unchanged, and deletes the listed legislators' terms the roster no longer has. Legislators are never deleted.
- After the terms commit, [`CongressMemberIdentityService.ReconcileLegislatorIdentities`](../../src/Equibles.Congress.HostedService/Services/CongressMemberIdentityService.cs) runs the reviewed catalog reconciliation, then [`CongressMemberLegislatorMatcher`](../../src/Equibles.Congress.HostedService/Services/CongressMemberLegislatorMatcher.cs) derives a BioGuide id for each filing member that is not a catalog alias, under the same advisory lock as trade ingest.
  - Filing dates are every distinct `CongressionalTrade.FilingDate` and `CongressionalAnnualDisclosure.FiledDate` of the member.
  - A member whose `StateDistrict` parses matches Representative terms for that seat; a member whose position is Senator matches Senator terms. A term counts when it covers a filing date and the filed name ends with the legislator's surname, compared without accents, case, periods or apostrophes, hyphens read as spaces, and a trailing Jr, Sr, II, III, IV or V dropped from the filed name when two tokens remain.
  - The id is assigned (`BioguideIdSource = SeatAndSurnameMatch`) only when exactly one legislator results across all dates, the member has no id, and no other member row has or derives the same id. An existing id is never changed; every refusal is logged and summed into one `CongressMembers.LegislatorIdentityConflict` Errors row per run, as a catalog merge candidate. Rows are never merged automatically.
  - The catalog wins: catalog reconciliation replaces a conflicting matched id on an alias row, and a non-alias row holding a catalog id only by match gives it up without being merged or renamed; two catalog ids still abort it. A catalog id is never assigned by matching; a member whose seat and surname point at one is reported instead. The full conflict list is kept in the Errors row's stack trace, since its message is truncated.

## Cold-start patterns

- Empty `CommonStock` table → most scrapers `RequestRetrySoon()` and wait `NotReadyRetryInterval` (2 min) instead of the full `SleepInterval` (24h).
- The pattern handles the first ~30 min after a fresh deploy while `CompanySyncService` is still populating the universe.
- Realtime workers depend on the bulk-data backfill having seeded history; until then they still run but produce no rows.
- Once `BackfillProcessedDataSets` has run, the realtime path takes over.

## Error reporting

- Every worker has an `ErrorReporter` injected and a fixed `ErrorSource` (the smart-enum value).
- Unexpected exceptions surface as rows in the `Error` table via `ErrorReporter.Report(source, location, message, stackTrace)`.
- The Web portal's Status page reads from the same table — a failing scraper shows up there within seconds of `ErrorReporter.Report` returning, even if the worker keeps running.
- Reporting itself never throws into the worker — `Report` swallows its own failures and logs them so a sick `Error` table doesn't take down a healthy scraper.

## Rescan signals

In-process pub/sub between modules:

- [`HoldingsRescanSignal`](../../src/Equibles.Holdings.HostedService/HoldingsRescanSignal.cs) — singleton wrapping a `SemaphoreSlim(0, 1)`; repeated requests coalesce to a single pending rescan.
- `StockCusipChangedConsumer` (MassTransit) calls `HoldingsRescanSignal.RequestRescan()` after invalidating processed data.
- `HoldingsScraperWorker.WaitForNextCycle` races the signal against its 24h timer and wakes on whichever fires first.
- Pattern is reusable. Add a singleton with the same async-signal shape (`WaitAsync` / `Signal`) when one module's events should wake another module's worker.

## Adding a new scraper

1. Add a new project `src/Equibles.<Module>.HostedService` referencing `Equibles.Worker`, the module's `.Data` and `.Repositories` projects, and the matching `Equibles.Integrations.<Source>`.
2. Worker class inherits `BaseScraperWorker`. Set `WorkerName`, `SleepInterval`, `ErrorSource`; implement `DoWork`.
3. Register the worker with `services.AddHostedService<MyScraperWorker>()` from a `ServiceCollectionExtensions.Add<Module>Worker(this IServiceCollection)` method.
4. Add `builder.Services.Add<Module>Worker()` to [`Equibles.Worker.Host/Program.cs`](../../src/Equibles.Worker.Host/Program.cs).
5. If the scraper has tunables, define `<Module>ScraperOptions`, bind it in the host with `services.Configure<...>(builder.Configuration.GetSection("<Module>Scraper"))`, and inject `IOptions<...>` into the worker.
6. If the source is paginated → write a `Processed<X>` ledger table. If it's a continuous time series → use `SyncDateResolver.Resolve` against `max(date)`.
