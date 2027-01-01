### Fixed

- **Financials**: `GetFinancialFact` and `CompareFinancialFact` no longer answer the fourth quarter of a balance, such
  as cash, with a figure of another day when the company's year-end is known and its year-end balance is missing. Before,
  the prior year's balance could be shown, because an annual report can label both of its balance dates as its own fourth
  quarter. A history without a period filter still shows every date.
