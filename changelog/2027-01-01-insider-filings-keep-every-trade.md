### Fixed

- Store every trade of a Form 3, 4 or 5 whose dates carry a time zone (`2026-09-08-05:00`, which XML Schema allows). The
  date was refused and the trade dropped without a word; filings could end as an empty marker. Form 13F, Schedule 13D/G
  and the other SEC submission readers that refused such dates read them as well (`XmlCalendarDate`), and an ownership
  trade whose date still cannot be read is logged with its accession number and position.
- Keep the trades an amendment does not restate. A Form 4/A that corrects one trade deleted every trade of the original.
  An original and its amendments are now reconciled trade by trade, with the same result whatever order they arrive in
  (`InsiderFamilyReconciliation`); an amended trade that no original trade can be told for is stored but never counted.
- Read an insider's position from the newest filing together with the report it amends and that report's other
  amendments, in `GetInsiderOwnership`, the holder list and the quarter-end count behind the free float. An amendment of
  one trade no longer hides the vehicles only the original lists. Where the two file different balances for one holding,
  the last row the amendment left standing counts, and the difference is kept beside it (`SharesInDoubt`).

### Changed

- Restore lost insider trades in the re-read of stored filings (parser version 17), marker-only filings included. It adds
  or removes stored rows only as a dry run showed: run `tests/Equibles.InsiderFilingsReplay`, read its report, and give
  the worker the plan it writes (`Worker:InsiderRepairPlanPath`). Without a plan those filings wait, and everything else
  is brought up to date as before.
