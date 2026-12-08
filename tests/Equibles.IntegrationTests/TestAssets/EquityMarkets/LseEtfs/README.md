# London exchange-traded funds: GLEIF answers

Verbatim GLEIF API responses captured on 2026-12-08 for the four London funds the product-pass acceptance test imports.
The ETF sheet it reads is the unit-test fixture `tests/Equibles.UnitTests/TestAssets/EquityMarkets/Lse/instrument-list.etfs.trimmed.xlsx`,
linked into this project.

| File | Request |
|---|---|
| `Gleif/isin_{ISIN}.json` | `https://api.gleif.org/api/v1/lei-records?filter%5Bisin%5D={ISIN}` |
| `Gleif/isins_{LEI}.json` | `https://api.gleif.org/api/v1/lei-records/{LEI}/isins?page%5Bsize%5D=200` |
| `Gleif/lei_{LEI}.json` | `https://api.gleif.org/api/v1/lei-records/{LEI}` |
| `Gleif/umbrella_{LEI}.json` | `https://api.gleif.org/api/v1/lei-records/{LEI}/umbrella-fund` |

GLEIF holds no mapping for IE00B4L5Y983, whose issuer is confirmed from the LEI FIRDS states; it maps IE00B5BMR087 to
iShares VII plc and IE00B3XXRP09 and IE00B3RBWM25 to Vanguard Funds plc, the umbrellas of the funds FIRDS names.
Re-capture rather than edit.

The repository's commit hooks end each file with a newline, which changes nothing the client reads.
