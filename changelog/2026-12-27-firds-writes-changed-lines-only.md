### Changed

- Write a European instrument line only when the FIRDS register states something new about it. An import used to rewrite
  every stored line, about half a million rows, and the database spent minutes cleaning up after each one.
- `FirdsInstrumentRecord.ObservedAt` now says when a line was first stored or last changed, not when it was last read. Rows
  stored before this release keep the time of their last full read.
- Keep every stored line when a FIRDS full set states none of its category, and let one importer at a time work on an
  authority's register, so a line another importer just added is never retired.
