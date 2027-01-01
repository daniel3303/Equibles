### Fixed

- Bank revenue no longer shows a tagged total that the filing's own lines prove to be taken after the loan loss provision.
  The period shows a standard total where the filings state one: a total the bank tags, before interest expense included, or
  net interest income plus noninterest income as the newest reports state them. Otherwise it stays empty. A tag the filing
  does not prove either way stays in the history, and direct reads of the tag still show it as filed.
- A bank revenue comparison uses the confirmed total for the period when the filing evidence supports one.
  A fallback sum requires both lines from one filing column.
- Annual growth of a bank whose totals were taken after the provision now compares the standard totals shown in their place.
