### Fixed

- **Financials**: asking `GetFinancialFact` or `CompareFinancialFact` for the fourth quarter of a balance, such as cash
  or total assets, now gives the year-end figure of a company that reports quarters. Before, the answer was empty,
  because filings state that balance under the year only. A company that reports only by year or half-year still has
  no fourth quarter.
