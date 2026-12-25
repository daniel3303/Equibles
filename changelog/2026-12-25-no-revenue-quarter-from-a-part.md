### Fixed

- **Financials**: `GetFinancialStatement` no longer shows a part of revenue as the whole fourth quarter. Where the
  company's total has a year and three quarters but no fourth quarter that holds, the revenue line took the quarter
  worked out from the next tag, often only the fees. It now takes that quarter only if the tag states the year at a
  figure the total was filed with too, and is left out otherwise. A fourth quarter a report states is never removed.
