### Changed

- A search inside one filing (`SearchDocument`) ranks that filing's own passages in memory instead of asking the index
  over every stored passage twice. This holds in a host that registers a `PassageWordCounts` list, as the MCP server and
  the web app do; query syntax, very long filings and a failed read still go to the index.
- In such a search a lone `&` or `-` between two words and a colon after a word are no longer read as query syntax, so
  `Steakhouse & Grill` finds its passages.

### Added

- `PassageWordCounts`, in how many of 50,346 random passages each common word stands, and
  `scripts/update-passage-word-counts.sh`, which counts it again.
