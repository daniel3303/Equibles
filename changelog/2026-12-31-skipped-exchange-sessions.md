### Fixed

- Report a trading session the exchange's delayed-trades file skipped once, as a gap in the past, instead of marking the market's fresh file as stale after every worker restart. A file that really stopped, was refused, read partly or failed still shows as a live failure, and the gap clears when the session's own file settles it.
- Fill the missing daily price of a skipped session from the last complete reading of that session where the stored capture proves it. The fill never replaces a stored price, minute prices stay missing, and a later settlement of the session replaces it, volume included, or withdraws it when the session's own file states no price for that listing.
