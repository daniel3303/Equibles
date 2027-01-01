### Fixed

- **Financials**: `GetFinancialStatement` leaves a worked-out fourth-quarter revenue empty when the same filing states a
  higher revenue for that year and nothing the company filed confirms the smaller quarter, which then covers only part
  of the company's revenue.
