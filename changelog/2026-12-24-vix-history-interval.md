### Added

- Accept `interval` (`daily`, `weekly` or `monthly`) on `GetVixHistory`, as `GetStockPrices` already does, so a long VIX
  history fits in one small answer. Weekly (ISO week) and monthly bars roll up the stored daily candles (first open,
  highest high, lowest low, last close), are dated by their last session, and are marked partial where the date range
  cuts the period or the period is still trading. `daily` stays the default, so existing calls are unchanged.
