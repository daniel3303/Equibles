### Fixed

- Count an insider holding once in the estimated free float when several insiders report it, and leave out preferred shares,
  phantom stock and filings made after the quarter end. Where the filings leave open whether two reports are one holding, or
  name a 13F filer as the manager of an insider's block, and that would change the free float by more than 5%, no free float
  is given and `GetOwnershipSignals` says why.
