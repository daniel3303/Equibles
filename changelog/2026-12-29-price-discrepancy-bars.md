### Added

- Let a deployment that verifies stored prices end a weekly or monthly bar at a confirmed price discrepancy, as at an
  unconfirmed split, by registering `IPriceDiscrepancySource`. The answer names it a price discrepancy, never a split.
  Nothing is registered by default, so self-hosted prices are divided by splits alone.
