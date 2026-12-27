### Changed

- Write a European instrument line only when the FIRDS register states something new about it. An import used to rewrite
  every stored line, about half a million rows, and the database spent minutes cleaning up after each one.
- `FirdsInstrumentRecord.ObservedAt` now says when a line was first stored or last changed, not when it was last read. Rows
  stored before this release keep the time of their last full read.
