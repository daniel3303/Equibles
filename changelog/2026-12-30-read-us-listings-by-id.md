### Added

- Pass the ID of a US listing in place of its ticker to every tool that reads stored history: statements and facts,
  insider trades, holders, filings, prices, indicators, dividends, short data, fails to deliver, congressional trades,
  offerings and contracts. It reads exactly that listing, also after another company took its ticker and when no
  delisting date is known, and the answer opens by naming the listing. The answer keeps to the dates the listing had the
  ticker, where they are known. Tools that read a current state refuse a listing that no longer trades, and the ones that
  merge current holders also refuse one whose company had two listings under its ticker.

### Changed

- When a ticker belonged to more than one departed company, the error lists each listing with its ID instead of only
  saying the ticker is ambiguous.
- The note about stored prices of a delisted US ticker gives the listing ID that reads them.
