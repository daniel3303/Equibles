### Fixed

- **Searching inside one filing.** The search falls back to the search index when the filing's passages are replaced
  while its question is being matched by meaning, or when the chosen passages cannot be fetched. Before, the first case
  could answer that nothing was found and the second failed the search.
