### Fixed

- **Financials**: a host that asks for fourth quarters of revenue as first filed no longer loses a figure it shows
  without them. `GetFinancialFact` and `GetFinancialStatement` keep every such quarter at its value; the option only
  adds a quarter that is missing, or marks one as first filed. A quarter the company's release states at another figure
  is not marked.
- **Financials**: the check against the release compares only amounts in the currency the company files in, and allows
  for the rounding the filing declares, including that of both parts of a bank's revenue.
