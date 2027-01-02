### Removed

- Remove `DocumentScraper:UseEventDrivenDiscovery` (`DocumentScraper__UseEventDrivenDiscovery`) and the legacy full-sweep discovery path. Leftover configuration is ignored, and hosts previously set to `false` now use event-driven discovery (up to `MaxReconciliationsPerCycle` companies per cycle).
