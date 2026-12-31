### Changed

- When several listings share a ticker, the error names up to five of them, with the listing ID or `MIC:TICKER` symbol
  that reads each one. This now also covers companies that trade today and exchanges outside the US.
- A former holder of a ticker that trades under another one now is shown with its current ticker instead of as delisted.
- The largest short volume ranking shows the name of an ETF or other exchange-traded product where the installation
  provides one. Other fund rows still show no name, never the name of the trust behind them.

### Fixed

- Daily short volume now says when no history is stored for a listing, and otherwise gives the first and last stored
  day when the requested dates have no rows. A delisted stock asked for without dates used to look as if it had no data.
