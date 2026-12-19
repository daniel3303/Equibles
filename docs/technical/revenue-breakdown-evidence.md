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

## Resolve reported segment operating income

Call `RevenueBreakdownResolver.ResolveOperatingIncome(observations, parents)` with reported
`OperatingIncome` evidence. Use the IFRS `SegmentsAxis` with
`ifrs-full:SegmentConsolidationItemsAxis = ifrs-full:OperatingSegmentsMember`, or the US GAAP
`StatementBusinessSegmentsAxis` with
`srt:ConsolidationItemsAxis = us-gaap:OperatingSegmentsMember`. Select the segment axis.
The matching parent must explicitly declare `ScopedSubtotal` and carry the same qualifier
as its complete dimensional context. Unqualified rows, geography and product cuts,
elimination contexts and cross-cuts are ineligible.

Members and subtotal evidence must match on issuer, coherent accession or document identity,
filing date, exact duration, ordinal unit (including currency), measure, concept and supplied
namespace. A coherent accession/document pair reported by a member, subtotal or valid
consolidated operating-income fact can link the filing IDs before members and subtotals are
grouped. Duplicate raw members across the linked IDs prevent resolution. Reported precision
is required and every matching subtotal occurrence across those IDs must agree on value
and precision.
The resolver preserves signed values, including losses and zeros. Every subset must pass
both its original rounding bounds and an inclusive 0.5% cap based on the absolute subtotal.
A zero subtotal requires an exact sum. The direct revenue search limits and uniqueness
rules apply, including diagnostics for ambiguity, exhaustion, duplicate members and
identifiable malformed siblings.

Each `ResolvedOperatingIncomeGroup` holds the independent schemes on the same axis and
their shared `SubtotalEvidence`. Each scheme contains the original member rows.
`ConsolidatedEvidence` is optional and requires an explicitly dimensionless `Consolidated`
parent with the same comparison fields. A qualifying `ScopedSubtotal` is always required
for cover search. Invalid consolidated evidence supplies no filing links. When supplemental
links conflict, independently established member and subtotal identities still support
resolution. An absent, invalid or conflicting comparison leaves resolved schemes with a
null `UnallocatedAmount` and a `ComparisonDiagnostic`.

The unallocated amount is the exact consolidated value minus the reported subtotal.
For example, synthetic segment values of 2,900 and −281 reconcile to a reported subtotal of
2,619. A compatible consolidated value of 1,999 yields −620 unallocated. The returned schemes
contain only the two reported segments. The comparison belongs to the subtotal group once,
even when it supports multiple complete schemes. The exact difference can be zero. If it
cannot be represented as a decimal, the group retains the comparison sources and reports
`UnrepresentableUnallocatedAmount` with a null value.

The result orders evidence deterministically and diagnoses every unused direct or parent
occurrence, including repeated input IDs.

## Derive revenue from compatible cross-cuts

Call `RevenueBreakdownResolver.ResolveWithDerivations(targetAxis, observations, crossCuts, parents)`
with one raw axis QName. A cross-cut may select either orientation. Its two indices must select
the target axis and a raw axis from a different known family in `RevenueBreakdownCore.AxisFamilies`.
The context can also carry the recognized qualifier pairs. Both direct rows and cross-cut legs
must match the parent using the exact filing, duration, unit, concept and qualifier rules above.
An admissible cross-cut can link an accession and a document ID. A coherent link places direct
rows and parents with matching evidence in the same group before reconciliation. A repeated raw
member or conflicting parent value or decimals prevents resolution, and every agreeing parent
occurrence is included in each accepted scheme. When supplemental links conflict, direct rows
and parents use the filing IDs they establish independently, and cross-cuts with conflicting
identities receive diagnostics. A row or parent with a malformed filing identity can affect a
group only through an ID established by direct or parent evidence.

Complete direct covers take precedence within their exact group. If valid direct members lack a
complete cover, try keeping all of them and filling missing members from each raw partner axis
independently. For example, with a parent of 100 and reported A of 60, product legs of 15 and 25
for B produce B of 40. Cross-cut legs for A are displaced. A selected member returns the original
direct observation or all contributing legs, the exact value and the raw member name. Each scheme
also returns its agreeing parents and any contributing partner axis and family.

Each derived member uses every leg for that member on the candidate partner axis. Duplicate
target/partner member pairs and identifiable malformed legs invalidate that candidate, including
legs for members with direct evidence. Each candidate must form a unique disjoint cover with both
the 0.5% cap and the original source precision bounds. The parent contributes its rounding
allowance once per scheme. The resolver applies the direct cover limits and at most 4,096
cross-cut legs per raw partner candidate. Competing valid partners, an ambiguous cover, an
exhausted search or an inexact decimal member sum leave the exact group unresolved. Members and
values come from reported sources. The resolver accepts revenue only.

The result carries a diagnostic for each unused direct row, cross-cut leg and parent occurrence.
Legs displaced by applicable direct members carry `SuppressedByDirect`. Repeated input labels
remain separate occurrences, and parents can support multiple schemes. Source rows retain their
original orientation and precision.

The synthetic derivation tests compare a reported shorter-duration cut with full-year cross-cuts
ending on the same day. `RollUpCrossCuts` suppresses the full-year rows for the covered period end,
while the experimental resolver derives the full-year members with their matching parent. The
experimental tests also capture partner ties as unresolved. The legacy roll-up ranks those
candidates and selects one. These cases are available to callers evaluating the opt-in result.

## Inspect reported member renames

Call `RevenueBreakdownResolver.AnalyzeMemberRenames(observations, parents)` with the direct
evidence from every available filing, including same-day filings and earlier comparatives.
The experimental result uses exact scopes keyed by issuer, raw axis QName, qualifier pairs,
unit, concept and concept namespace. It accepts reported revenue and preserves the original
source rows, labels and spellings.

Each scope exposes its identifiable observations and pair decisions. An observation carries
the original matching parents when it belongs to a reconciled direct scheme. Its filing IDs
reflect any coherent accession/document link established by the batch. Observations whose
filing identity is rejected retain their reported IDs for veto evidence only. Filing dates
order representative selection and help validate filing identity.

A pair needs at least two distinct exact start/end spans with equal, positive reported values
reconciled against their respective parents in distinct filings. Positive matches require
different known IDs of the same kind and exact decimal equality. Repeated occurrences or
multiple filings for one span contribute at most one match. Unequal values on the same span
veto a pair even when the IDs cannot establish distinct filings. Identifiable rows can veto a
pair even if the filing lacks a complete cover.

Co-filing also vetoes a pair across disjoint spans or when a row lacks period start or
precision. A coherently linked accession and document count as one filing. When the filing
identity is rejected, a directly shared accession or document ID still establishes a veto.
The analysis requires a usable filing ID and an exact axis and reporting scope.

`Overlaps` retains both sides of each shared span. Its flags indicate positive support and
contradiction, which can occur together. `CoFilings` retains both sides of each shared filing.
`InsufficientEvidence` means the pair has too few supporting periods. `ConflictingEvidence`
means that a veto applies. If a veto connects two members already linked through proven pairs,
all otherwise proven pairs in that component return `BlockedByConflict`. Other proved
components remain accepted. An `Accepted` pair carries the component representative chosen
from the latest reconciled direct observations by filing date, then period end, then ordinal
member spelling. Its raw observations remain available under their reported spellings.

Analysis allows up to 64 raw members and 200,000 cross-member row comparisons per exact
scope. A scope that exceeds either limit retains its observations and reports the
corresponding status with no pair decisions. Other scopes can still resolve. Callers can
inspect this evidence before choosing whether to apply a rename in their own projection.
