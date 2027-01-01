### Fixed

- Read European annual reports whose page layout takes them past the 50 MiB extraction limit. Their figures are stored from a copy without the layout, which has the same facts in the same order; the report as filed is kept beside it and gives the text. The index reader fetches inline reports up to 160 MB, so a report refused at the former 50 MiB ceiling is tried again. A report that is still too large, or that proves no annual period, stays refused and is not fetched on every cycle.
