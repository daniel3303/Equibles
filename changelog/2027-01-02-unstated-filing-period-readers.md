### Fixed

- Leave a filing’s covered period unknown when EDGAR supplies none. Fiscal year-end inference and insider trading
  plan reads require a stated period, and XBRL cover counts use the report’s period only when it is stated.
- Period-filtered lists of reports dated by first sight include only reports with a stated period. Without a date
  filter, reports with no stated period sort after reports with one.
