# Deutsche Börse delayed post-trade fixture (Xetra, location DETR)

Source: `https://mfs.deutsche-boerse.com/api/DETR-posttrade` (the listing) and
`https://mfs.deutsche-boerse.com/api/download/<part>` (each part, a redirect to a storage URL signed for seconds).
Terms: `https://mds.deutsche-boerse.com/mds-en/real-time-data/Delayed-data`.

Every file here is a real capture:

- `listing-2026-12-08T2233Z.json`: the whole listing at 2026-12-08 22:33 UTC, 2,644 names: the 1,321 minute parts of
  2026-12-07 and of 2026-12-08 (00:00 to 22:00 UTC) and two daily files the service names but does not serve.
- `DETR-posttrade-2026-12-07T11_00.json.gz`: one whole midday part, 573 rows, untouched.
- `DETR-posttrade-2026-12-08T00_00.json.gz`: one whole part of a minute with no trade, a 20-byte empty gzip.
- `excerpt/`: 40 parts of the 2026-12-07 session, each the real part with only the rows of seven ISINs kept, in file
  order, re-gzipped (the gzip header's time is zero). The parts are 07:00 to 07:04 (retail fills before the open),
  08:00 to 08:05 (the opening auction and first continuous minutes), 08:15 (a USD print), 08:27 (a request for quote),
  11:00 to 11:02, 12:13 (a USD print and a zero-quantity print), every minute from 16:28 to 16:49 (the end of
  continuous trading, the closing auction, which uncrossed between 16:35:45 and 16:36:00 UTC, and the trade-at-close
  prints after it) and 19:05 (an evening retail fill). Parts with no row of the seven ISINs are empty gzips.

The seven ISINs, each a verified XETR listing in our directory:

| ISIN | Line | Kind | Why |
| --- | --- | --- | --- |
| DE0007164600 | SAP | share | order book, retail and midpoint (XEMA, RFPT) prints |
| IE00B4L5Y983 | EUNL | ETF | retail fills from 08:00 local, before the order book opens |
| DE000A0S9GB0 | 4GLD | ETC (rts 2) | a non-equity print on the order book |
| CH0454664001 | 2BTC | ETN (rts 2) | EUR prints plus a few USD prints of the same ISIN |
| LU2233156582 | PRAB | ETF | an off-book request for quote (XETU, RFQT) |
| DE000A0HL8N9 | 2GB | share | the specialist segment (XETS) and its midpoint (XEMI) |
| DE000A13SX22 | HLE | share | order-book prints with quantity 0 |

Neither recorded session holds a CANC or AMND row, so the tests that pin cancellations and amendments build their
rows in code with identifiers starting `SYNTH-`.
