### Added

- Read the financial facts of archived SEC annual and quarterly reports whose filer left the market, a set number per cycle, with `XbrlFactsExtraction__ArchivedReportsPerCycle`. It is off by default. A fact is stored only where the report proves it is the filer's own and the filer's reports show its fiscal year, never on the year end recorded for the company today. Facts from Company Facts or a live filing are left as they are.
- Recognize the retired report forms 10-K405, 10-KSB and 10-QSB and their amendments, so filings on them can be archived and searched by form. The filing scraper does not sync them unless configured to.
