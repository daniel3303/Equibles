### Added

- `HeldShareTotals` in `Equibles.Holdings.BusinessLogic` measures the shares 13F filers report in a stock, with calls and puts apart from the shares held outright, and is the one rule for a holder's percentage of the latter. `GetTopHolders` computes its percentages through it and `TopHoldersCapture.ShareTotals` carries it, so a host can print the same figure on its own surfaces. When no filer holds shares outright, the percentage is a dash instead of 0%.
