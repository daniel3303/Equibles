### Added

- Read the fee tables of US fund prospectuses from the last 16 months of the SEC's prospectus data sets (`FundClassFee`, `ProspectusDataSetWorker`): management, distribution, other and acquired-fund fees, total expenses, the waiver with its end date, and net expenses, per share class and with the date of the prospectus. Proposed prospectuses are left out, and a table that contradicts itself or mixes percentages with fractions is stored with the reason and never returned.
