# Attached-right cover fixtures

Unchanged primary inline-XBRL documents whose cover registers a rights-plan right under the trading symbol of the share it is attached to, gzip-compressed. Tests parse them offline and never contact EDGAR.

- `descartes-40f-2024-01-31.htm.gz`: [40-F 0001104659-24-050087](https://www.sec.gov/Archives/edgar/data/1050140/000110465924050087/tm242227d1_40f.htm); both rows are tagged under one symbol and the right's symbol comes first in the document. 66,476 bytes, gzip SHA-256 `296b7599a8701ba01c9612dd48198edf338cafce2ef119c733ff5c1e9dc6d791`.
- `regis-8k-2026-12-07.htm.gz`: [8-K 0000716643-26-000047](https://www.sec.gov/Archives/edgar/data/716643/000071664326000047/rgs-20261207.htm); only the right's row is tagged, the share's row above it is plain text. 28,608 bytes, gzip SHA-256 `6783e799eee5026c1e02eacc565362ef0d55041d8556227275bde75a85abd8e3`.
