### Fixed

- Find every stored Form NPORT-P report of a fund series by its SEC series id (`NportFilingRepository.GetSeriesFilings`, `GetSeriesReportsByPeriod`). A series whose reports sit under a tracked stock for some periods and under the trust's registrant for others showed only one of the two sets. A fund without a series id is still read within its registrant.
