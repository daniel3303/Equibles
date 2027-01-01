### Fixed

- **Financials**: a balance sheet whose newest figures come from several filings and do not add up now reads the newest
  filing that states assets, liabilities and equity and balances. The statement, `GetFinancialFact`,
  `CompareFinancialFact` and the stock page show the same filing. A date where no single filing balances is unchanged,
  and a form filter or the as-originally-reported reading still shows the filed figures.
