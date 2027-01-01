### Fixed

- Store every trade of a Form 3, 4 or 5 whose dates carry a time zone (`2026-09-08-05:00`, which XML Schema allows). The
  date was refused and the trade dropped without a word; filings could end as an empty marker. Form 13F, Schedule 13D/G
  and the other SEC submission readers that refused such dates read them as well (`XmlCalendarDate`), and an ownership
  trade whose date still cannot be read is logged with its accession number and position.
- Keep the trades an amendment does not restate. A Form 4/A that corrects one trade deleted every trade of the original.
  An original and its amendments are now reconciled trade by trade, with the same result whatever order they arrive in
  (`InsiderFamilyReconciliation`). A trade corrected in its day, code, direction, title or holder replaces the one it
  corrects, one that restates several holders' trades as their sum replaces them all, and one that restates nothing is an
  added trade. An amended trade that several originals could answer is stored but never counted.
- Keep the holdings of a holder an amendment does not list. Listing one trust again removed every other holder's shares of
  that table.
- Give an amendment that names another filing's date to the original its trades restate. The filing of that date lost its
  trades, and the one really amended stayed beside its correction.
- Read an insider's position from the newest filing together with the report it amends and that report's other
  amendments, in `GetInsiderOwnership`, the holder list and the quarter-end count behind the free float. An amendment of
  one trade no longer hides the vehicles only the original lists. Where the two file different balances for one holding,
  the last row the amendment left standing counts, and the difference is kept beside it (`SharesInDoubt`).

### Changed

- Keep the share amounts of an ownership row exactly as filed, beside the whole numbers (`FiledShares` and
  `FiledSharesAfter`, both null where nothing is stated or no document was read since). A filing that lists a later
  day's trade between two of an earlier day is read in its own order only where these amounts prove every step of it, a
  stated closing of 0 included; a missing amount or a fraction proves nothing. Stored rows gain them in the re-read
  below, and a holding that closes at another balance because of it is listed in the dry run and needs the plan.
- Restore lost insider trades in the re-read of stored filings (parser version 18), marker-only filings included. It
  changes the rows of an original and its amendments only when they end exactly as a dry run showed, class, owner,
  holder and footnotes included: run `tests/Equibles.InsiderFilingsReplay`, read its report, and give the worker the
  plan it writes (`Worker:InsiderRepairPlanPath`). Filings whose change is not in the plan stay untouched and wait, and the insider
  counts of the quarters they belong to wait with them.
