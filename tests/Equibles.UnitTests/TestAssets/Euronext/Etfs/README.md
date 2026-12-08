# Euronext exchange-traded product list captures

All files were captured on 2026-12-08 with plain HTTP (`curl -o`, user agent `Equibles/1.0`). Each `directory.html` is the unchanged list page `https://live.euronext.com/en/markets/{market}/etfs/list`; its Drupal settings name the gateway and the datapoints `fullInstrumentName,isin,symbol,ask,lastPrice,precentDayChange,lastTradeTime`. Each `etfs.json` is the POST response from that gateway (form `iDisplayStart`, `iDisplayLength=100`, `sSortDir_0=asc`, `sSortField=name`, `args[display_datapoints]` as above).

- `Paris/directory.html`: gateway `/en/product_directory/data/etfs-paris?mics=ALXP%2CXMLI%2CXPAR%2CXPMC`.
- `Paris/etfs.json`: eleven verbatim rows of the 900 the list served over nine pages, in served order, with `iTotalRecords` and `iTotalDisplayRecords` set to 11: AFRHG (XPMC, GBP), USASH (XPAR, no trade yet, so its last-price cell states `-` and no currency), CW8, PAEEM, DCAM, PSP5 (XPAR, EUR), U10HK (XPMC, HKD), BMAC (XPAR, a note), WPEA (XPAR, EUR), V3PA (linked to XAMS, an Amsterdam line) and WTPM (XPAR, no trade yet).
- `Amsterdam/directory.html`: gateway `/en/product_directory/data/etfs-amsterdam?mics=ALXA%2CXAMC%2CXAMS`, a venue set that differs from the equities gateway's `TNLA,XAMC,XAMS`.
- `Amsterdam/etfs.json`: seven verbatim rows of the 912 served over ten pages, totals set to 7: EPRU (XAMC, USD), BEEC (XAMC, CZK), EEE (linked to XPAR, a Paris line), ITAY (XAMS, a note), CBUG (XAMC, GBP), SPYL (XAMS, EUR) and SEMNO (XAMC, no currency).
- `Brussels/directory.html` and `Brussels/etfs.json`: unchanged; the whole list is one page of 14 rows, two on XBRU and twelve linked to XAMS or XPAR lines.
- `Oslo/directory.html` and `Oslo/etfs.json`: unchanged; gateway `/en/product_directory/data/etfs-oslo?mics=XOAM%2CXOAS%2CXOBD%2CXOSL`, whose list is one page of two XOSL rows quoted in NOK.
- `Dublin/etfs.json`: unchanged answer of `/en/product_directory/data/etfs-dublin?mics=XDUB%2CXMSM`, an empty list (`iTotalRecords` 0). Lisbon's gateway (`mics=XLIS`) answered the same.

The repository's commit hooks trim trailing whitespace and end each file with a newline; neither changes what the parser reads.
