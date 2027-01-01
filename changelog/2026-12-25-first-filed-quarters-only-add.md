### Fixed

- **Financials**: a host that asks for fourth quarters of revenue as first filed no longer loses a figure it shows
  without them. `GetFinancialFact` and `GetFinancialStatement` keep every such quarter at its value; the option only
  adds a quarter that is missing, or marks one as first filed. A quarter that later filings confirm keeps its filing
  day too, and a figure the host notes for the quarter keeps its place. A quarter is marked only where the company's
  release agrees with it, or states no total and the host shows such quarters. A fourth quarter asked for without a
  year is answered with the same year as without the option.
- **Financials**: the check against the release compares only amounts in the currency the company files in, and allows
  for the rounding the filing declares or its figures show, whichever is coarser, in both parts of a bank's revenue too.
  A release that names another currency confirms nothing.
