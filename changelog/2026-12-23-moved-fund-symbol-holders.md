### Fixed

- Funds and notes whose symbol moved to another issuer in the listing directory get their 13F holders back: the number (CUSIP) and its stored positions now move to the issuer that lists the symbol, when settlement dates, annual fund reports, fund LEIs or the fund directory prove whose it is. A number the records cannot settle stays where it is, with a warning in the log.
