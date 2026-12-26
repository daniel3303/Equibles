### Added

- Import 37 European Central Bank interest-rate and government-bond-yield series (`EcbInterestRateWorker` and
  `EcbInterestRateImportService`, running without a FRED API key): the three euro-area key policy rates (deposit
  facility, main refinancing operations `MRR_RT` and marginal lending facility), the €STR overnight rate, six AAA
  euro-area government spot yield curve tenors (2-, 3-, 5-, 7-, 10- and 30-year, continuously compounded), and monthly
  10-year convergence government bond yields for all 27 EU member states (`ECB-<key>`).

### Fixed

- Scope `EcbExchangeRateImportService`'s discontinuation sweep and trailing refresh window strictly to `EXR.` series so
  euro reference rate refreshes leave non-FX ECB indicator series active and untouched.
