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

Recorded 2026-12-16 UTC, `TableLoss/`: the press release of an Item 2.02 8-K (Exhibit 99.1), cut to one or two tables. `{name}.html` is the part as filed, from `https://www.sec.gov/Archives/edgar/data/{cik}/{accession without dashes}/`, in the per-document section an as-filed page is retained in; `{name}.md` is the text an earlier converter stored for it, which no current code writes.

| Name | Filing | Stored text | SHA-256 (`.html`, `.md`) |
|---|---|---|---|
| `fifth-third` | Fifth Third Bancorp, CIK 35527, 0000035527-25-000102, filed 2025-04-17 | current period lost | `f3c25be6838a1f59683311cafca303b903efaa8c96aa44908278faea4a4ebcb0`, `b36774fc3da1641f008e282302bde7120f5472139559d87ad0ee8fe462958686` |
| `diamondback` | Diamondback Energy, Inc., CIK 1539838, 0001539838-26-000006, filed 2026-02-23 | every value column lost | `0ffbeb181882f6077301fcb8fc63ddc0baf349dbbfc4d162f4eefa795679fd8d`, `6cdd70d63432714d3c921780663cdbc0270b9dc7f2078b08f17a01a3a0008e52` |
| `legence` | Legence Corp., CIK 2052568, 0001193125-26-127539, filed 2026-03-27 | amount columns lost | `57e32adaf6bc5fb97e36a877d8cee44c4181338b21d09e891dab6a5b1b68a8df`, `b5d9b7052e8b450073eed456d457c3e006370854dbc5cb0142f2362d49ae6840` |
| `itt` | ITT Inc., CIK 216228, 0000216228-26-000034, filed 2026-05-06 | current period lost | `5a9c21d361c6af375d34ec4fa0810032d18975fbbf48535c1b2c003ea5d21ed9`, `790035b1cd22ecc2190b05443d4a741896c94e7eaba3318d02aa8ebc5587d7c1` |
| `organogenesis` | Organogenesis Holdings Inc., CIK 1661181, 0000950170-25-105032, filed 2025-08-07 | change column and a heading lost | `341ea4f99b07a1d2dec35755f71ee8924322229e92d7eef64b986ecea3195632`, `84cb39e65d1290f07ceb6a4f2867393d9f786da26b94c1ad4c11058bb53b4ad1` |
| `slr-investment` | SLR Investment Corp., CIK 1418076, 0001171843-25-005052, filed 2025-08-05 | one asset class lost | `373469d205916003ab2e0fd658b05e0fd13fec1f636eb110f8ef6ffb2c65aa0a`, `da59f3e38def53739450b067f0feb19b28da4658ff2102c5398875e1285be3be` |
| `msg-entertainment` | Madison Square Garden Entertainment Corp., CIK 1952073, 0001628280-26-031682, filed 2026-05-07 | change column lost | `3355d027ea8d9a18c2f34968cc491383b98f1c4240af7c172d0aa108e709c666`, `5d132709f64765cf8c043ab16345006e44d94871971244d4a5c88342fef71fe6` |
| `darden` | Darden Restaurants Inc, CIK 940944, 0000940944-25-000067, filed 2025-12-18 | one segment-profit column lost | `cba89046f24f8ff5412d807d8e9a382e296c90cb79871af3605ba0b9d3838bb7`, `415ebeb731d8c637a8d4c476934cfa6a2f9759fa1cf7edde75a817ce83841088` |
| `icf` | ICF International, Inc., CIK 1362004, 0000950170-25-100892, filed 2025-07-31 | only a period heading lost | `46f7e88deedf7341238a4414ef27e216dbe57ac4ccb89731d891abca6651f601`, `546dd8495d4b6b59cdffedc8bf1fd966c7b3f14f7db9e8a6c73e4dafd023b773` |
| `montauk` | Montauk Renewables, Inc., CIK 1826600, 0001193125-26-102342, filed 2026-03-11 | only headings lost | `6518ec392aef3ee39aa61e8424e1d864ccb88ef31903af7058b4eaeed018a5da`, `8a48d270b0bf8ec36c20ac23501c9d9efb6a0e3756acc2914d3344424e57c1db` |
| `coastal-financial` | Coastal Financial Corp, CIK 1437958, 0001437958-25-000006, filed 2025-01-28 | formatting only | `01c3fd08c0f7329ce050cc81f8495d6905fc19409ae48785bb83a0242f43987b`, `16b535e91dd0bd24b2efe9ca19355cc40eb9a45c4d60bbb1f697b8d73fc078a6` |
| `park-ohio` | Park Ohio Holdings Corp, CIK 76282, 0000076282-26-000025, filed 2026-08-05 | formatting only | `845e803c220b3c00a5265250e231d58dc2fde244baeb437aa112e4392bae7e5c`, `2148042f5c68d7e68d20b446ac3566e21eb3ff4bef9a64fdbe83816ea2915e17` |
| `newamsterdam` | NewAmsterdam Pharma Co N.V., CIK 1936258, 0001193125-26-333827, filed 2026-08-05 | formatting only | `405e84e5a35f433d985b7b55d58588f70725e6e8a704c640944dcc0d3eee17f5`, `c6fa0f12506c12cc4e48122f0d38a5c7f41ccc1a98124431e758664bb8a68159` |
| `janux` | Janux Therapeutics, Inc., CIK 1817713, 0001193125-26-337977, filed 2026-08-06 | formatting only | `dd8b31a2d329b2747e35e6766399149c38857c1684e58e67189caba01329388b`, `077822baf267259146fa74518cedd8ec7b82eb7d9dac202f56a0210a3b3a3095` |
| `abbott` | Abbott Laboratories, CIK 1800, 0001628280-25-017924, filed 2025-04-16 | whole | `8e9ddc1c5123d33eaa6055c6853a497b7c9060c1ee60eabc77fb5250486887d9`, `75ebf076df26d767ab0a95683b507a8cd908499418b97f01fe4188ef8f0cc57d` |
| `draftkings` | DraftKings Inc., CIK 1883685, 0001883685-26-000011, filed 2026-02-13 | whole | `de1913003baa5c83f3750b1395ea6eac542d1e662409d64a5e1f06afa1a2949b`, `f4c53c8c0cbe9914ec610dc293b308e0929c69c88b48f80ccd8f44519098141e` |
| `tapestry` | Tapestry, Inc., CIK 1116132, 0001140361-26-019428, filed 2026-05-07 | whole | `7dc6348900a4a9d97ce986b2ac7ec30eebc35641544acb5fc4f592a9c7fd81ee`, `b4f49c6fd13f7aed7c241dac0745dcf6a064f6d758a939222f87ef0a8181e58e` |
| `willis-lease` | Willis Lease Finance Corp, CIK 1018164, 0001018164-25-000130, filed 2025-11-04 | whole | `487e0251a19eeba02b60a060b0545272d968701fa9febe05f6f45c1257c7a3e3`, `aaeba2bb1b64ecd9b9ea0daaff30c0cd65efb6e820ee1d3a90a63be5dbcda18f` |

Recorded 2026-12-16 UTC: the income statement of each 10-K as `RFileStatementParser` reads its R file, whose filing also tags note totals the statement states in parts or not at all.

| File | Filing | SHA-256 |
|---|---|---|
| `reported-income-statement-broadcom-10k-0001730168-25-000121.json` | Broadcom, CIK 1730168, year ended 2025-11-02 | `aa1d814d27b792bdb29009a80ca3ff418b1075cb5aa3a65aec7cec98d833c0e2` |
| `reported-income-statement-zoetis-10k-0001555280-26-000011.json` | Zoetis, CIK 1555280, year ended 2025-12-31 | `1f1a1778455594f17f052e5c430872c1d97452d1e2497241e95f5cbe869724b9` |

Recorded 2026-12-18 UTC from `https://www.sec.gov/Archives/edgar/data/937966/000162828025034992/0001628280-25-034992.txt`: a filing with no inline XBRL whose uuencoded image spells `<IX:`.

| File | Source | SHA-256 |
|---|---|---|
| `submission-asml-6k-0001628280-25-034992-image-spells-ix.txt` | ASML Holding 6-K, CIK 937966, cut to the primary document's title and to the `presentationinvestorrela013.jpg` block's opening line and the three uuencoded lines around `<IX:` | `4de1b8be9dcd84dc9852fa50ad06dcb649bbe8dd1a319b1699a461dbef3e85dd` |

Recorded 2026-12-20 UTC from the retained EDGAR exhibit in 6-K accession `0001104659-26-136192`. The reconstructed document block keeps the original PDF wrapper, uuencode header, first payload line, and line spelling `<IX:`.

| File | Source | SHA-256 |
|---|---|---|
| `submission-knop-6k-0001104659-26-136192-pdf-spells-ix.txt` | KNOT Offshore Partners 6-K exhibit `knop-ex99d1.pdf` | `4078d8467022b359e4078c765f8bc010bc2ebbde5ca59e04f4cf659c7bb8df96` |
| `instance-orix-6k-0001193125-20-034043-issuer-ix.txt` | ORIX 6-K standalone instance, cut to the wrapper, two root namespace declarations and one issuer fact | `20160e15f57282a40f9968c464b7f17a4a7f4661630233a1caaa28473c6d449a` |

Recorded 2026-12-22 UTC from `https://www.sec.gov/Archives/edgar/data/1989788/0001683168-26-009701.txt`: an ordinary inline XBRL filing, whose tagged primary document and schema EDGAR both wraps in `<XBRL>`.

| File | Source | SHA-256 |
|---|---|---|
| `submission-guru-app-factory-10q-0001683168-26-009701-wrapped-inline.txt` | Guru App Factory 10-Q, CIK 1989788, cut to the primary document's root, title and one hidden fact with its context and unit, and to the schema's root | `f8b3b7fd811f335b7a737905b494dc8f0eca5390b415d3c8b1ab93ccf918f1a2` |

Recorded 2026-12-23 UTC from the Company Facts values the importer stored for a company with no fiscal year end on record, whose labels are the ones SEC sends.

| File | Source | SHA-256 |
|---|---|---|
| `companyfacts-american-dg-annual-reports.json` | American DG Energy, CIK 1378706, cut to four concepts of its 10-Ks for 2011 to 2016; those for 2014 (`0001378706-15-000003`) and 2015 (`0001378706-16-000176`) carry fiscal year 2013 | `846918054e0354171de169e1ef80b34564e2e3a4c3bfc17194e94050cc0bd945` |

Recorded 2026-12-23 UTC: shareholder reports that each cover several funds, in `FundReports/`. A `.md` file is the text as it is stored, cut to whole lines around each place where the fund changes, around every line that names a fund outside its own part, and to the numbered notes and items; the lines kept are unchanged and in order. The `.hdr.sgml` beside it holds the series, classes and tickers of the funds in EDGAR's header layout, written from the fund directory; class numbers `C1` and `C2` stand for ones not recorded. `horizon-485bpos.hdr.sgml` is a header as EDGAR serves it.

| File | Source | SHA-256 |
|---|---|---|
| `pzena.md` | Pzena funds, N-CSRS, `0001133228-26-013996` | `3773d5a67e54058b3bd871fe2b6494d9fe7ca68893ed71f5c95080aec7223e56` |
| `voya.md` | Voya ETFs, N-CSRS, `0001999371-26-026875` | `4dd2352739059094c1f91cc7d544089594d8ffb959ca3ba986f4f95fdcb9e649` |
| `cibc-atlas.md` | CIBC Atlas funds, N-CSRS, `0001398344-25-012795` | `734c225338292ea9f6f517ad49fd78e2742d0f0cefed3b74cabf5e1e0ad56d42` |
| `kopernik.md` | Kopernik funds, N-CSR, `0001193125-22-004448` | `959fc4b5c9657b2eef5235215c2ced9fb39458338089ab30d307337403f4ce6b` |
| `natixis.md` | Natixis ETFs, N-CSRS, `0001193125-26-384982` | `8032fa05ce269f6f0e14b0002aea0fda08d010e3df14aedb5095f49907e3f9d7` |
| `horizon-485bpos.hdr.sgml` | Horizon Funds, 485BPOS, `0001398344-25-020219` | `d1040458ca52a2ae590c7084cfdb7f07a5ced86fcff2c18ac578677a8cf2b15c` |

Recorded 2026-12-24 UTC from 4,371 stored inline reports (European annual reports and EDGAR filings), 386 of which hold such a text: each distinct number whose separators do not fit its declared format. `reading` is what the digits mean (`declared`, `decimal`, or `none` for a text with no single reading), `value` the figure at its scale and `declared` what dropping the grouping separator makes of it.

| File | Source | SHA-256 |
|---|---|---|
| `inline-separator-shapes.csv` | The printed text, format, scale and unit of each tagged number; readings checked against the same figure in other filings of the company or on the page around it | `64b5a66ec4b1d165b42f489e672dbd064aa85ae7ab2db37d8439ee11a5fb9242` |

The three USD observations in the transition report filed on 2026-02-26, wrapped in the Company Facts envelope with their reported intervals, values and fiscal stamps intact.

| File | Source | SHA-256 |
|---|---|---|
| `companyfacts-transition-net-income.json` | `https://data.sec.gov/api/xbrl/companyconcept/CIK0000929351/us-gaap/NetIncomeLoss.json`, accession `0000929351-26-000011` | `747ea6138ee34f00a363f5975805bce40fe3e48ee12b6994a1ef3653b8a4172d` |

Recorded 2027-01-01 UTC from facts stored by the Company Facts import, as filed, in the shape of that record, cut to the diluted share count, the diluted earnings per share and the profit lines beside them: filings that tag a count without its scale or a loss per share without its sign.

| File | Source | SHA-256 |
|---|---|---|
| `companyfacts-royal-bank-of-canada-share-figures.json` | Royal Bank of Canada, CIK 1000275, fiscal years 2017 to 2019 | `a965331ce09fd0e40d4c3554d2cacd6309d3adf6adae922cab52b4eab652e661` |
| `companyfacts-tmc-share-figures.json` | TMC the metals company, CIK 1798562, years 2020 to 2025 from its annual reports, and the second quarter of 2022 | `ff623d762ac85e5313dcca71c8dfa36295f9173d0d5b604555ce0b943336e0b4` |
