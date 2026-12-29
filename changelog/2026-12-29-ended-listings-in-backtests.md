### Fixed

- Fund clone backtests, fund scores and the smart-money index no longer buy a listing that had already ended before the rebalance. They used to buy it at its last close, which then stayed flat. The rest of the portfolio is now bought with the full amount, and the coverage figures count what was left out. A listing that ends while the clone holds it stays at its last traded close until the next rebalance or the end of the window, and `GetInstitutionCloneBacktest`, the backtest page and the smart-money index state how many such holdings there are and the largest share of the clone they made up on any one day. A company that only changed ticker is named as such, not as an ended listing. No sale, payout or loss is assumed for them. Fund scores are calculated again.
- `GetStockPrices` says when no daily history is stored at all for a retired listing, instead of blaming the date range, and names the dates it does hold when a range starts after them.

### Changed

- The README states that a self-hosted install reads prices, dividends and splits from your own Equibles account, and that a listing which had already left the directory cannot be added to that sync.
