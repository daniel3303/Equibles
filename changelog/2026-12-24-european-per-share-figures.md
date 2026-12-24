### Fixed

- Store the per-share figures of European tagged reports at their right size where another figure proves the report filed
  them a thousand or a million times too large, and withhold them where nothing does.
- Read a number whose decimal separator does not fit its declared format, such as an EPS of 1,16 stored as 116, and leave
  out a number whose separators have no single reading.
