### Added

- A search for a fund's ticker looks in that fund's own parts of its trust's filings first, then in the parts the funds share. A sibling fund's passages are left out, and a passage that crosses from one fund into the next is cut at the boundary. This holds for the ranked, phrase, full-text fallback and semantic searches.
- Each excerpt of a filing that covers several funds names the fund it is about, or says that it is not tied to one.
- When some of a fund's passages could not be read, the search says so instead of reporting that nothing matched.
- The rows printed above an excerpt that starts inside a table leave out those of another fund.
