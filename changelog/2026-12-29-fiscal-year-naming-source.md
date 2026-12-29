### Added

- Record who settled how a company names its fiscal year (`EquityIssuer.FiscalYearLabelOffsetSource`): its annual reports, read by the financial facts import, or its own disclosures, read by a host application. The import no longer changes or clears a naming a host settled, and an issuer merge that moves the retired company's figures moves its naming with them, value and source together.
- Keep what the annual reports alone say beside the naming readers use: what up to three recent annual reports agree on (`FilingFiscalYearLabelOffset`) and what the reports for most of the last seven consecutive fiscal years say when a few are mistyped (`FilingMajorityFiscalYearLabelOffset`). The labels printed for a company do not change.
