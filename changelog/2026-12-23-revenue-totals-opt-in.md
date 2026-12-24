### Changed

- Read proven revenue totals only in a host that asks for them. A host registers `RevenueTotalsOptIn` and gives it to `FinancialFactComparisonReader` where it builds one; without it, `GetFinancialFact`, `CompareFinancialFact`, `GetFinancialStatement`, `GetRevenueBreakdown` and the comparison reader keep the figure under the alias's first tag, as before. This repository's MCP server and web app opt in, so their figures stay the same. The choice is separate from `IAnnualFinancialFactsReader`: registering that reader, or its `ReadsLaterReports`, turns nothing on.
