### Fixed

- 13F filings queued to be imported again while the realtime worker sleeps are now picked up within about five minutes. Before, one queued without a wake-up signal could wait up to six hours, and its holders were missing until then.
