### Changed

- Read the 52-week ranges of `GetLatestClosingPrices` and the values of `GetTechnicalIndicators` across a split of a
  listing in Japan or Canada whose stored closes were judged to run through it (`StockSplit.PriceHistoryEvidence`). In
  every other market outside the United States a captured split still cuts them, and a host that judges no closes keeps
  its answers.
- `CertifiedSplitBasis.UnconfirmedRestatements` follows the same rule for a listing outside the United States, so no
  split reads as unconfirmed that the prices are read across.

### Added

- `CertifiedSplitBasis.VenueWindow`, the window of a listing outside the United States on that judgment, and
  `ComparablePriceWindow.FromSplit`, the same window without the days before the split that limits it.
