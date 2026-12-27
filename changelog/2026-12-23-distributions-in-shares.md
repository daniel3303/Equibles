### Added

- A cash-dividend row can say that a payment was made in shares and not in cash, such as a spin-off. `CashDividend.InKindPerShare` holds that part, `CashDividendKinds.DistributionInShares` names it, and `IncomePerShare` leaves it out. The column is empty while the form of payment is not established and zero where it is established as cash. `AmountPerShare` keeps the whole amount, so price adjustment does not change. The Equibles account sync stores the part when the account states it. Nothing sets it from filings or prices yet.
