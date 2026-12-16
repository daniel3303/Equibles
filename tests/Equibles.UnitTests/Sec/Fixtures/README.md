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
| `companyfacts-national-healthcare-general-and-administrative.json` | National HealthCare, CIK 1047335, cut to `GeneralAndAdministrativeExpense` from filings filed in 2024 or later, with no balance-sheet totals | `7f470fe4d4ce067f319569977ce1e801a2502656004a02b0deed900e5f16d945` |

Recorded 2026-12-14 UTC from `https://data.sec.gov/api/xbrl/companyfacts/CIK{cik}.json`, descriptions removed, cut to the consolidated balance-sheet concepts `BalanceSheetEvaluator` reads (`FinancialStatementConcepts` balance-sheet lines and `BalanceSheetDebtConcepts.Debt`) and to instants between the dates shown, every filing's value kept so each competing candidate stays: balance sheets that state a figure their own filings prove impossible, and one that only looks so.

| File | Source | SHA-256 |
|---|---|---|
| `companyfacts-plx-pharma-balance-sheet.json` | PLx Pharma, CIK 1497504, 2021-06-30 to 2022-09-30 | `56b622dd80c96e6a678a8471a9fe36f006650d9e86678eed51437a4cc80fa972` |
| `companyfacts-solitron-balance-sheet.json` | Solitron Devices, CIK 91668, 2025-02-28 to 2026-08-31 | `600b3d4e25a6f34cad85b6639e285313039d048bbd717c616d9b8c635b0fc9b0` |
| `companyfacts-origin-investment-balance-sheet.json` | Origin Investment Corp I, CIK 2044523, 2024-09-30 to 2026-09-30 | `a0cd5f238694f8847f76d150f79c0135f1598da6a3f3fd7f63c99207674212ec` |
| `companyfacts-sbig-balance-sheet.json` | SBIG Holdings, CIK 1801602, 2025-06-30 to 2026-09-30 | `19669cda11d149f04aaee003b743b851ce7e0b4cae342263dc425d9c048669f8` |
| `companyfacts-suic-worldwide-balance-sheet.json` | SUIC Worldwide Holdings, CIK 1394108, 2024-12-31 to 2026-09-30 | `0fa7d8de46e4aec38c14ec02750b110ddd17bc6062ed0c3047c22321471508d8` |
| `companyfacts-tactical-resources-balance-sheet.json` | Tactical Resources, CIK 2041208, 2024-07-31 to 2026-07-31 | `dabede0cb411163b99b2ae8819e4278f492bde4febf3da5588bb40e40c935df3` |
| `companyfacts-pointer-telocation-balance-sheet.json` | Pointer Telocation, CIK 920532, 2017-06-30 to 2018-12-31 | `f23ab4cb6653a80a83f619cfb877b58e18e77b4aa34a9017d96eec48bfd002ef` |
| `companyfacts-hill-rom-balance-sheet.json` | Hill-Rom Holdings, CIK 47518, 2020-06-30 to 2021-09-30 | `d7781a97cfa63792d5a91741c3716900b653b4167c35474c1947350c9e5e785f` |
| `companyfacts-artelo-balance-sheet.json` | Artelo Biosciences, CIK 1621221, 2025-06-30 to 2026-09-30 | `f1afe6eda85b055a7301c6b3170b5cb642d74677f05d8ffcb9ed9de3df4daa9e` |
| `companyfacts-u-haul-balance-sheet.json` | U-Haul Holding, CIK 4457, 2025-09-30 to 2026-09-30 | `c6a11d4f639c689d6d8edf681a724e7b2f1744072140dfe45908c9b9dbf0709a` |
| `companyfacts-universe-pharmaceuticals-balance-sheet.json` | Universe Pharmaceuticals, CIK 1809616, 2022-09-30 to 2025-09-30 | `a050e1368b9c5134e13b9d382df5368ec88436693ae07ff8829c0082edce2e28` |
| `companyfacts-oxford-resource-partners-balance-sheet.json` | Westmoreland Resource Partners (formerly Oxford Resource Partners), CIK 1412347, 2017-12-31 to 2018-12-31: a true thousand-fold move in current long-term debt | `2372b51e4c6d57b8f44d7a4c7ce5fb7ffdda8a07dde51eb10b9ee2d2d8ebb33e` |

Recorded 2026-12-15 UTC from SEC's bulk file of the same record, `https://www.sec.gov/Archives/edgar/daily-index/xbrl/companyfacts.zip`, with the same cut.

| File | Source | SHA-256 |
|---|---|---|
| `companyfacts-aios-tech-balance-sheet.json` | AIOS Tech, CIK 1603993, 2024-12-31 to 2025-12-31: the annual report that states the 6-K below's opening totals alike | `cc37a796fe0a64475fd6a52460f47f67449f01e95089001dc9f8ae271f210a53` |
| `companyfacts-microelectronics-technology-balance-sheet.json` | Microelectronics Technology, CIK 1329136, 2011-03-31 to 2011-09-30: correct current liabilities beside an equity several filings mistag | `430bf30b49f40151baa882e70435111e7da6322d5932edbd4fce5d7d91c89cb8` |
| `companyfacts-america-great-health-balance-sheet.json` | America Great Health, CIK 1098009, 2012-06-30 to 2012-12-31: correct current liabilities beside a mistagged equity | `4560732ec010b1a047a3d2f5b8b3e3b74da50d04915d141b9d28f3617ca2f913` |
| `companyfacts-icon-vapor-balance-sheet.json` | Icon Vapor, CIK 1563915, 2013-12-31 to 2015-03-31, cut further to the totals and `Goodwill` | `c6678fa4cb921b41d084bf5a66f6205ec92d38af6043bd8ba2daf3d86861f8b5` |
| `companyfacts-protalex-balance-sheet.json` | Protalex, CIK 1099215, 2017-05-31 to 2018-08-31, cut further to the totals and `LinesOfCreditCurrent` | `2a8752bc653e7960c64f69140cb972a9e110629c83c99c19d338024fa8856cae` |

Recorded 2026-12-14 UTC from the filing's inline XBRL documents under `https://www.sec.gov/Archives/edgar/data/{cik}/{accession}/`, filings Company Facts does not carry: every consolidated instant of a balance-sheet concept `BalanceSheetEvaluator` reads, nil facts left out, as `{cik, accession, form, filed, facts: [{taxonomy, tag, unit, date, value}]}`.

| File | Source | SHA-256 |
|---|---|---|
| `filing-xbrl-trx-gold-40f-0001171843-26-007750.json` | TRX Gold, CIK 1173643, 40-F filed 2026-11-30 | `af8adb6f97c9374aa7181276a565da7f52fa3bf37e9482000394fa0e28a0a5a4` |
| `filing-xbrl-trx-gold-6k-0001171843-26-004688.json` | TRX Gold, CIK 1173643, 6-K filed 2026-07-15 | `c5cadcd4bcb348680c176e4d90c697307a534da3aa7251a9f7f0f22523d711ee` |
| `filing-xbrl-aios-tech-6k-0001213900-26-101658.json` | AIOS Tech, CIK 1603993, 6-K filed 2026-09-21, the main document and its exhibits together | `db32892f6467fb3a445fc8d64413bee9d14ae6dfbfc9186fd71c33f099878372` |
| `filing-xbrl-universe-pharmaceuticals-6k-0001213900-26-082789.json` | Universe Pharmaceuticals, CIK 1809616, 6-K filed 2026-07-29 | `252c31eff916688bff113fb455b76039f41fa76cb6d8d44948c07666d07a06c0` |

Recorded 2026-12-16 UTC: the income statement of each 10-K as `RFileStatementParser` reads its R file, whose filing also tags note totals the statement states in parts or not at all.

| File | Filing | SHA-256 |
|---|---|---|
| `reported-income-statement-broadcom-10k-0001730168-25-000121.json` | Broadcom, CIK 1730168, year ended 2025-11-02 | `aa1d814d27b792bdb29009a80ca3ff418b1075cb5aa3a65aec7cec98d833c0e2` |
| `reported-income-statement-zoetis-10k-0001555280-26-000011.json` | Zoetis, CIK 1555280, year ended 2025-12-31 | `1f1a1778455594f17f052e5c430872c1d97452d1e2497241e95f5cbe869724b9` |
