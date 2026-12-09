# Euronext delayed trades fixtures

Source: `https://marketdata.euronext.com/data-reporting-service/trades-file/download/EQUITIES/PREVIOUS_TRADING_DAY/LIS`
Captured: 2026-09-16 03:54 UTC (the session of 2026-09-15), zip entry `Trades_Equities.csv`, 16563 rows.
Terms: `https://www.euronext.com/delayed-data-terms-conditions` (line 1 of the file is the venue's notice, kept verbatim).

`Trades_Equities.lisbon-excerpt.csv` keeps 57 real rows in file order:

- every XLIS print of PTPTC0AM0009 (47 rows, its closing-auction cluster at 15:35:20Z included),
- two lit prints and the three RFPT dark prints of PTEDP0AM0009 (mechanism 3, benchmark RFPT),
- the five ENXL prints of PTRIZ0AM0009 (the LIS file carries more than one venue).

The 12 rows after them are synthetic (identifiers start with `SYNTH-`), because the real file had no
modification, missing-price or foreign-currency rows:

- amendment original
- amendment row, the last word for its id
- cancelled original with an outlier price
- cancellation row
- missing price
- non-monetary notation
- foreign currency
- off-book print on the next local day
- duplicate identifier, first copy
- duplicate identifier, second copy
- scientific quantity
- malformed row (19 columns)

`Trades_Equities.header-only.csv` is the notice and header alone. Tests zip a CSV in memory to mirror the served file.

## Amsterdam, session 2026-12-08

Captured 2026-12-09 14:11-14:22 UTC from the same service, the equities file and the funds file of one location and window:

- `https://marketdata.euronext.com/data-reporting-service/trades-file/download/EQUITIES/PREVIOUS_TRADING_DAY/AMS`
  (zip entry `Trades_Equities.csv`, 168,191 rows),
- `https://marketdata.euronext.com/data-reporting-service/trades-file/download/ETFS_FUNDS/PREVIOUS_TRADING_DAY/AMS`
  (zip entry `Trades_ETFSFunds.csv`, 17,417 rows; the same notice line, header and row format).

Both excerpts keep the notice and header verbatim and every row of the chosen instruments in file order, nothing edited:

- `Trades_Equities.amsterdam-excerpt.csv`: the 8 XAMS prints of NL0009391242, a share.
- `Trades_ETFSFunds.amsterdam-excerpt.csv`: 56 rows: DE000A28M8D0, a note quoted in USD on XAMC (20); IE0001ZFMLN7, one fund
  quoted in EUR on XAMS (10) and in USD on XAMC (12); IE0000N55FP4, a fund on XAMS (12); NL0000287100, two off-book
  XAMS prints of a line no directory lists.
