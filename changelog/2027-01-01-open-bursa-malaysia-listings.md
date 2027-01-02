### Added

- Return verified Bursa Malaysia listings in the directory and resolve them by `XKLS:TICKER` or `TICKER.KL`. Clear `AwaitsPrices` for `bursa` and set `UseRegularWeekOutsideCalendar`: the entry states no session times, so a dated close counts once its local day has ended.
