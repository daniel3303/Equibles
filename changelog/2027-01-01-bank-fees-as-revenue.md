### Fixed

- Bank revenue no longer shows one contract or real estate fee as the total where the same filing puts that fee inside
  its noninterest income. Net interest income plus noninterest income takes its place where nothing else the bank
  reports as revenue is on another basis, or where one filing's other lines add up to that sum. In the second case the
  period stays empty if another revenue tag totals it differently, or if a later quarterly or annual report changes
  either line. A contract revenue figure its own filing proves to be the whole revenue before interest expense stays.
  Direct reads of the tag still show it as filed.
- The reason a bank's revenue is missing for a period no longer changes with the `form` filter.
