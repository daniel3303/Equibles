### Fixed

- Cap total excerpts returned by multi-company `SearchDocuments(tickers)` at `max(maxResults, resolved companies)` with fair rank-order trimming and batch host document annotations once across all returned companies instead of once per company.
