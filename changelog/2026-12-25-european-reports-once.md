### Fixed

- A European report stored from several sources can be listed and counted once. Market-wide
  search shows the strongest matching copy, preferring the main copy for the winning passage
  or a tied combined score. Every document still opens by its original ID.
- Both switches default to off. After running `RepeatedReports:MarkStored`, compare the full
  text of every linked pair before enabling `RepeatedReports:ListOnce`, even when the metadata
  matches. A rewrite at the same converter version can leave a link intact. Keep the reader
  switch off until every difference has been explained.
