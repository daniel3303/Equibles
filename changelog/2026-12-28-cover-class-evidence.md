### Added

- Keep what each SEC filing's cover states about its registered securities: title, symbol, exchange, share class and share counts, with the day the shares were counted. Until now only the latest statement of each symbol was kept, without its share class. An amendment or later filing no longer hides what an earlier one said, and a class the cover does not state stays empty.
- Read the covers of stored reports again, a set number per cycle, with `XbrlFactsExtraction__CoverEvidenceReplayPerCycle`. It is off by default and covers companies that report earnings per share by class.
