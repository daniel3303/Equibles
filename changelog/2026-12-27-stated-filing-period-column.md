### Added

- Add `Document.StatedReportingForDate`, a read-only database column with the period a filing covers. It is empty when the filing states no period, so queries can group filings by year without failing on the `-infinity` that `ReportingForDate` stores for them.
