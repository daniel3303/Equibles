### Added

- Let a host prove that filings date one flow period slightly apart. `NotedFigure.PeriodGroup` is an optional key: figures of one fiscal year and period that share it, and start and end within seven days of each other, are one period in `GetFinancialStatement` and `GetFinancialFact`. The form, concept and filing then decide which is shown, both as latest and as originally reported, where the later end decided before. The row keeps its own filing's dates, and a fact stored for any of the group's days still comes first. Two different amounts from one filing for the same dates of a group are left out with a logged warning. Without a key, answers are unchanged.

### Fixed

- Tell an `INotedFigureSource` the day a statement is read as of before it chooses its figures. The source was asked for what it holds today, so a figure a later filing had settled was missing from a statement read `asOf` an earlier day. A source implements the new `Read` overload with a `NotedFigureReadContext` to use the day; one that does not works as before.
