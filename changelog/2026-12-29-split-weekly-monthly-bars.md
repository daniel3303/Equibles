### Added

- List every part of a week or month that a split divides with `includeAllSegments` on `GetStockPrices`, each as its own
  bar with the sessions it covers.

### Fixed

- Stop weekly and monthly prices from combining sessions on both sides of a split whose stored history is not confirmed
  restated, which mixed two price levels and two share counts in one bar. Such a week or month now covers only its latest
  part, is marked partial, and names the split and the sessions it covers. Daily rows are unchanged.
