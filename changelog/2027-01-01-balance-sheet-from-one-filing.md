### Fixed

- **Financials**: a balance sheet whose newest figures come from several filings and do not add up now takes its lines
  from the newest filing that states assets, liabilities and equity and balances, temporary equity and noncontrolling
  interests included. The statement, `GetFinancialFact`, `CompareFinancialFact` and the stock page show the same filing.
  A line that filing does not state keeps its own newest figure. Nothing changes where one filing states the figures
  shown or no filing balances, for a figure of the notes or a share count, or for a statement as it stood on a past day,
  a form filter or the as-originally-reported reading.
