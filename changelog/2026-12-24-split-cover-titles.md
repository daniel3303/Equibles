### Fixed

- Read SEC cover-page 12(b) security titles in full when a filing splits them across `ix:continuation` tags,
  trailing untagged text in the same block, or continuation rows in the registration table, and replay stored filings
  whose recorded title stopped at a split boundary so preferred and debt listings classify accurately.
