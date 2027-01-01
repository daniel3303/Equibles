# European filing index captures

## B2 Impact 2025 stylesheet-positioned borrowing paragraphs

- `b2-impact-2025-styled-borrowings.xhtml.gz` contains complete page elements `pf8d` and `pf99` (printed pages 141 and 153) and all six stylesheets from the retained [2025 annual report](https://api3.oslo.oslobors.no/v1/newsreader/attachment?messageId=672002&attachmentId=324636), read on 2026-10-06.
- Embedded font/image payloads and the other pages were omitted; the selected pages keep their text and coordinates, with minimal XHTML wrappers and XML serialization of equivalent namespace and empty-element syntax.
- Original: 15,331,068 bytes, SHA-256 `0c47d8dc2742ad5a5da6144e36e51a3aa821760fef6d20e345a6cbc30573c3ba`.
- Uncompressed fixture: 409,865 bytes, SHA-256 `229d920016607503a1698ae6ae4db10f8b3b145a29bfb373b055018a8ac96a6a`.
- Notes 24 and 31 exercise adjacent prose lines, inline XBRL, kerning spans, stylesheet XML entities and an unchanged positioned table container.
- The source names B2Kapital Holding S.à r.l. as borrower and B2 Impact ASA as guarantor; joining their original paragraph does not change those roles.

## Index captures

- `maurel-prom-2024-per-share-excerpt.json` retains the source document metadata and six unchanged facts of the xBRL-JSON copy of Maurel & Prom's FY2024 report (`969500ZTYI9C1C594X25-20241231-FR`, SHA-256 `3bf2fe7dbadce9c31d5c450588b4cf4897e4d120fbd403d1ecb77e501a193628`), captured on 2026-12-24: the owners' profit and the basic and diluted EPS of both years; all other facts are omitted.
- `ctt-2022-json-excerpt.json` retains the source document metadata and unchanged facts `f-3`/`f-4` from `https://filings.xbrl.org/529900G4A1IKOKC22K56/2022-12-31/ESEF/PT/0/002367-2022-12-31.json`, captured on 2026-09-21; all other facts are omitted. The xBRL-JSON midnight instants correspond to the preceding calendar day, and `decimals` is precision, not a scaling factor.
- `legrand-2025-json-excerpt.json` retains the source document metadata and four unchanged facts from `https://filings.xbrl.org/969500XXRPGD7HCAFA90/2025-12-31/ESEF/FR/0/Legrand-2025-12-31-1-FR.json`, captured on 2026-11-29: both consolidated `Legrand:AcquisitionActifsImmobilises` years, the 2025 `ifrs-full:CashFlowsFromUsedInInvestingActivities` fact and one dimensional filer fact; all other facts are omitted.
- `arkema-2020-json-excerpt.json` retains the source document metadata and unchanged first fact `fact_16961` from `https://filings.xbrl.org/9695000EHMS84KKP2785/2020-12-31/ESEF/FR/0/arkema-2021-12-31AR.json`, captured on 2026-09-22; all other facts are omitted. The report declares the published 2021-02-03 candidate-recommendation document type.

- Captured on 2026-09-17 with plain GETs (`Accept: application/vnd.api+json`, no cookies, no key) from `https://filings.xbrl.org/api/filings`, the JSON:API index the host publishes over the whole European corpus.
- `filings-fr-page.json` is the unchanged reply of `?include=entity&filter[country]=FR&page[size]=3&page[number]=1`. It states `meta.count` 1179 for France and carries three filings with their `included` entity resources; the filer's LEI is the entity's `identifier`, never a fragment of the composite `fxo_id`.
- `filings-ua-page.json` is the same call for Ukraine (`meta.count` 9782). Those rows are `UAIFRS`, not ESEF, and their entity identifiers are bare EDRPOU registry numbers rather than LEIs, so they are what the regime and identifier gates exist to refuse.
- The index states no regime FIELD. The regime is the third-from-last hyphen-separated part of `fxo_id` (`{identifier}-{period}-{regime}-{country}-{index}`) and of the stored path beside it, which is why it is read from the end of the key: a Ukrainian identifier itself contains a hyphen.
- The whole corpus was 25,912 filings that day. Germany and Ireland return `meta.count` 0 under every spelling, so neither Xetra nor Euronext Dublin is covered by this source.
- `filings-one-issuer.json` is the unchanged reply of `?include=entity&filter[entity.identifier]=529900S21EQ1BO4ESM68&page[size]=20`, TotalEnergies. It states 8 filings: the same annual report filed in BOTH France and Great Britain for each of 2022, 2023, 2024 and 2025, every one with `error_count` 0. For the 2024 period the British filing was added first (11:53) and the French one later (12:06), so a rule that only took the earliest addition would pick the wrong country for a Paris-listed issuer.
- `filings-two-issuers.json` is the one file here that is DERIVED rather than captured. It is TotalEnergies' own two 2025 rows from the capture above, mirrored onto a second real LEI (Izostal's, `259400NFU8A8SBP6VC21`) with the identifier substituted through the addresses, the key and a second `included` entity resource. The corpus is a single index over every issuer, and no single-issuer call can show a pass reaching two of them, which is what the budget, the failure isolation and the paging need.
- `izs-2022-excerpt.xhtml` is cut from a real report, Izostal S.A.'s 2022 consolidated statements at `https://filings.xbrl.org/259400NFU8A8SBP6VC21/2022-12-31/ESEF/PL/0/izs_2022-12-31_pl/reports/izs_2022-12-31_pl.xhtml`, captured the same day. Its `<html>` tag with the report's own namespaces, its `ix:header`, one `@font-face` rule, one `<img>` and the consolidated balance-sheet table are all verbatim; only the two encoded payloads are cut short, to 2,048 and 512 characters, because the whole file is 10.4 MB of which the font alone is 7.5 MB. The quoted `"data: 31.12.2022"` in the sentence before the image is added, and is the prose an encoded-payload rule must not mistake for one.

## Nostrum 2025 empty title

`nostrum-2025-empty-title.xhtml` retains the namespace declarations, XBRL header and first three numeric facts from the [2025 Nostrum report](https://filings.xbrl.org/2138007VWEP4MM3J8B29/2025-12-31/ESEF/GB/0/2138007VWEP4MM3J8B29-2025-12-31/reports/2138007VWEP4MM3J8B29-2025-12-31.xhtml). Layout, styles, images and all other facts were omitted. The original self-closing title is retained: HTML parsing without XHTML normalization treats the following report as title text and yields zero facts. Values, contexts, units and identifiers are unchanged.

## Ennogie interim annual-comparative regression

- `ennogie-2026-interim-excerpt.xhtml` retains four numeric facts, their unchanged contexts/units, namespace declarations and three reporting metadata facts from the [June 2026 report](https://filings.xbrl.org/549300JUGBT2EH17X827/2026-06-30/ESEF/DK/0/Ennogie_Solar_Group-2026-06-30-1-en/reports/Ennogie%20Solar%20Group-2026-06-30-1-en.xhtml), downloaded 2026-09-27.
- The report states `Interim report (6 months)`; its January–June duration and June instant coexist with a January–December comparative and December instant.
- Layout, all other facts and encoded media are omitted; the XHTML body/header wrappers and title are minimal replacements.
- Original SHA-256: `a02907d00f4caba1e5051a5f06761fa13f0d304ec4905d27db9d0cb38218c3b4` (15,682,921 bytes).
- Excerpt SHA-256: `443be29cd58b1c7b2c45656283e1201a783e088d23f1e06cf9efe9f8b63c58e8` (3,524 bytes).
- Importer orchestration tests adapt the existing Izostal rendering cassette to each index identity and period and add one explicit annual flow; the source cassette itself is unchanged.

- `ennogie-2025-annual-excerpt.xhtml` retains two unchanged numeric facts, their contexts/units and namespace declarations from the [2025 annual report](https://filings.xbrl.org/549300JUGBT2EH17X827/2025-12-31/ESEF/DK/0/EnnogieSolarGroup-2025-12-31-en/reports/EnnogieSolarGroup-2025-12-31-en.xhtml), downloaded 2026-09-27; layout and all other facts are omitted, with minimal XHTML wrappers.
- Annual original SHA-256: `2b2802e87aa09436ce8a8a897385a930ce9dee5293c6adc2461c229ba48f6cf9` (37,153,490 bytes); excerpt SHA-256: `7f1a66cceb6af903701187baabcbe58608de09e0b83f47164a24db71ca86dd08` (1,880 bytes).

## Teixeira Duarte retrieval-size regressions

- `teixeira-duarte-2024-envelope.xhtml.gz` is the complete retained XHTML extraction envelope from the official [2024 report](https://www.cmvm.pt/PInstitucional/EsefViewer?Input=2D87F631793517C327F1B0A7CBC8322C2CCB3E58A5EFC1C4CC4701D58B0E3064), captured before this fix.
- The existing capture removed embedded binary assets; no text, nodes, attributes, or whitespace were changed for the fixture.
- Gzip SHA-256: `719b5e7c2ada03dd7e497244887aa0cd4841d88a105a68ad540c0d68a2505c0b`.
- The 28,900,183-character envelope exceeds the 16 Mi-character retrieval ceiling because of repeated layout declarations. Conservative style compaction brings it below the ceiling without changing its normalized report text.
- Full original normalization and recovered normalization both produce 1,134,006 UTF-8 bytes, SHA-256 `6f653a4287fa07d953873bc045eb337e426c7a382e5d73bff6eef8443d77a3d9`.
- `teixeira-duarte-2025-envelope.xhtml.gz` is the complete retained extraction envelope from the official [2025 report](https://www.cmvm.pt/PInstitucional/EsefViewer?Input=24CA145C2C924C1A5E8329A11A98F54663B3C16899747C02B3AA47E49B34E4B8); the fixture is unchanged, with the same existing binary-asset compaction as the 2024 envelope.
- Its gzip SHA-256 is `3e6f41bdd07a21cf8bda720f6d2c643fca15b1bd8544df70fafc130771c97d5f`; the 33,501,816-character envelope also needs unused margin, padding, border and vertical-alignment declarations removed to fit.
- Full 2025 normalization produces 1,278,650 UTF-8 bytes, SHA-256 `2f5a2f4d5eab330fd42b038982f2a9ed0d4d2cde891a4166d709801a4df418d4`; recovered normalization must match exactly.

## JD Sports 2026 numeric color functions

- `jd-sports-2026-envelope.xhtml.gz` is the complete retained XHTML extraction envelope from the [official FCA report package](https://data.fca.org.uk/artefacts/NSM/DirectUpload/NI-000145262/NI-000145262_213800HROV6Y9MUU8375-2026-01-31.zip).
- The retained envelope already omits embedded binary assets; the fixture changes no bytes, text, nodes, attributes or whitespace.
- Gzip SHA-256: `3f8eacf563a80d735f419540f725a19f9e753775340edf5c5ee22383ae7d3c81`.
- Repeated unused layout declarations share attributes with flat numeric `rgba(...)` functions; preserving those entire attributes leaves 20,768,126 characters above the retrieval limit.
- Full original normalization produces 929,052 UTF-8 bytes, SHA-256 `2e9284d51b74fa650113d1a5ba215d8e2c0fc3ce9fd624d59484d31a21c6fe9d`; recovered normalization must match exactly.

## BFF 2025 retrieval metadata

- `bff-2025-envelope.xhtml.gz` is the complete retained XHTML envelope from the [official 1INFO report package](https://www.1info.it/PORTALE1INFO/Pdf/Pdf?pdf=167713_oneinfo.zip&data=2025&filetype=documenti&titolo=&download=1); no fixture bytes were changed.
- Its gzip SHA-256 is `76611d4b227a25cd6fd3a5329903d03fcb52bcbdc8e24161670a47a1f96149fa`; the 34,672,821-character envelope retains the capture's existing binary-asset removal.
- Repeated span/div layout classes and span ids dominate its size. Removing class metadata changes Markdown paragraph boundaries, so the compact retrieval copy preserves a neutral nonempty class.
- Full original normalization produces 2,046,744 UTF-8 bytes, SHA-256 `382ad316aae77a4852b2b76f82275ac69d2fdcc42e1cf66453799591a2d44b17`; recovered text must match exactly, including whitespace.

## DFDS interim report with trailing twelve-month figures

- `dfds-2026-interim-excerpt.xhtml` retains three numeric facts, three reporting metadata facts, and their unchanged contexts, units, and namespace bindings from the [June 2026 interim report](https://filings.xbrl.org/549300JZVW1Y1UZ5UK38/2026-06-30/ESEF/DK/0/DFDS-2026-06-30-1-en/reports/DFDS-2026-06-30-1-en.xhtml), captured from the retained original on 2026-10-05.
- The report declares January–June 2026 while reporting trailing twelve-month IFRS figures through June; those figures cannot override the declared reporting period.
- Layout, media and other facts are omitted; body/header wrappers and the title are minimal replacements.
- Original retained source: 6249827 bytes, SHA-256 `8e69e741597b9d52e219ec142158fc6e0ea1fd46bc05c0d340c6bc3dd6ac34fe`.
- Excerpt: 3112 bytes, SHA-256 `3709fc83288d8d271848b7890acfefc18e3f45aa8f8101541af36f265cb7613c`.

## Better Collective JSON borrowing disclosures

- `better-collective-2025-json-notes-excerpt.json` retains the complete unchanged `documentInfo` and five fact objects from the [2025 report](https://filings.xbrl.org/2549001EPXH6NK7I2R78/2025-12-31/ESEF/DK/0/bettercollective-2025-12-31-en.json), read from the retained original on 2026-10-05.
- Fact `f1__s9__7__242-1` is the complete borrowing disclosure; four numeric facts retain current-period issuer and annual evidence. Other facts were omitted and JSON formatting was expanded; fact values and dimensions were not edited.
- Original decompressed JSON: 5,903,989 bytes, SHA-256 `9baaf1134344c2ee7eda38c77e790857001b49b994c8068e20fd0919b79662a0`.
- Excerpt: 50,622 bytes, SHA-256 `cfb639531bbc0c9aae2961430ca603860c8bca35256b5d6e33f300049ce59d16`.
- Tagged narratives provide excerpts, not the complete visual report; numeric context dates select eligible notes and never supply invented wording in the text.

## Syncona 2026 root-level note heading

- `syncona-2026-payables-note.html.gz` is the unchanged value of `TagsThatMustBeAppliedIfCorrespondingInformationIsPresentInAReport_Label_0047` from the retained [2026 Syncona Limited xBRL-JSON report](https://filings.xbrl.org/213800X8MBI5VQITLW60/2026-03-31/ESEF/GB/0/213800X8MBI5VQITLW60-2026-03-31-T01.json) (LEI `213800X8MBI5VQITLW60`), read on 2026-10-06.
- The fragment retains the uppercase root span and complete accrued-expenses/payables table; no markup or whitespace was edited.
- Fragment SHA-256: `f2b59ecd48fec0bc21f003bd75c6139165c20cbae52b5303d5dd54f5fad2043f` (3533 bytes).
- A root heading must never replace the document body and discard its table.
- Original decompressed JSON SHA-256: `289feea2ac743aea37d0a34d629478f3cbe37786037a09a197a857eb1b513323` (1338544 bytes).
- The fixture is gzip-compressed without changing the captured whitespace; gzip SHA-256: `e803fdb6d57672ca58136d7d75dd866e0d025df7f5f524e78714faf735846400`.

## Hostelworld 2025 positioned borrowing paragraph

- `hostelworld-2025-borrowings-page.xhtml.gz` contains the complete unchanged `DTRTextContainer` element for printed page 203 from the retained [2025 annual report](https://data.fca.org.uk/artefacts/NSM/DirectUpload/NI-000142085/NI-000142085_213800OC94PF2D675H41-2025-12-31.zip), read on 2026-10-06.
- The fixture omits the surrounding report; the selected element, coordinates, inline XBRL wrappers, tables and whitespace are unchanged.
- Retained extraction envelope: 3,232,369 UTF-8 bytes, SHA-256 `48f04fb34620d028e426bf9833879c607e34533e39f0a6942144c740a6a3dae8`.
- Uncompressed page: 21,443 bytes, SHA-256 `af4f7e71dfc033aee4dce0cdd925c8dfc65cfb4bbf03504c819f4ce3bf95fda1`.
- Its borrowing paragraph occupies four same-column lines at bottom coordinates 166, 148, 129 and 111 pixels; a separate table precedes it.
- The test exercises complete normalization and conversion, preserving that table while removing artificial paragraph breaks inside the loan disclosure.

## Awilco 2025 mixed-font table cells

- `awilco-2025-guarantees-page.xhtml.gz` retains complete printed page 59 (`pf3b`), its ancestor attributes and all retained stylesheets from the [official 2025 annual report](https://api3.oslo.oslobors.no/v1/newsreader/attachment?messageId=670628&attachmentId=323333).
- The retained XHTML envelope removes embedded binary assets; the fixture omits other pages and reporting contexts, without editing page text, geometry or styles.
- Original: 21,795,024 bytes, SHA-256 `368d60863a7d5d5b689307514d794f2dc2654d83cd683e723047fded7d1255c6`.
- Derived envelope: 1,400,372 bytes, SHA-256 `42ee7ec800f8e61fc8d9c5e80f7833e04ce52f4878bcf0956afc0b9bf537555e`.
- Uncompressed fixture: 166,322 bytes, SHA-256 `3af8d215634d2504b8042b379b220b06be65729ea1fd2893ace8439dda87ebea`.
- Four numeric cells use a different inline font and line height. They remain separate, bounded obstacles while the three-line lessees paragraph retains both named subsidiaries.

## Glaston 2025 liquidity disclosure continuation

- `glaston-2025-liquidity-continuation.xhtml.gz` retains the complete `f0__s7__6__114` narrative and both referenced continuations from the [2025 annual report](https://www.oam.fi/cns-web/oam/viewAttachment.action?messageAttachmentId=340873), read on 2026-10-06.
- The three complete stylesheets follow the retained extraction envelope, with embedded binary payloads removed; other report content and media are omitted. XML serialization preserves equivalent namespace and empty-element syntax.
- Original: 36,428,122 bytes, SHA-256 `3389c81ae6d0cadbd557ca3958c99014fba8827a7958a9018d3769d6ab8935be`.
- Uncompressed fixture: 1673240 bytes, SHA-256 `77ab8283722c187202f68144ee50cef099fe09a5d474a77408258b41aa88c4d2`.
- The issuer sentence ends in `con-`; the next linked fragment continues it with `sists` and the facility amounts. The following complete paragraph and financial tables remain separate.

## Ferragamo 2025 embedded viewer data

- `ferragamo-2025-viewer-envelope.xhtml.gz` contains the complete retained retrieval envelope rebuilt from the [official 2025 annual report](https://www.emarketstorage.it/sites/default/files/xbrl/2026-03/20260331_180856.zip), read on 2026-10-06.
- Embedded images and font payloads were removed by the existing capture envelope writer; every report page, Inline XBRL fact and viewer script remains unchanged.
- Original XHTML: 128,271,043 bytes, SHA-256 `28bb8836aae316f2caab8faa9d098303a4f60cfea7de728793a29632e8e85312`.
- Uncompressed fixture: 21,005,544 bytes, SHA-256 `2bb4af182eeda8fe3a780df4c7904c921cc1beee885813005b7002414f6cdf20`.
- The `application/x.ixbrl-viewer+json` script contains 9,215,347 characters of viewer data, pushing the report above the unchanged 16 Mi-character conversion limit.
- Tests compare every parsed Inline XBRL fact before and after retrieval compaction and verify the complete report body remains readable.

## Schneider Electric FY2025 calculation linkbase

- `schneider-2025-calculation/` holds the unchanged `969500A1YF1XUYYXS284-2025-12-31_cal.xml` and `969500A1YF1XUYYXS284-2025-12-31.xsd` of Schneider Electric's FY2025 ESEF package (`969500A1YF1XUYYXS284-2025-12-31-fr`, filings.xbrl.org), at their package paths. The linkbase states its summation-item arcs with the Calculations 1.1 arcrole and mixes filer and IFRS concepts, so it exercises the calculation read of the package taxonomy parser.

## Per-share figures in another currency than the report's money

Excerpts of reports from the stored copies, read on 2026-12-27. Each keeps, as filed, the printed lines around its
per-share figures and one or two of its profit figures, with the contexts and units they reference; the continuation
elements around them and everything else are left out. SHA-256 is of the stored gzip copy.

| Fixture | Report | Stored SHA-256 | What it states |
|---|---|---|---|
| `ence-2023-per-share-excerpt.xhtml` | [Ence FY2023](https://filings.xbrl.org/95980020140005309084/2023-12-31/ESEF/ES/0/95980020140005309084-2023-12-31-es/reports/95980020140005309084-2023-12-31-es.xhtml) | `409757c2f1565e6bbb8c7cad9ae69af47a4e9a9eb08ec189eb2b568a9d8a9428` | Two dividends of one year, both printed in euros: 0,274 tagged in euros and 0,29 in dirhams |
| `schouw-2024-q3-per-share-excerpt.xhtml` | [Schouw & Co. third quarter of 2024](https://filings.xbrl.org/213800V2R9WMMZASKK57/2024-09-30/ESEF/DK/0/SCHOUW-2024-09-30-en/reports/SCHOUW-2024-09-30-en.xhtml) | `002981da14f546da15ee477e9e95cd7dcfabcbc4285bb7d8f42bb75abfdd7e26` | "Earnings per share (DKK)", tagged in kroner beside money tagged in euros |
| `atalaya-2024-per-share-excerpt.xhtml` | [Atalaya Mining FY2024](https://data.fca.org.uk/artefacts/NSM/Portal/NI-000118683/NI-000118683_549300QNQPXVRXGXOX56-2024-12-31.zip) | `c0313843eefadd15acf941ed707a9f3e09b2289008f141ccb3401f97c2d511fa` | Dividends of US$0.04 and US$0.03 in a report in euros |
| `heijmans-2025-per-share-excerpt.xhtml` | Heijmans FY2025, from the AFM register | `cfbc5d0a12480b5d7d0c2e049f97baadd69ec7722bdee756feddaff25ed41df0` | A dividend of € 2,37 tagged in dirhams with a scale of 6 |

## Per-share figures filed a hundred to a hundred thousand times too large

Excerpts of annual reports read from the filings.xbrl.org index on 2026-12-24. Each keeps, unchanged, the first tagged
copy of its consolidated per-share figures, profit to owners and weighted-average shares, with the contexts and units
they reference and the namespace declarations those need; everything else is left out.

| Fixture | Report | Original SHA-256 | What it states |
|---|---|---|---|
| `luve-2025-per-share-excerpt.xhtml` | [LU-VE FY2025](https://filings.xbrl.org/815600E90F75EE920594/2025-12-31/ESEF/IT/0/815600E90F75EE920594-2025-12-31-1-it/reports/815600E90F75EE920594-2025-12-31-1-it.html) | `3f811271ed42412cb6b593ad443a3ac26e40616f57a1d171eabe9714c63f3ffd` | EPS of 1,72 and 1,55 with a scale of 3 |
| `martela-2020-per-share-excerpt.xhtml` | [Martela FY2020](https://filings.xbrl.org/743700M4EIEVD61PNN55/2020-12-31/ESEF/FI/0/743700M4EIEVD61PNN55-2020-12-31_en/reports/743700M4EIEVD61PNN55-2020-12-31_en.html) | `a673fbf20f57ed51c5f23cd204efbef72e89dcba6bbc67c239f6d83cc6d443fd` | A loss per share of 1,16 as dot-decimal beside a loss of 4,806 thousand |
| `bioarctic-2024-per-share-excerpt.xhtml` | [BioArctic FY2024](https://filings.xbrl.org/549300Y0OI2WVUNHLC33/2024-12-31/ESEF/SE/0/bioa-2024-12-31-0-sv/reports/bioa-2024-12-31-0-sv.xhtml) | `73daa56bde860fb9db2895071250a01bfcf312363e7935521d7f88d422999045` | Both faults: 2,60 as dot-decimal with a scale of 3 |
| `revenio-2022-en-per-share-excerpt.xhtml` | [Revenio FY2022, English](https://filings.xbrl.org/743700I27E0FWSXLKK04/2022-12-31/ESEF/FI/0/reveniogroup-2022-12-31-en/reports/reveniogroup-2022-12-31-en.xhtml) | `fb30d9c4bcec6630ddda4514b773732fe66c6ee75b8c067044c0738fd976c4ea` | 0,818 as dot-decimal beside 0.652 |
| `revenio-2022-fi-per-share-excerpt.xhtml` | [Revenio FY2022, Finnish](https://filings.xbrl.org/743700I27E0FWSXLKK04/2022-12-31/ESEF/FI/1/reveniogroup-2022-12-31-fi/reports/reveniogroup-2022-12-31-fi.xhtml) | `d5a8fdf839744d04a46b7879b235bbdb63612b491a351cea19c5e421a1877c5f` | The same report with 0,818 as comma-decimal |
| `gvs-2021-per-share-excerpt.xhtml` | GVS FY2021, edition `81560013EACB40B52D17-20211231-IT` of the same index, from the stored copy | `e780a1d442723adb8a99214d38fcf33e388ffbf42fda792facf17fb8c94f99e6` | A right EPS printed in thousands: 0,00039 and 0,00057 with a scale of 3 and two stated decimals |
| `hydratec-2025-per-share-excerpt.xhtml` | [Hydratec FY2025](https://filings.xbrl.org/724500V8D4IPLZ5TWT46/2025-12-31/ESEF/NL/0/724500V8D4IPLZ5TWT46-2025-12-31-1-nl/reports/724500V8D4IPLZ5TWT46-2025-12-31-1-nl.xhtml) | `6c4f23113184050cc8fbdb5ced3b8f5a37620454571b3e707c1ae4c8e9675100` | A right EPS beside a share count printed in full with a scale of 3 |

## Per-share figures printed in pence or cents

Excerpts of annual reports downloaded on 2026-12-24 (UTC). Each is one unbroken piece of the income statement's markup,
from a few printed lines above the first tagged earnings per share to the last one, with the contexts and units it
references. The page layout is what they are here for, so nothing inside that piece is changed; tags opened before or
closed after it stand around it without their attributes. SHA-256 is of the report as downloaded, for Rainbow of the page inside the downloaded zip.

| Fixture | Report | Original SHA-256 | What it states |
|---|---|---|---|
| `lsl-2024-per-share-excerpt.xhtml` | [LSL Property Services FY2024](https://filings.xbrl.org/213800T4VM5VR3C7S706/2024-12-31/ESEF/GB/0/213800T4VM5VR3C7S706-2024-12-31/reports/213800T4VM5VR3C7S706-2024-12-31.xhtml) | `281c44223ead1224e8261bec9fea71624b9ccd3160e0d3fd7465cbfef2378004` | 16.9 and 36.9 under "expressed in pence per share" |
| `rainbow-2025-per-share-excerpt.xhtml` | [Rainbow Rare Earths FY2025](https://data.fca.org.uk/artefacts/NSM/Portal/NI-000132326/NI-000132326_213800HONYSAXTG6KS11-2025-06-30.zip) | `993f96a35b842931bfe182a087c34f63abe991aec4c3455ce38b88917a877257` | 0.49 and 0.67 under "Loss per share (cents)" |
| `zotefoams-2020-per-share-excerpt.xhtml` | [Zotefoams FY2020](https://filings.xbrl.org/213800B6P256B5XN8D32/2020-12-31/ESEF/GB/0/213800B6P256B5XN8D32-2020-12-31/reports/213800B6P256B5XN8D32-2020-12-31-T01.html) | `c84d2f713b8680a72622a95e0010d32701dc062b667c6648f9a0e4a892bdf4af` | 14.87 and 17.10 in rows named "Basic (p)" and "Diluted (p)" |
| `hansard-2022-per-share-excerpt.xhtml` | [Hansard Global FY2022](https://filings.xbrl.org/213800ZJ9F2EA3Q24K05/2022-06-30/ESEF/GB/0/213800ZJ9F2EA3Q24K05-2022-06-30/reports/213800ZJ9F2EA3Q24K05-2022-06-30-T01.html) | `2154680c3253160ccc1294d2c98f7d34cd57dbfe98f9c7378961275af6a1d3d2` | 2.6 and 3.6 under a column named "(p)" |
| `dunelm-2022-per-share-excerpt.xhtml` | [Dunelm FY2022](https://filings.xbrl.org/213800WCOWEI3T5DUV19/2022-07-02/ESEF/GB/0/213800WCOWEI3T5DUV19-2022-07-02/reports/213800WCOWEI3T5DUV19-2022-07-02-T01.xhtml) | `54e953a02c2106be30a4b41ef616c47fa5cea0d83709e4815a0676a8f6344236` | 84.5 and 63.7, each followed by "p" |
| `akzo-2021-per-share-excerpt.xhtml` | [Akzo Nobel FY2021](https://filings.xbrl.org/724500XYIJUGXAA5QD70/2021-12-31/ESEF/NL/0/724500XYIJUGXAA5QD70-2021-12-31-en/reports/724500XYIJUGXAA5QD70-2021-12-31-en.xhtml) | `548b954f28daef475af0f8830ba89da5fce96ffc0736cd9e6898a7b743aef204` | 4.48 and 3.29 under "Earnings per share, in €" |

## Polish and English earnings per share

The two `greenx-2026-*-per-share-excerpt.xhtml` files retain the earnings-per-share rows, referenced contexts and unit
from GreenX Metals Limited’s annual reports for the year ended 30 June 2026, with a minimal XHTML wrapper. The Polish
edition prints cents on separate basic and diluted lines. The English edition prints one combined line and tags only
basic earnings, with a scale of −2. Both show the current and comparative years.

## Years of reports with later figures

Read from the stored originals on 2026-12-25. `figures-after-the-year.tsv` lists, per report, the figures without a
dimension that decide its year: total assets, equity, profit and revenue of every period, and the figures that end after
the last full year. A refused report keeps the first six other lines of each later period; the rest are omitted. Values,
periods and units are as parsed. SHA-256 is of the download.

| Report | Source | Original SHA-256 |
|---|---|---|
| `aviva-2025` | [AVIVA PLC](https://data.fca.org.uk/artefacts/NSM/DirectUpload/NI-000143967/NI-000143967_YF0Y5B0IB8SM0ZFG9G81-2025-12-31.xbri) | `a485353596d1eb63c988a326658ee675827f0a18fd2402b5a3e3b1bfa609da73` |
| `greencore-2024` | [GREENCORE GROUP PLC](https://data.fca.org.uk/artefacts/NSM/Portal/NI-000109499/NI-000109499_635400GGBEWULJXM5868-2024-09-27.zip) | `35a64a4f7a935b04027950eba866b526a5b774e1e6d1af41748a91a7caf62eaf` |
| `go-ahead-2022` | [THE GO-AHEAD GROUP LIMITED](https://data.fca.org.uk/artefacts/NSM/Portal/NI-000069536/NI-000069536_2138009TF1SYOMQLBJ60-2022-07-02.zip) | `962db02498253b3f494e50f9a7c1480e8c2af6e3a058b5031f77b498f4d88f0b` |
| `clas-ohlson-2024` | [Clas Ohlson Aktiebolag](https://finanscentralen.fi.se/search/GetFile.aspx?fid=54773) | `23da85e7c7a18c8e2b09ba83ecd673db13aa0974c1b73aa80038edd0e93f2cfb` |
| `castellum-2022` | [Castellum Aktiebolag](https://finanscentralen.fi.se/search/GetFile.aspx?fid=45776) | `805276e19ebdf9b4f5841d76e44186c8bac243376972ed107085a5bd402a72b6` |
| `hana-tour-2022` | [Hana Tour Service Inc.](https://data.fca.org.uk/artefacts/NSM/Portal/NI-000103212/NI-000103212_988400CYMN8PVIM47U40-2022-12-31.zip) | `26be80ade667cce66257990c1b9eaeaf9061b81353ded0b5b990b2c08254e122` |
| `juventus-2024` | [JUVENTUS FOOTBALL CLUB](https://www.1info.it/PORTALE1INFO/Pdf/Pdf?pdf=146483_oneinfo.zip&data=2024&filetype=documenti&titolo=&download=1) | `a40ae1941eb599260d230ef7429f03a907ef08f3e91ee92de210c687c5438195` |
| `morrison-2023` | [WM MORRISON (WM) SUPERMARKETS LIMITED](https://data.fca.org.uk/artefacts/NSM/Portal/NI-000090413/NI-000090413_213800IN6LSRGTZSOS29-2023-10-29.zip) | `cba95c2f9e07a6e2505ed7c27389d83c2f14301b59f11b65fbbf77b0d9dc71e8` |
| `selcodis-2023` | [SELCODIS](https://fr.ftp.opendatasoft.com/datadila/INFOFI/148/2024/07/FC148547033_20240704.zip) | `342d908c8fb77208d69cf0badd767eab645a4a91e7d6d7a9c47fc8226d0bdf27` |
| `de-la-rue-2022` | [DE LA RUE PLC](https://data.fca.org.uk/artefacts/NSM/Portal/NI-000054186/NI-000054186_213800DH741LZWIJXP78-2022-03-26.zip) | `9ecc6d9b768ffa025406803045f9d7f6c25443e4e97fb9cf6035572987c684d3` |
| `rank-2026` | [THE RANK GROUP PLC](https://data.fca.org.uk/artefacts/NSM/DirectUpload/NI-000153864/NI-000153864_213800TXKD6XZWOFTE12-2026-06-30.zip) | `ff2ebaaa91722e0d2dc2811abc7e3e89a708815eb2c4ae18061056579437653e` |
| `wickes-2021` | [Wickes Group PLC](https://data.fca.org.uk/artefacts/NSM/Portal/NI-000050569/NI-000050569_213800IEX9ZXJRAOL133-2022-01-01.zip) | `7970ce9d7f5ee53168a654b8625819a1d16da75ae006dc3a99b8a9b363f10cfb` |
| `amigo-2025` | [AMIGO HOLDINGS PLC](https://data.fca.org.uk/artefacts/NSM/DirectUpload/NI-000138780/NI-000138780_213800PUHEBLCWDW9T74-2025-09-30.zip) | `bb6e11f3f23cd9a2c70938de9cb220390118b9093fd91d9cb6dd7d54fddae00e` |
| `newcap-2023` | [NEWCAP HOLDING A/S](https://saegressprod.blob.core.windows.net/attachments/2ab11c6f-48cc-44f6-9e36-b06900c3385f/NewCap-2023-06-30-da-da.zip) | `e0aced2e5c46b18c8b721f0fdf3fdb2b15feb8d96f74a3fbb75646fb127a3b90` |
| `seed-capital-2023` | [Seed Capital Solutions Plc](https://data.fca.org.uk/artefacts/NSM/Portal/NI-000089260/NI-000089260_213800NRFXJG9H18LA29-2023-12-31.zip) | `f594fcca8b1ed7f89a37a0cd1f23d9ee7f594bda86238ebd20f77df5a0547246` |
| `tinc-2023` | [TINC](https://webapi.fsma.be/api/v1/en/stori/download?fileDataId=a67a6668-6191-4785-9336-8999f37d9f2c) | `a1f9ae99c8218e5076135a43509112159086d5d0d29cce9b439b43997f984840` |
| `victrex-2024` | [VICTREX PLC](https://data.fca.org.uk/artefacts/NSM/Portal/NI-000110449/NI-000110449_213800UYNPHAUNHPXL67-2024-09-30.zip) | `8b943c1b1251e3f2308aa3b3dbae313e50380f2918be93c72ad74e347ab7cb7b` |

`aviva-2025-declared-dividend-excerpt.xhtml` keeps the profit, the total assets and both declared dividends of the Aviva
report above with their contexts, units and namespace declarations unchanged; everything else is omitted.

## Danish reporting periods

Each `*-reporting-period-excerpt.xhtml` keeps the two reporting-period fields, the year's profit and the total assets of
one report with their contexts, units and namespace declarations unchanged; everything else is omitted. SHA-256 is of the
stored original.

| Fixture | Report | Original SHA-256 | How the fields state the period |
|---|---|---|---|
| `cadeler-2025-reporting-period-excerpt.xhtml` | Cadeler, year 2025 | `2ed5f1f8c401b0ed5534305b7c6676075b95c045dc38dedf8a0d11e6afdcdd1a` | Day, month and year by the registry format |
| `dantax-2025-reporting-period-excerpt.xhtml` | Dantax, year to June 2025 | `8c6d566778ecbd53a0553c1d68df18009f5a303565e942c32a35a84a8a4ff8ec` | ISO dates, and again with Danish month names |
| `tivoli-2025-reporting-period-excerpt.xhtml` | Tivoli, year 2025 | `3c5f8510dc863e3e0d5a600abddc8de9ecbda26b122ebf03b38c9919764aadde` | Month, day and year for the start; the end twice |
| `pharma-equity-group-2025-reporting-period-excerpt.xhtml` | Pharma Equity Group, year 2025 | `4df11ecf2aa79a7f51ea13c3fd7b535d0d90e3fd5202259be2bb7abd750d79d7` | Digits in spans, the start in a continuation |
| `bioporto-2025-reporting-period-excerpt.xhtml` | BioPorto, year 2025 | `d55d2449527780401a48c5a0e7b9e59ee49d2117ae1edc31d211812082d40d11` | An end typed one day short |
| `agf-2023-reporting-period-excerpt.xhtml` | AGF, year to June 2023 | `eef28830e5bef4c04695c627801a17c888e7caf326c74d92541527d4f6504c2d` | The year before |
| `pandora-2021-reporting-period-excerpt.xhtml` | Pandora, end of 2021 | `4f7733acce6740461b15b992cf681336d58b0dc7f3b37d6908435bee01a7d881` | A quarter |
| `tcm-group-2025-reporting-period-excerpt.xhtml` | TCM Group, end of 2025 | `0314ca0f7001b5b7b2dec9b722001c5194633019090ee90d77c59c452c6ff520` | A quarter |
