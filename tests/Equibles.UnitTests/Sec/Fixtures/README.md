# SEC fixtures

Recorded 2026-11-29 UTC from EDGAR: each filing's index page, `https://www.sec.gov/Archives/edgar/data/{cik}/{accession without dashes}/{accession}-index.htm`, as `SecEdgarClient.GetFilingIndexPage` requests it.

| File | Filing | SHA-256 |
|---|---|---|
| `edgar-index-miller-industries-10k-0001104659-26-023486.htm` | Miller Industries 10-K, CIK 924822 | `fbeb0be236bf1a85ff7e644cd8a3b752296ee3bbdc1cc98931cd622fdba6044c` |
| `edgar-index-sk-telecom-20f-0001193125-26-188763.htm` | SK Telecom 20-F, CIK 1015650 | `dbf9f63db12cfd44deba6c0565ed3f338b56648ba43adc78b31322e6f520d916` |

Recorded 2026-12-07 UTC: a company in its first year of reporting (BitGo Holdings, CIK 1740604), whose EDGAR record states a January year end while its reports close December 31.

| File | Source | SHA-256 |
|---|---|---|
| `submissions-bitgo-periodic-reports.json` | `https://data.sec.gov/submissions/CIK{cik}.json`, cut to the stated fiscal year end and the 10-K and 10-Q rows | `484697d93f602a2d509503e393ecaec7c63be152984505dbe2d3acdb516567b4` |
| `companyfacts-bitgo-first-year-quarters.json` | `https://data.sec.gov/api/xbrl/companyfacts/CIK{cik}.json`, cut to 17 `us-gaap` concepts, descriptions removed | `8a2348969f223164a0142ba48664d32cfec925d9c28cd986b9dbe6eb464ee662` |
| `reported-income-statement-bitgo-10q-0001740604-26-000069.json` | The income statement of the 10-Q for the quarter ended 2026-09-30 as `RFileStatementParser` reads its R file, cut after the first share-class block | `5c77c5f83e9851aa0219315eb1ded6ff0798435b7ef0be1a1dccb363621fc578` |

Recorded 2026-12-13 UTC from `https://data.sec.gov/api/xbrl/companyfacts/CIK{cik}.json`, descriptions removed, with each filing's `Liabilities` and `Assets` rows kept beside the cut concepts unless noted: filings that state a figure a thousand- or million-fold off the others.

| File | Source | SHA-256 |
|---|---|---|
| `companyfacts-solitron-long-term-debt.json` | Solitron Devices, CIK 91668, cut to `LongTermDebt` and `LongTermDebtNoncurrent` | `53a5be2393ffacef3ff56e86aae915cebc169083339aa650688843dd33833ca2` |
| `companyfacts-xcel-brands-net-income.json` | Xcel Brands, CIK 1083220, cut to `NetIncomeLoss` and `ProfitLoss` from filings filed in 2025 or later | `0949e1d8aeb5189a69c341c3d9d76e2ffee97c65718179f8e3b08cdcbd34654e` |
| `companyfacts-national-healthcare-general-and-administrative.json` | National HealthCare, CIK 1047335, cut to `GeneralAndAdministrativeExpense` from filings filed in 2024 or later, with no balance-sheet totals | `7f470fe4d4ce067f319569977ce1e801a2502656004a02b0deed900e5f16d945` |
