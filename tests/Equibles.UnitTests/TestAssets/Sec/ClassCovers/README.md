# Share-class cover fixtures

Unchanged primary inline-XBRL documents whose covers tag the share class of a registered security or of a share count, gzip-compressed. Tests parse them offline and never contact EDGAR.

- `liberty-tripadvisor-10k-2020.htm.gz`: [10-K 0001558370-21-001294](https://www.sec.gov/Archives/edgar/data/1606745/000155837021001294/ltrpa-20201231x10k.htm); two listed classes, each 12(b) row and each share count on its own class member, titles saying "Series" where the members say "Class". 2,957,264 bytes, gzip SHA-256 `3b99db7ea651970de9e721ca008a80f3a29c52e94dc3dc14d7add259e5e000e5`.
- `cf-acquisition-vii-10k-2022.htm.gz`: [10-K 0001213900-23-025477](https://www.sec.gov/Archives/edgar/data/1839519/000121390023025477/f10k2022_cfacq7.htm); a row titled "Class A common stock" on the cover's unqualified context beside share counts tagged by class. 889,377 bytes, gzip SHA-256 `20d25a65c936b4d17c636efd34271fde3891a162c560c405575d778751ac3f95`.
- `globalink-10ka-2021.htm.gz`: [10-K/A 0001493152-22-034383](https://www.sec.gov/Archives/edgar/data/1888734/000149315222034383/form10-ka.htm); an amendment with four registered securities, one on a member of the filer's own taxonomy, and one share count on no class. 1,338,120 bytes, gzip SHA-256 `9d3dce5101e260529736c3875b838f924978844e8a87d0e041af7e148db6efd1`.
