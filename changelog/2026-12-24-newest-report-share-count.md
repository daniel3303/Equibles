### Fixed

- A company's share count now follows its newest 10-Q or 10-K. The cover-page count is read from the filing itself when the SEC's company data leaves it out, and it stays until that data states it.
- When a newer 10-Q or 10-K states no usable cover-page count, its balance-sheet count replaces the older cover-page count, provided both count the same shares.
