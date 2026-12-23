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

The Milan pass's two new lines were captured on 2026-12-09 (golden copy published 2026-12-09T08:00:00Z): GLEIF maps the
commodity IE00B579F325 to its issuer (`isin_IE00B579F325.json`, `isins_635400BMHI1HQJRHYS23.json`) and holds no mapping
for LU3425654848, whose fund FIRDS names (`isin_LU3425654848.json`, `lei_254900H1RMX96Q4XKE39.json`).
Re-capture rather than edit.

The repository's commit hooks end each file with a newline, which changes nothing the client reads.
