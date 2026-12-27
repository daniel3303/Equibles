### Fixed

- I fixed how European xBRL-JSON reports handle per-share figures across years. A disputed year now needs its own
  evidence for a correction. Unresolved figures stay blank. Affected stored reports get another read.
