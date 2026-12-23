# GPW main-market captures

- Captured on 2026-09-16 with plain GETs (user agent `Equibles/1.0`, no cookies) from `https://www.gpw.pl`. The exchange's firewall resets a browser user agent that arrives without a browser and rejects every POST to the table loader; these addresses answer a plain client.
- `quotations.continuous.sample.html` is the continuous-trading table of `/ajaxindex.php?action=GPWQuotations&start=showTable&tab=all&lang=EN&type=&full=1&format=html` (370 rows that day) trimmed to its table element with 6 verbatim rows: 11BIT, KGHM, MODIVO, PKNORLEN, PKOBP and PZU. Each row links the company page under `col2` (`company-factsheet?isin=`), and states the ISIN (`col3`), the shortcut (`col4`), the currency (`col5`) and the MIC (`col21`); the bid and ask groups repeat the `col15` and `col16` classes.
- `quotations.fix1.html` is the unchanged single-price-system table of `start=listSingle&type=fix1` (3 rows, one of them the Swedish ISIN of Ronson); `quotations.fix2.sample.html` is the `type=fix2` table (29 rows that day) trimmed to its first 3. Their ISINs do not appear in the continuous table, so the directory is the union of the three.
- `company-factsheet.PL11BTS00015.excerpt.html` keeps the two elements of `/company-factsheet?isin=PL11BTS00015` the parser reads, the `h1#setH1` heading "NAME (ISIN)" and the hidden `input#glsSkrot` shortcut, inside a minimal document.
- `quotations.empty.derived.html` is `quotations.fix1.html` with its three rows removed (the only derived file here): the header with the column classes the parser reads over an empty body, the shape a single-price auction table takes on a day no line is quoted in it.
- Both endpoints declare `Content-Type: text/html; charset=UTF-8`.

## Session archive captures

- Captured on 2026-12-11 with plain GETs (user agent `Equibles/1.0`, no cookies) of `https://www.gpw.pl/archiwum-notowan-full?type=10&instrument=&date=DD-MM-YYYY`, declared `Content-Type: text/html; charset=UTF-8`. Each full page (about 340 KB, 380 KB for 2020) is trimmed to its `section.quotations-archive` element, kept verbatim, inside a minimal document carrying the page's title, with trailing whitespace stripped; within the table only the rows named below are kept, each verbatim.
- `archive.2026-10-02.excerpt.html`, `archive.2026-10-05.excerpt.html` and `archive.2026-10-06.excerpt.html` keep the rows of CDPROJEKT (`PLOPTTC00011`), ENERGA (`PLENERG00022`, not traded on those days: zero open, high and low, a reference close, volume 0), PKNORLEN (`PLPKN0000018`), PZU (`PLPZU0000011`) and TALEX (`PLTALEX00017`, single-priced on 2026-10-05). The full tables held 402 rows each.
- `archive.2020-01-02.excerpt.html` keeps 06MAGNA (`PLNFI0600010`, not traded) and PKNORLEN, of 460 rows.
- `archive.2026-10-04.no-session.excerpt.html` is a Sunday: the section has no table and reads `Brak danych dla wybranych kryteriów.`

## Retired-line captures

- Captured on 2026-12-11 with plain GETs (user agent `Equibles/1.0`, no cookies), trimmed like the session archive captures above: the `section.quotations-archive` element verbatim inside a minimal document, trailing whitespace stripped, and within the table only whole rows kept, each verbatim.
- `archive.2023-11-27.excerpt.html` is the session table of 27-11-2023 (421 rows) keeping 11BIT, ALUMETAL (`PLALMTL00023`, its last listed session: no trades, a carried close of 81.30) and PKNORLEN, with the `Nazwa` column naming each line.
- `archive.instrument.ALUMETAL.excerpt.html` is `/archiwum-notowan-full?type=10&instrument=ALUMETAL`, one delisted instrument's whole history (1.7 MB, about 36 seconds to answer) headed `Archiwum notowań (ALUMETAL)` with `Data sesji` in place of the name. It keeps 32 rows: the first three sessions (17-07-2014 to 21-07-2014), 18-04-2023 to 12-05-2023 (the ex-dividend session of 26-04-2023, a reference price of 75.90 against a previous close of 86.40), 03-08-2023 to 10-08-2023 and 20-11-2023 to 27-11-2023 (sessions without trades carrying 81.30, ending on the last). The cut from 2014 to 2023 reads as one more reference step; the cuts among the 81.30 rows read as none.
- An unknown instrument name answers the same section with `Brak danych dla wybranych kryteriów.` (checked with a made-up name, not kept).
