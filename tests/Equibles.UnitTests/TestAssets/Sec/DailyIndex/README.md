# EDGAR daily index capture

`master.20261204.idx.gz` is `https://www.sec.gov/Archives/edgar/daily-index/2026/QTR4/master.20261204.idx`,
captured on 2026-12-08 and gzipped (`gzip -9 -n`) to keep the repository small; tests decompress it before
serving it. It lists the C, C/A, D and D/A rows the walker tests read.

SHA-256 as committed:

    357db93100ec72f3f1abc335563520bf17c43b110655171fbe54a856d8df5a7c  master.20261204.idx.gz
