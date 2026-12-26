### Fixed

- **Financials**: `GetFinancialStatement` can leave fourth-quarter revenue blank when the company's total is
  unavailable for that quarter and the next tag appears to cover only part of revenue. A difference between
  annual figures in separate filings no longer disqualifies a quarter on its own.
