### Fixed

- Read per-share scale replay figures in company batches instead of self-joining the facts table in SQL, avoiding query timeouts on a large facts table.
