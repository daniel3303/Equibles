### Changed

- Read a company's statements faster. A read of a company's consolidated figures checks each of them against two known
  tagging mistakes, and planning those checks took the database many times longer than the read. The new overloads of
  `FinancialFactRepository.GetConsolidatedByIssuerId` and `GetConsolidatedByIssuerIds` take the lines a caller wants and
  plan only the checks that can concern one of them. The figures are unchanged.
- `ConceptKey` no longer has a public constructor. Take one from `FinancialConceptRepository.Resolve` or the new `Describe`,
  which also gives the label, description and balance.
