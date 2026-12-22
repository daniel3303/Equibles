# Nasdaq Nordic screener and instrument captures

- Captured on 2026-09-16 with plain GETs (user agent `Equibles/1.0`, `Accept: application/json`, no cookies) from `https://api.nasdaq.com`.
- `screener-shares.STO.MAIN_MARKET.sample.json` is the Stockholm main-market reply of `/api/nordic/screener/shares?category=MAIN_MARKET&market=STO&tableonly=false` (411 rows that day, one quoted in EUR) trimmed to 10 verbatim rows: AAK, ASSA B, ATCO A, ATCO B, ALIV SDB, BESQAB PREF B, ERIC B, INVE B, VOLV B and the EUR-quoted VSURE. `pagination.total` is rewritten to the kept count; every other value is unchanged. Share classes and depositary lines carry a space in `symbol`; `micCode` is empty on every row.
- `screener-shares.STO.FIRST_NORTH.sample.json` is the First North reply (`category=FIRST_NORTH`, 330 rows that day) trimmed to its first 4 rows the same way.
- `instrument-info.VOLV-B.json`, `instrument-info.4C.json`, `instrument-info.MAERSK-A.json` and `instrument-info.AALLON.json` are unchanged replies of `/api/nordic/instruments/{orderbookId}/info?assetClass=SHARES` for a Stockholm main-market line (`exchange` "Nasdaq Stockholm"), a First North Sweden line ("First North GM Sweden"), a Copenhagen main-market line ("Nasdaq Copenhagen") and a First North Finland line ("First North GM Finland"); the Helsinki main-market label "Nasdaq Helsinki" and the Copenhagen First North label "First North GM Denmark" were read the same day.
- `instrument-info.AINO.json` is the unchanged reply for a First North Sweden line too illiquid for continuous trading; its `exchange` is "First North GM Sweden Auction", the same venue named with its trading model. A census of all 27 Copenhagen First North lines the same day answered with exactly two labels, "First North GM Denmark" (24) and "First North GM Denmark Auction" (3), so a whole list holds the pair and no third spelling.
- Neither reply states a venue code: the list a line comes from (market plus category) names its MIC, and the instrument reply's exchange label must agree.

## Exchange notices

- Captured on 2026-12-22 with plain GETs and no cookies.
- `notice-search.STO.main-market.json` is the unchanged reply of `https://api.news.eu.nasdaq.com/news/query.action` for Stockholm's main-market share notices with `limit=20`: the newest 20 of the whole group, Copenhagen's and Iceland's among them, each with its number, headline, publisher, category and time (Central European), and no ISIN. `count` stops at 10000.
- `notice.*.html` are `https://view.news.eu.nasdaq.com/view?id=...&lang=en` pages with script tags and session identifiers removed; the notice text is unchanged. The first three were opened by the links of the former RSS feeds, which name a notice by a hash; the others by the search's own number.

| Page | Notice | What its layout adds |
|---|---|---|
| `move-to-first-north.STO` | 1484583 | facts in a table under conditional wording |
| `move-to-first-north.HEL` | 1484504 | one paragraph per fact, no currency |
| `move-from-main-market.HEL` | 1484513 | the same move as the main market tells it |
| `move-to-main-market.CPH`, `move-to-main-market-admission.CPH` | 1482486, 1482491 | two notices of one move, only the first with the last day |
| `admission.STO` | 1483912 | no venue code |
| `admission.HEL` | 1484250 | no currency |
| `admission-two-classes.STO` | 1480180 | a column for each share class, the segment naming the currency |
| `removal.CPH` | 1484518 | a bordered table |
| `removal.STO` | 1483716 | First North without its country |
| `removal.HEL` | 1483058 | filed under the main market's own category |
| `removal-with-rights.STO` | 1481040 | the share beside its equity rights, with immediate effect |
| `symbol-change.STO`, `symbol-change-correction.STO` | 1481747, 1481760 | a change for the day of the notice, and its correction |
| `symbol-change-first-north.STO` | 1476222 | issuer name, issuer code and symbol together |
| `isin-change.STO` | 1481012 | a reverse split, in a table |
| `isin-change.HEL` | 1473830 | the two ISINs alone |
| `isin-and-symbol-change.STO` | 1463944 | both at once |
| `observation-status.STO`, `share-count.HEL` | 1484009, 1484547 | leave the listing as it is |
| `trading-list.STO` | 1483992 | a foreign share quoted on the First North Trading List |
