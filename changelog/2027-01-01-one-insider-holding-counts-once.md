### Fixed

- Count an insider holding once in the estimated free float when several insiders report it, and leave out preferred shares
  and filings made after the quarter end. Where the filings do not show whether two reports are one holding, no free float
  is given and `GetOwnershipSignals` says why.
