### Fixed

- Store the per-share figures of European tagged reports at their right size where another figure proves the report states
  them a thousand or a million times too large, and withhold them, with their xBRL-JSON copy, where nothing settles it.
- Read a number whose decimal separator does not fit its declared format, such as an EPS of 1,16 stored as 116. A number
  with digits missing or doubled around its separators (3,086,17) is left out and counted in the log, and what an earlier
  read stored from it in a European report is withdrawn.
