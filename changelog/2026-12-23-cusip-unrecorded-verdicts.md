### Added

- Judge every number no record holds (`UnrecordedVerdictRule`) and store the verdict in `CusipCandidateVerdict`: whether it is an earlier number of its issuer's main share, on what proof, what it still waits for, and what it becomes when its holders continue or do not. The verdicts rest on the stored ownership filings, the holders of both numbers and each registrant's own filing list on EDGAR, whose dates are kept in `RegistrantFilingListRead`. They are for comparison only: no CUSIP is converted on them.
