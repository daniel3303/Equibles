# Euronext exchange-traded products: GLEIF answers

Verbatim GLEIF API responses captured on 2026-12-08 (golden copy published 2026-12-08T08:00:00Z) for the ten
Euronext lines (nine funds and one note) the product-pass acceptance test imports. The Euronext list captures it reads are the unit-test
fixtures under `tests/Equibles.UnitTests/TestAssets/Euronext/Etfs/`, linked into this project.

| File | Request |
|---|---|
| `Gleif/isin_{ISIN}.json` | `https://api.gleif.org/api/v1/lei-records?filter%5Bisin%5D={ISIN}` |
| `Gleif/isins_{LEI}.json` | `https://api.gleif.org/api/v1/lei-records/{LEI}/isins?page%5Bsize%5D=200` |
| `Gleif/lei_{LEI}.json` | `https://api.gleif.org/api/v1/lei-records/{LEI}` |

GLEIF maps the three French funds' ISINs to the funds themselves and the note DE000A3G9SE0 to its issuer; it holds no
mapping for LU1681043599, IE0002XZSHO1, IE000VI9JH36, IE000XZSV718, LU1437018838 or IE000K5XQD29, whose issuers are
confirmed from the LEI FIRDS states.
Re-capture rather than edit.

The repository's commit hooks end each file with a newline, which changes nothing the client reads.
