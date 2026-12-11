# Equity identity migration

- `EquityIssuer` represents issuer identity independently of SEC registration; `CommonStockId` bridges all existing issuer facts without moving or rekeying them.
- `EquitySecurity` represents one share class or receipt; `EquityListing` represents one venue listing.
- `LegacyEquityListing` preserves the exact original `(CommonStockId, ListedTicker)` key and maps it to a stable listing ID.
- The backfill covers every legacy issuer, current/reference/secondary symbol, retained ticker alias, and attributable exact series in price, ownership, corporate-action and short-data tables.
- Existing row IDs, financial values, source documents, historical tables, foreign keys and public routes remain unchanged.
- A legacy source key proves only its existing identity; migrated securities remain `Unknown` and listings remain `Legacy` with unknown MIC, currency and quote scale.
- Null and empty-string ticker sentinels remain unattributed and are excluded from listing registration and audit expectations; their original rows and values are retained.
- Unattributed issuer-level rows stay issuer-level; never assign an old ambiguous price, split or holding to today's primary ticker.
- An unattributed split blocks a history replacement unless the series is a venue listing whose own capture or chart states the same event (same ratio, same-event window).
- A US series' full-history replacement removes an unattributed split its own evidence settles: a row attached to the listing states the same event, or the provider that captured it reports no split near the date and the fetched bars, traded on both sides of the date, do not jump by its ratio there (only for a ratio the jump detector treats as material). Every other listing of the issuer whose stored bars cross the date must state the event itself, or, for an active US line, its own series fetched then must say the same (no split reported near the date, traded on both sides, no jump by the ratio); its stored bars never disown the event, since they may already be restated. Anything else keeps the refusal.
- A series whose own fetched bars step by an unattributed split's ratio exactly once near its date, in its direction and never back, with the step across the date itself, while the provider reports no split near it, takes that split as its own listing row; so does a sibling line whose own fetched series (active US) or stored bars (inactive or venue lines) step the same way. A line holding a row of its own near the event, or another unattributed row near it with a different ratio, takes none. The issuer-level row then goes, once no other line crossing the date holds it, and the price reconcile restates each series on its own pass. A coincidental move of exactly a material ratio at that date is the accepted risk.
- A US ticker SEC lists first does not take the presentation while it holds no stored price and the presenting line still trades; it stays a directory-listed line and takes over on the first sync after its first bar.
- A verified listing requires source evidence, MIC, currency and positive quote scale; legacy migration does not grant verification or international publication.
- Historical symbols and reused tickers keep separate source keys and listing IDs; one symbol never merges different issuers.
- Database writer guards synchronize issuer changes and register newly observed exact historical series from EF, bulk imports and retiring binaries.
- Writer guards are recurring reconciliation and stay installed after the finite backfill completes.
- `EquityIssuerRepository.GetByCik` reads native issuer facts; `EquityDailyStockPriceRepository.GetByListing` reads native `EquityDailyStockPrice` rows by stable listing ID.
- `CommonStockRepository.GetByTicker` reads the registry first and preserves the legacy lookup as a compatibility fallback.
- Legacy customer references remain valid source keys; no customer rows or portfolio economics are rewritten.
- Existing URL aliases and canonicals retain their current MVC behavior; international routes remain a separate exchange-qualified MVC surface.
- Deleting a legacy stock clears only the issuer bridge; registry lineage remains and new identity deletion cannot cascade through retained mappings.
- Both migrations refuse destructive rollback; roll application binaries back with tables and writer guards intact.

## Verification and rollout

- Run `scripts/verify-equity-identity.sql` with `psql -v ON_ERROR_STOP=1` in the financial database; zero missing issuers/attributable series and enabled guards are required.
- This is a finite backfill of existing identities plus recurring write-time synchronization; retire only the backfill procedure after the completion audit passes and old writers are retired, never the guards needed by continuing legacy writers.
- Apply against a restored production backup first and compare every legacy table's row count and content before authorizing production execution.
- Retain a tested database backup and point-in-time recovery through rollout; schema migration creates triggers and can wait for concurrent writers, so schedule a maintenance window sized from the restored-copy rehearsal.
- Deploy the schema and backfill before registry readers; verify completion and existing URL behavior before enabling the new binaries.
- The old storage remains the compatibility representation of the same data; removing it requires a separate, proven migration of every dependent reader and writer.

## Native storage and retirement

- Company facts live on `EquityIssuer`; registration facts and share quantities live on `EquitySecurity`; import checkpoints live on `EquityListing`.
- `EquityIssuerPresentation` selects a default listing for issuer-only requests and refuses listings belonging to another issuer.
- `EquityDailyStockPrice` stores exact listed bars; `UnattributedDailyStockPrice` preserves observations whose original listing is unknown, including IDs shared with a later exact-listed observation.
- Transitional price triggers preserve inserts, resettlements, and deletes atomically while older writers remain deployed.
- `scripts/verify-native-equity-prices.sql` compares every original price field in both directions before enabling native-only writers.
- This is an intermediate implementation: complete financial/customer consumer migration and verified retirement of old tables are required before the task is finished.

## Euronext product identity

- Follow only the supplied official product URL whose ISIN and MIC match the directory record.
- For a share, read issuer code from the product's `custom.instrument` record after matching ISIN, MIC, ticker, product key, and source type; unrelated global settings are not identity evidence.
- Retain the exact instrument JSON and source URL; Euronext's broad `STOCK` type does not establish ordinary-share or receipt form.
- An exchange-traded fund, commodity or note, read from each market's product list (`euronext-etp`), keys its issuer on the product issuer's own LEI from FIRDS, never on Euronext's issuer code, which names the sponsor every one of its funds shares; a row FIRDS states no LEI for is refused.
- A market's product list is read only where the catalog stores the venues its lines trade on (Milan's ETFplus, `ETFP`, is a stored Milan segment); FIRDS keeps product rows only on catalog venues, so when the catalog's stored venues change, the importer reads each stored full set once more for the venues that hold no product row, and a newly stored venue's lines are admitted on the next directory pass.

## Native quotation basis

- Preserve source metadata as immutable directory evidence; serialize capture with directory writes and refuse conflicting currency or scale.
- Currency evidence does not verify a MIC or classify the security; current metadata never establishes retired-symbol denomination.
- Capture rides existing chart requests; a finite source-metadata backfill remains a rollout prerequisite for consumers requiring explicit units.

## Source issuer identifiers and market directory import

- `EquityIssuerSourceIdentifier` binds an exact provider issuer code to a native issuer and immutable capture evidence; it contains no route records.
- Match existing issuers by exact source identifier, LEI, ISIN, a current U.S. security CUSIP explicitly connected through GLEIF's complete ISIN-to-LEI relationship set, or the CUSIP issuer number a security with an active listing shares (jurisdictions ANNA assigns to CUSIP Global Services, never US/CA); never match names or old CUSIP aliases.
- The issuer number joins a venue's temporary counter or rights line to its company; an issuer number already split across two issuers refuses the row, so existing splits are merged before the rule ships.
- Conflicting owners, legal identifiers, venue symbols, or quotation units reject the identity write atomically; a failed import discards its tracked graph.
- A line a directory quotes in another unit than the stored one is another line: the stored line ends, a successor opens in the stated unit, and prices in two units never share one history. A line bound by its own source listing identifier still refuses a unit conflict.
- Securities remain distinct by ISIN or an explicitly supplied source security identifier; a shared issuer never merges an ADR with its underlying share, and the source's broad `STOCK` type remains unclassified.
- Sources without public ISINs must supply both `SourceSecurityIdentifier` and `SourceListingIdentifier`; missing ISINs never match other missing ISINs, and ticker/name similarity never joins issuers.
- `EquitySecuritySourceIdentifier` and `EquityListingSourceIdentifier` retain exact source bindings and immutable evidence. A later valid ISIN may enrich the same security, or replace it under the same issuer number as described below; other conflicting bindings fail atomically.
- Separate source listing identifiers permit multiple currency counters for one security on one venue; replay and explicit source-identity renames preserve each listing independently, while a retired source listing cannot be silently reactivated.
- Preserve existing issuer profiles and presentation listings; new venues retain their own prices and symbols, and native rename history remains intact.
- Exception: a line on a market's `ExtendedSessionCodes` (Milan's after-hours `MTAH`) loses the presentation to its own share's regular line, and `IsCurrent` re-imports that regular line until it holds it.
- GLEIF capture requires exact issuer identity, complete unique related ISINs, stable publication/total metadata, and source-provided same-origin pagination without added filters; related ISINs are read 200 a page at a shared pace of 60 requests a minute, with throttled and failed requests retried after an exponential backoff.
- An issuer whose reported ISIN total exceeds 2,000 is not enumerated: the capture records only the requested ISIN, which the lookup itself confirmed, plus the reported total. Such an issuer still joins an existing row by source identifier, LEI or the exact ISIN, but not through a sibling ISIN or a sibling's embedded CUSIP, so a row known only under a sibling identifier (a depositary receipt captured without an LEI) would be created a second time rather than joined or refused.
- Validate ISIN check digits and LEI MOD 97-10 at both source and native-import boundaries; malformed related identifiers cannot establish ownership through an embedded CUSIP.
- Markets are code-owned in `EquityMarketCatalog` (venue set, country, currency, provider identity, session times); each has one `EquityMarketRegistration` row recording its pass state, and `DirectoryRefreshRequestedAt` forces an early pass. Workers read the table every cycle, never a host setting.
- A directory row becomes a listing only when the FIRDS universe (ESMA plus FCA, refreshed by `FirdsUniverseWorker`) lists its ISIN as a live share (CFI `ES*` or `EP*`) on one of the market's venue codes (`EquityMarket.FirdsVenueCodes`; FIRDS files Xetra by segment, never as `XETR`, a Nasdaq Nordic line under its lit book, Nordic@Mid and Auction on Demand segments or the First North SME growth-market code, and a Madrid line on XMAD or its dark midpoint book) and `EquityMarketDirectoryGate` confirms the market is the share's home: a directory that states a primary market (Xetra's `Primary Market MIC Code`) decides, unless FIRDS places the share's relevant venue outside the market's home venues and its competent authority in another country; Euronext's product link names the venue it homes each line on (a cross-listed line's market cell lists every Euronext venue quoting it, `XBRU, XPAR`, and links the home venue), and the Euronext source states a primary market only when that venue is a sibling market's, so such a row is skipped as that market's, while a line homed on the market defers to FIRDS' relevant trading venue rather than engaging the authority escape, which a Euronext link says nothing about. Every other row is counted as skipped, never failed, and unresolved rows retry on the next pass without deleting retained identities.
- A share row the home rule refuses is still admitted as its company's listing on the market when the company itself requested that line (`IssuerRequested` true on a live line of the market's own register and venues; a null flag is no request, so open-market inclusions never pass), its ISIN's issuing country is not one of `EquityMarketCatalog.IssuingCountriesHomedOutsideFirds`, no other catalog market homes the share by its own register lines or is named by the directory as primary market (`EquityMarketDirectoryGate.IsUnhomedRequestedLine`), and the store holds the company on no other market: no active listing outside the market's venues of a security with the ISIN or of an issuer with the register's LEI (`EquityMarketDirectoryImporter.IsHeldOnAnotherMarket`, read only for such rows). The row's own listing never counts, so later passes read it as current; when two markets hold a requested line of one unheld company, the market imported first keeps it. Such rows are counted as `Requested` in the cycle log. When the share's home market later lists it, the home row joins the same issuer and security and, when that market is in the share's issuing country, takes the company's presentation in the pass that makes its line presentable (`EquityDirectoryListingInput.HomeListing`, `EquityPresentationRule.PresentHomeLine`); a company already presented beside a presentable home line is never moved, so two home lines of one share never trade the presentation. The requested row is refused from then on while its stored line stays until the directory drops it.
- Xetra's home venues are every German exchange's operating MIC and its regulated and MTF equity segments, because Xetra's file states a regional exchange as the primary market of issuers first listed there (Volkswagen on Hannover, Mercedes-Benz on Stuttgart).
- A market's FIRDS home-share count (`FirdsInstrumentRecordRepository.CountHomeShares`) counts home shares only; a market's stored listings can exceed it by the requested lines admitted above. A market's FIRDS home-share count includes a live share when its relevant venue is a home venue. For a market with `HomeRequiresIssuerRequest` (Xetra), some home-venue line must also state the issuer requested admission or not state it (`IssrReq`, stored as `FirdsInstrumentRecord.IssuerRequested`). Oslo's main board, Nasdaq First North and Milan's after-hours book report their own listings as not issuer-requested, so other markets do not apply the flag. German open markets include thousands of foreign shares without issuer consent, which also gives them a German relevant venue.
- A verified listing whose directory row, product URL and symbol are unchanged is re-verified against the product page and GLEIF every thirty days; any change re-verifies at once.
- A listing missing its issuer LEI also re-verifies when FIRDS supplies a valid LEI, rather than treating incomplete identity as current for thirty days.
- If GLEIF explicitly has no ISIN mapping, confirm the live home-share FIRDS record's exact issuer LEI through GLEIF's single-record endpoint; never fall back after an ambiguous, conflicting or failed ISIN lookup.
- This fallback records FIRDS as the ISIN-to-LEI evidence and GLEIF as the legal-entity evidence separately; only the requested ISIN is linked, without inventing a GLEIF relationship or sibling securities.
- Recovered legal entities must remain ACTIVE with ISSUED or LAPSED registration; mismatches and invalid identifiers fail closed under the existing directory write guards.
- Give a catalog market a `DirectorySource` only after native migrations and exchange-qualified MVC surfaces have passed verification, because that is what starts its capture; source acquisition and import alone do not complete the whole-database cutover.

## Corporate action source listings

- Actions retain their original issuer, symbol, amounts, dates, provenance, and applied markers; nullable listing identity preserves unresolvable historical evidence.
- Backfill a split only when its exact recorded U.S. symbol or alias identifies one listing and no second retained event claims that listing/date.
- Historical dividends have no recorded listing or currency; leave both absent until source-backed capture supplies a separate attributed observation.
- Exact native actions are unique per listing/date; unattributed source rows retain their original uniqueness without blocking another venue.
- Recorded listing attribution is immutable, and reverse directory changes cannot invalidate an action's ownership or dividend denomination.
- Action validation locks its listing/security while checking ownership; native reads select an exact listing and never include sibling or unattributed events.
- Capture and reconciliation consumers must complete their native transition before foreign price writes are enabled.

## Mixed-version profile writes

- Legacy updates propagate only changed profile fields and changed per-listing memberships.
- Unrelated writes preserve newer native share counts, capitalization, checkpoints, lifecycle and presentation choices.
- Full profile copying remains limited to initial insertion and the historical backfill.

## Obsolete directory claims

- SEC ticker reassignment withdraws every obsolete U.S. directory claim under the locked issuer.
- Independent reference coverage protects its exact listing; foreign listings and all historical observations remain intact.
- A newly acquired reference claim on the displaced symbol refuses retirement when the locked graph is refreshed.
- A CIK that recently filed a successor-issuer report (Form 8-K12B, 8-K12G3 or 8-K15D5) and takes a ticker from the registrant the directory ledger listed under it until the latest captures continues that issuer in place: the issuer adopts the new CIK and keeps the old one as a secondary CIK, so it is neither retired nor duplicated; an unreadable EDGAR index keeps the incumbent until the next cycle.
- A report that trails the directory move still splits the company into the withdrawn predecessor and a shell under the new CIK; `EquityIssuerMergeManager` folds such a shell into the predecessor (`EquityIssuerMergeRequest.SuccessorFold`), joining the two listings of each ticker on the predecessor's listing, carrying the shell's listing and security identity over, and continuing the predecessor under the successor CIK.

## Market capture

- Beijing uses the ISO [BJSE market identifier](https://www.iso20022.org/sites/default/files/ISO10383_MIC/ISO10383_MIC.csv), CNY quotations and Asia/Shanghai time. Continuous trading ends at 14:57 and the closing auction ends at 15:00 under [BSE trading rules section 2.3.2](https://www.bse.cn/jygl_list/200028217.html).
- B3 uses the ISO BVMF market identifier, BRL quotations and America/Sao_Paulo time. Continuous trading opens at 10:00 in São Paulo and ends at 15:55 in New York, with the closing call uncrossing at 16:00 there, so `EquityMarket.CloseOn` restates the São Paulo close for a trading day: 17:55 while the US keeps standard time, 16:55 under US daylight saving. It states no price provider.
- Korea Exchange boards use the ISO XKRX (KOSPI, `.KS`), XKOS (KOSDAQ, `.KQ`) and XKON (KONEX, no suffix) market identifiers, KRW quotations, six-character padded numeric tickers (`NumericTickerWidth = 6`), and Asia/Seoul time with no midday break: continuous trading runs 09:00 to 15:20 and the closing call uncrosses at 15:30. Their official directories are supplied by the host rather than FIRDS.
- A registered market can lack an available price provider; absent symbol suffix and exchange-code fields must remain null together, and no provider identity may be guessed from the venue name. Split-basis audits must retain applied markers when that provider cannot reconcile the market.

- London directory discovery reads the one instrument list the exchange's report index names on its document host, with its publication date; an index that names none, several, an off-origin file or no date, or a workbook older than the committed directory, fails the pass and never reconciles a shorter or older market.
- London's exchange-traded funds come from the same list's ETF sheet under their own source key. One fund trades on several currency lines (IWDA in dollars, SWDA in pence), and each is its own listing of the fund's security, identified by ISIN, venue and stated currency and quoted in that currency's unit; a share keeps one line, the one quoted in the venue's currency.
- London's exchange-traded commodities and notes come from the same list's ETC and ETN sheets under a third source key, one listing per currency line like a fund. The sheet never sets the kind: FIRDS must record the line as a live product (CFI `EY`, a note), so the many lines FCA files as debt are refused by the gate. A market whose venue publishes several product lists runs every one of them, each reconciled under its own key.

- Every catalog market with a directory adapter is captured; there is no per-market switch. `EquityMarketDirectoryWorker` runs each such market's directory pass within a minute of start-up, once `FirdsUniverseWorker` has stored a full set for the market's authority, and again once a day.
- Prices, quotation evidence and corporate actions are captured for every verified listing on a catalog market. An instrument without an ISIN also requires paired security/listing identifiers from the same authoritative directory; price writes bind its immutable security ID.
- Catalog daily-price imports admit a session thirty minutes after the later of its configured continuous close and closing-auction end, in the venue's timezone. Forward imports and complete history replacements use the same exclusive date cutoff; US and retired-series rules remain unchanged. A returned bar is still required, so weekends and holidays never create observations.
- Catalog enrichment runs after price batches finish; the US worker retains global corporate-action reconciliation and excludes duplicate catalog forward imports.
- Shanghai, Shenzhen and Hong Kong have quotation metadata in the catalog; their official directories are supplied by the host rather than FIRDS. Catalog registration alone creates no active listings. Hong Kong requires its canonical five-digit numeric exchange code before converting to the provider’s four-digit minimum width; alternate spellings are ineligible, so two source tickers cannot normalize to one price symbol.
- Complete source-identified snapshots validate every referenced binding, including withdrawn listings, before changing current claims. A row stating an ISIN that conflicts with its bound security is the exception: its own import refuses it, every listing of that security keeps its claim unchanged, and the rest of the snapshot applies. A reissue under the same issuer number is not a conflict unless another security already holds the new ISIN. That is the CUSIP issuer number in a jurisdiction without a national agency, which ANNA assigns to CUSIP Global Services (a share consolidation or capital reorganisation; US and Canadian ISINs are excluded), or the issuer code India's numbering agency writes into every Indian ISIN (each split or consolidation re-serials the share). In either case the bound security takes the new ISIN and keeps its listings, while the immutable source records keep the old one. Fund holdings still filed under the old ISIN stop matching the listing until the fund files again. Each listing identifier records its own directory claim; a shared listing remains active until its last current claim disappears, preserving separate currency counters and other directories’ listings. Withdrawal revokes capture eligibility without inventing a delisting date; reappearance and renaming preserve the original listing identity.
- Optional authoritative security type and admission date enrich unknown metadata; contradictory values reject the complete row transaction.
- `EquityMarketRegistration` holds one row per catalog market recording pass state only: the last refresh, the last directory counts, the last error, and a refresh request. Setting `DirectoryRefreshRequestedAt = now()` on an adapter market's row runs its pass on the next control tick.
- The `Enabled` column is retired and unread; a later migration drops it.

## Current directory across markets

- `EquityIssuerRepository.GetCurrentDirectory()` is the live directory across every market: an issuer whose presentation listing is active and is either a US listing or a venue listing a directory adapter verified (`IdentityState == Verified`). A legacy non-US presentation belongs to neither directory. `GetCurrentUsDirectory()` keeps its US-only universe for the surfaces that are US by contract (the metric screener, indexes, REST, ALVIS, and the MCP datasets sourced from US regulators).
- `GetCurrentDirectoryIssuer(id)` and `GetCurrentDirectoryByIds(ids)` are the single-issuer and batch forms; `IsCurrentDirectoryIssuer(issuer)` is the in-memory twin for an already loaded graph.
- `EquityListingSymbol` is the one spelling of a listing for people, logs and file names: the bare ticker for a US listing, `MIC:TICKER` for a venue listing (`MIC-TICKER` where a file name needs it). A directory ticker never contains a colon, so the display form cannot collide with a ticker.
- MCP tools read that spelling back through `ResolveListing`. A bare ticker always means the US listing (`AIR` is AAR Corp), `MIC:TICKER` names one active, verified venue listing (`XPAR:AIR` is Airbus), and a catalog provider suffix (`MC.PA`, `0005.HK`) is tried only after the US lookup misses. A venue claim shared by two listings fails closed as ambiguous. A venue line its exchange directory withdrew is read only by readers of its stored daily history (`GetStockPrices`, `GetTechnicalIndicators`) through `ResolveListingIncludingRetired`, and only when no active line claims the `MIC:TICKER` and the line passes `GetReadableRetiredVenueListings`: verified, outside the US, not an exchange-traded fund or note, its ticker held by no active line or alias on its code and by no other withdrawn verified line there, and its issuer listed nowhere today. Each such answer opens with a notice naming the exchange and the last stored session (and the delisting date when one is recorded); readers of a current figure keep refusing the line and point to the price history.
- Price and dividend tools read the resolved listing's own series, labelled `MIC:TICKER` in the unit the exchange quotes. Financial statements and facts resolve the listing's issuer, and fund holdings match the listing's ISIN. Tools whose data comes from US regulators answer a `MIC:TICKER` symbol with `EquityListingSymbol.UsOnlyNotice` instead of "not found".
- Document search and filing lists scope a `MIC:TICKER` symbol to its issuer's documents, never a chunk ticker: chunks keep the presentation ticker they were cut under (HSBC's under `HSBC`, Airbus's under the `AIR` AAR also uses). A venue company's own list keeps its ESEF reports, which unfiltered lists hide, and listed documents are labelled with their filer's display symbol.
- An ADR and its home listing can still be separate issuers until they are merged, so `BP` and `XLON:BP` may return different fundamentals.
- Website discovery draws its candidates from the current directory and hands each source the issuer's LEI, ISIN, venue code and market country. The SEC filings source skips a CIK-less issuer, Wikidata joins a CIK-less issuer on its LEI (property P1278) and an SEC registrant on its CIK only, and the Equibles account source offers the website the account's stock profile names for a mirrored listing. `StockWebsiteDiscovered` carries the venue code of a verified listing and null for a US listing.
- A shared platform (social network, encyclopedia, regulator, data aggregator; `IssuerWebsitePolicy`) is never an issuer's website: discovery rejects it, and the SEC refill treats a stored one as missing so every issuer on that host does not share one investor-relations site.
- Hosts a listed issuer runs as its own site (apple.com, amazon.com, facebook.com) are not shared platforms; the SEC refill repairs US issuers only.

## Holdings replay identity

- Native import preflight retains the stored full-grain/CUSIP observation key before assembling both position and manager writes.
- A permanent insert guard refuses incompatible keys from unprepared writers before they can alter either positions or another security’s allocations.
- Both generations serialize on native issuer locks; original position IDs, source facts and attribution IDs remain intact through replay and final storage retirement.

- Each catalog price batch reserves at most 25 due enrichment attempts, even when price retries replenish the queue.
- Recent-price listings never asked for their newest settled close precede retries, which precede already-current series; each tier rotates across markets and keeps oldest-attempt ordering across restarts.
- A newer venue-owned bar permits the longer fallback interval only while it covers the latest settled date; stale venue coverage resumes from its last observation through the normal resettle window.
- A non-US history replacement refuses a response whose settlement cutoff predates an already stored session; the next reconciliation fetches a complete current basis.
