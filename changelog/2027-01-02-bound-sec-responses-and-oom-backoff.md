### Fixed

- Bound SEC EDGAR response buffering at 256 MiB (`Sec:MaxResponseMegabytes` can lower the ceiling on smaller hosts). The cap stops a runaway response from exhausting the process; it does not shrink ordinary filings. An oversized filing is tombstoned with the existing 1–30 day backoff instead of being retried every cycle. An out-of-memory failure ends the worker cycle so the host backs off, and `ErrorReporter` still records the fault when formatting the exception itself runs out of memory.
