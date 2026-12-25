### Added

- `GetFinancialFact` and `GetFinancialStatement` show the half-years of companies whose filings state half-years and no
  quarters, such as HSBC and Sanofi, as periods `H1` and `H2`. A second half that no filing states is worked out from the
  year and marked as derived. A host that collects a national regulator's half-year reports registers their form with
  `InterimReportForms`.

### Changed

- `GetFinancialStatement` without a period now returns the newest half-year of such a company, where it used to skip it for
  the last full year.
