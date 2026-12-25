### Changed

- Read the 52-week ranges of `GetLatestClosingPrices` and the values of `GetTechnicalIndicators` across a split of a US listing whose stored closes were judged to run through it (`StockSplit.PriceHistoryEvidence`), a ratio between 1:2 and 2:1 included. The judgment has to cover the whole requested range; a host that judges no closes keeps its answers.

### Added

- `CertifiedSplitBasis.ChartWindow` and `CertifiedSplitBasis.RangeWindow`, the windows of a US series on its restated splits and that judgment, and `CertifiedSplitBasis.UnconfirmedRestatements`, the splits of a listing that its closes are not confirmed restated across.
