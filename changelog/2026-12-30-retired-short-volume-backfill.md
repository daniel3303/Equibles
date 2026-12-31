### Added

- Fill in the daily short volume of US stocks that have since been delisted. The worker reads FINRA's past files a few
  dates per cycle, newest first, and only adds rows a delisted stock does not have. When a ticker was reused and its
  dates cannot be told apart, nothing is filed for it. Set `FinraScraper:RetiredShortVolumeBackfillEnabled` to `false` to
  turn it off, or change its pace with `FinraScraper:RetiredShortVolumeBackfillDatesPerCycle`.
