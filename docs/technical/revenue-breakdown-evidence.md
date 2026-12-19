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
when the source matters. The legacy projection leaves source matching and total selection to
the caller.

Use `RevenueAxisSeriesEvidence` to attach known cell sources to an existing `AxisSeries` by
zero-based member and period indices. An annotation can carry multiple source facts or accompany
a gap. Leave cells unannotated when provenance is unavailable. Projecting the series returns the
original instance with its values, lists and gaps. Legacy selection results alone cannot recover
which source facts contributed to each cell.

## Resolve direct revenue schemes

Pass the original rows and reported parents to
`RevenueBreakdownResolver.Resolve(observations, parents)`. A scheme returns the raw axis and
the contributing rows and parents. The resolver compares issuer, filing, exact start and end,
unit, measure, concept name and supplied namespace, then groups by the raw selected axis and
the complete residual dimension context. Names, including identifier and unit strings, compare
ordinally. Concept rank and fiscal labels do not affect matching.

Within an issuer, a pair of accession and document IDs reported on a revenue fact can link
accession-only and document-only evidence. The linked revenue records must agree on filing date
and on each available identifier. Same-day filings with separate IDs resolve separately. Missing
namespaces remain distinct from supplied ones.

Supply a single selected breakdown axis, optionally with the exact US GAAP or IFRS operating
segments qualifier pairs. The resolver compares those pairs in canonical axis order and keeps
each returned row's original dimension order. A consolidated parent must have an explicitly empty
context. A scoped subtotal must report exactly the residual context.

For example, one filing can report members A and B at 65 and 35 and members C and D at 80 and
20, with a matching parent of 100. At exact precision, this resolves to two schemes, {A, B}
and {C, D}. Each scheme reconciles to 100 and carries the same parent evidence. A reported fifth
member of 0 can join either scheme, so the complete partition is ambiguous.

Each subset must meet both the existing 0.5% relative tolerance and the sum of the half-last-unit
bounds of its members and parent, with both boundaries inclusive. INF contributes zero
rounding allowance. Direct members require known precision and a nonnegative value. Parents
require known precision and a strictly positive value. A repeated raw member or an invalid
sibling identifiable in the same exact group prevents resolution, including a malformed selected
member whose raw axis and qualifier pairs are valid.
Search proves uniqueness across unordered disjoint covers of all members. Per group, it allows
31 members, 200,000 subset visits, 4,096 qualifying subsets and 200,000 cover candidate visits.
Ambiguity, a missing complete cover and each search limit have explicit diagnostics.

Every direct input occurrence contributes once, either as a member or in `DirectDiagnostics`.
Input IDs are retained as caller labels, so repeated labels do not merge occurrences. Matching
parents must agree on value and reported decimals. Every agreeing parent occurrence appears
in each scheme it supports, and counts as used once for the batch, even when reused by
multiple schemes. Every remaining parent occurrence appears once in `ParentDiagnostics` with
its evidence error, conflict or unused status. Results are ordered deterministically from the
raw evidence, with members ordered ordinally inside each scheme.
