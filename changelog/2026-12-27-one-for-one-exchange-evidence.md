### Added

- I added a record of what a share-for-share exchange would prove for a CUSIP that is refused because an earlier company under the same ticker used it (`CusipOneForOneShadow`), and a table for what filings state about such an exchange (`CusipReorgExchangeEvidence`). Nothing decides on either: every verdict, import and holding stays as it is.
- I added `RegistrantGapReader`, which tells a page how many earlier 13F quarters under an issuer's ticker belong to another company.
- I added `Worker__ReorgExchangeReaderFloor` (default 0). Readings of share-exchange filings made by an older reader version then count as unread, and their pairs are asked for again.
