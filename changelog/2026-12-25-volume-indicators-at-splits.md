### Fixed

- **Indicators that read volume stop at every split.** `GetTechnicalIndicators` reads prices across a split whose stored
  closes were judged to run through it. That says nothing about the volumes, and for a few funds the volumes before a
  reverse split still count the old shares, so a relative volume right after it read far too low. Such values are now
  left out until the look-back lies after the split, and a note says so.
