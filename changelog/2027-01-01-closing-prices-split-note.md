### Fixed

- **Prices**: the `GetLatestClosingPrices` note on a 52-week range that starts at a recent split no longer tells the
  assistant to call `GetStockSplits`, which a self-hosted server does not serve.
