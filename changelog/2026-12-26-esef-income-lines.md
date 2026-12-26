### Fixed

- Show the profit or loss lines an annual ESEF report presents, its own subtotals included, in the order and with the
  labels of the filing. Lines the filing does not state are never added up. A total that holds more than revenue, such as
  sales, services, finance income and associates together, now carries the filing's own name instead of "Revenue".
  Reports read before this change gain the lines as their packages are read again, at most 20 an hour
  (migration `AddEsefIncomePresentation`).
