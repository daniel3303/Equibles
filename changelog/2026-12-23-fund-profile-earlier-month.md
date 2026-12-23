### Added

- Read an earlier report of a fund with `GetFundProfile`'s `month` (`YYYY-MM`). It answers the newest filing of the report dated in that month, a month without one lists the report dates stored, and an answer for a fund with several reports says how many are stored and from when. `IFundDirectorySource.Profile` takes the month too, so a host's own fund registers can answer it; an implementation adds the parameter.
