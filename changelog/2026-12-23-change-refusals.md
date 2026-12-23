### Added

- Say on each captured row of `GetFinancialFact` why its change may not be shown. `YearChangeRefusal` and `FiveYearChangeRefusal` answer for the same period one and five years earlier with a `ChangeRefusal` reason: a revenue part beside a proven total, or a year a later annual report restates with no one report stating both sides. A change over several years is answered from its own two ends, on the whole series, whatever rows the answer shows. A new cause is a new `ChangeRefusal` value. The answer's text and figures are unchanged.

### Changed

- Load the evidence behind `Comparable` only for a reader that compares. `RevenueTotalFacts.Load` now gives the totals to read, and `RevenueTotalFacts.LoadComparable` gives them with the evidence, from one read, as `ComparableRevenueTotals`, which carries `Comparable` and `AsOriginallyReported`. Peer comparisons, statements, breakdowns and the Financials tab no longer load it.
