### Added

- SEC Form 25 and Forms 15-12B, 15-12G and 15-15D, with their amendments, are recognized document types: an issuer's own notices that it leaves an exchange or ends its registration or reporting. The default sync does not read them; add them to `DocumentScraper:DocumentTypesToSync` to collect them. The exchange's own removal notice (25-NSE) is not stored as a filing of the issuer.
