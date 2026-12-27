### Changed

- `GetLatestClosingPrices` answers a list of US tickers with five reads (who holds the tickers, those companies, the
  newest closes, the splits and the year of closes) instead of several for every ticker. The answers are the same.

### Added

- `EquityIssuerRepository.ResolveByTickers` names the exact US line of every ticker in a list that one company alone
  claims, and leaves every other ticker to `ResolveByTicker`.
- `EquityDailyStockPriceRepository.GetNewestTraded` and `GetTradedCloses` read the newest bars, and the closes of a
  window, for several listings at once.
