# Experimental revenue breakdown evidence

Callers can opt in through
`Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental`.
The records in this namespace carry evidence alongside the existing revenue breakdown contracts.

Create a `RevenueFactEvidence` for each input. Assign an input ID within the batch and keep the
reported accession or document ID separately from the filing date. Supply the taxonomy-qualified
concept, exact known span, unit, value, fiscal metadata and raw dimensions in their original order.
Include any qualifiers in that dimension list. Use null for unavailable source metadata, including
the reported XBRL decimals. For reported `INF`, use `int.MaxValue`.

Use `DimensionalRevenueEvidence` or `CrossCutRevenueEvidence` with the zero-based indices of the
relevant axes and any legacy alias rank. For example, a qualifier at index 0 and a segment at index
1 call for `new DimensionalRevenueEvidence(fact, DimensionIndex: 1)`. Call `ToLegacy()` on each row
in input order and pass the resulting rows and the caller's existing totals to `RevenueBreakdownCore`.
The projection preserves duplicates, orientation, rank and legacy defaults. Both methods throw
`InvalidOperationException` if the dimensions are unknown or a selected index is out of range
or points to a null entry. Cross-cut projection also throws if the same index is selected twice.
Raw evidence can still carry unknown dimensions.

Use `RevenueParentEvidence` for a reported consolidated total or a subtotal with explicit
dimensional scope. Carry revenue and operating income separately using `RevenueBreakdownMeasure`.
A projected legacy row carries only the fields of its legacy contract, so keep the evidence records
when the source matters. Source matching and total selection remain the caller's responsibility.

Use `RevenueAxisSeriesEvidence` to attach known cell sources to an existing `AxisSeries` by
zero-based member and period indices. An annotation can carry multiple source facts or accompany
a gap. Leave cells unannotated when provenance is unavailable. Projecting the series returns the
original instance with its values, lists and gaps. Legacy selection results alone cannot recover
which source facts contributed to each cell.
