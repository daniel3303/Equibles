### Added

- I added an optional check for 13F shares reported under a replaced CUSIP. Set `Worker__EnforceLateCusipPositions=true` to apply the checks during import and recover affected filings. By default the worker records the evidence without changing reported holdings.
