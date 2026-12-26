### Fixed

- Show the profit or loss lines an annual ESEF report presents, its own subtotals included, in the order of the filing.
  Reports whose package does not prove that order keep the standard lines. Lines the filing does not state are never
  added up, and a figure the statement already shows is not repeated under a second name.
- Keep those lines for a year that a later report restates or a second copy of the same report repeats. Each line shows
  the latest filed figure.
- Name a total that holds more than revenue, such as sales, services, finance income and associates together, as the
  filing does instead of "Revenue".
- Reports read before this change gain the lines as their packages are read again, at most 20 an hour
  (migration `AddEsefIncomePresentation`).
