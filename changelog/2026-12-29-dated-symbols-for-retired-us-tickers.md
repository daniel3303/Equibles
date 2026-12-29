### Added

- Read a departed US company whose ticker another company uses now by the ticker and its delisting date, such as
  `LO@2015-06-15`. The financial statement and fact, insider transaction and institutional holder tools answer under that
  symbol, and `LO` keeps reading the company that trades it today. The year alone (`LO@2015`) works when one listing of
  that ticker was delisted that year.

### Changed

- When a ticker belonged to more than one departed company, the error names the dated symbol of each instead of only
  saying the ticker is ambiguous.
