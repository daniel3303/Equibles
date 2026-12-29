### Fixed

- Refuse an issuer merge or a successor fold that would re-insert a host's rows without their new owner. When a rule with `EquityReferenceRule.Reinsert` named the owner column in `ReinsertResets`, or the column was generated, the rows came back under its default, under nobody or under the retired key, and the report counted them as moved.
