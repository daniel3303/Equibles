### Fixed

- **Financials**: when a balance sheet mixes figures from several filings and does not add up, it can read from one
  filing that states assets, liabilities and equity and balances, including any noncontrolling interests and temporary
  equity. When a newer complete filing states the assets and liabilities already shown, the highest-ranked such filing
  can supply its own equity if its sheet balances. Otherwise the figures shown stay in place in that case. The statement,
  `GetFinancialFact`, `CompareFinancialFact` and the stock page use the same selection. A line the chosen filing does
  not state keeps its own newest figure. Note disclosures, share counts, dated statements, form filters and readings
  as originally reported continue to show their filed figures.
