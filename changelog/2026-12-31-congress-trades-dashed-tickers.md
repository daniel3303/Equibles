### Fixed

- Congressional trades of a share class listed with a dash, such as BRK-B, are found under its ticker. They are stored without the dash, so `GetCongressionalTrades` and the `ticker` filter of `GetMemberTrades` answered none. `GetMemberTrades` also prints the symbol as it is listed (BRK-B, not BRKB).
