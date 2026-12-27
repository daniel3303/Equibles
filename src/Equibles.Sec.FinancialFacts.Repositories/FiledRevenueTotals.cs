using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>
/// A component tagged as consolidated revenue gives way only to the same filing's headline,
/// corroborated by the income arithmetic and a complete breakdown of that headline.
/// </summary>
public sealed record FiledRevenueTotals(
    ComparableRevenueTotals Verdict,
    IReadOnlyList<FinancialFact> History
)
{
    private static readonly FiledRevenueTotals None = new(ComparableRevenueTotals.None, []);

    /// <summary>Apply the verdict to a row a comparison has already selected.</summary>
    public FinancialFact ForSelection(FinancialFact selected)
    {
        if (
            selected == null
            || !RevenueFiling.TryOf(selected, out var filing)
            || Verdict.TotalFor(filing, selected.FinancialConceptId) == null
        )
            return selected;

        // A promoted fourth quarter has a new id and fiscal stamp. Match the filed figure itself.
        var rows = History
            .Where(f =>
                RevenueFiling.TryOf(f, out var own)
                && own == filing
                && f.Form == selected.Form
                && f.FiledDate == selected.FiledDate
            )
            .ToList();
        if (
            !rows.Exists(f =>
                f.FinancialConceptId == selected.FinancialConceptId && f.Value == selected.Value
            )
        )
            return selected;
        return Verdict
                .Read(rows)
                .FirstOrDefault(f => f.AliasPlaceConceptId == selected.FinancialConceptId)
                ?.InPlaceOf(selected.FinancialConceptId, selected.FiscalYear, selected.FiscalPeriod)
            ?? selected;
    }

    public static async Task<FiledRevenueTotals> Load(
        FinancialFactRepository facts,
        FinancialConceptRepository concepts,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<FinancialFact> held = null
    )
    {
        if (issuerIds.Count == 0)
            return None;
        var (byId, revenueLines, evidenceLines) = await RevenueTotalFacts.ResolveConcepts(
            concepts,
            cancellationToken
        );
        if (revenueLines.Count < 2)
            return None;
        var history =
            held == null
                ? await RevenueTotalFacts.LoadHistory(
                    facts,
                    issuerIds,
                    revenueLines,
                    cancellationToken
                )
                : held.Where(f =>
                        f.PeriodType == FactPeriodType.Duration
                        && revenueLines.Exists(line => line.Id == f.FinancialConceptId)
                    )
                    .ToList();
        // A joint filing has one statement per issuer. An accession with conflicting
        // form or filing date cannot establish which report supplied the arithmetic.
        var sources = history
            .Where(f => RevenueFiling.TryOf(f, out _))
            .GroupBy(f => (f.EquityIssuerId, f.AccessionNumber))
            .Where(g => g.Select(f => (f.FiledDate, f.Form)).Distinct().Count() == 1)
            .ToDictionary(g => g.Key, g => g.First());
        var competing = RevenueTotalProof
            .Competing(history)
            .Where(group =>
                CurrencyUnits.IsCurrency(group.Key.Unit)
                && !string.IsNullOrWhiteSpace(group.Key.AccessionNumber)
                && sources.ContainsKey((group.Key.IssuerId, group.Key.AccessionNumber))
                && group.Select(f => f.Value).Distinct().Count() == 2
                && group.Select(f => (f.FiscalYear, f.FiscalPeriod)).Distinct().Count() == 1
                && group
                    .GroupBy(f => f.FinancialConceptId)
                    .All(tag => tag.Select(f => f.Value).Distinct().Count() == 1)
                && FinancialFactSourcePriority.Rank(
                    group.First().Form,
                    group.Key.Start,
                    group.Key.End
                ) == 0
            )
            .ToList();
        if (competing.Count == 0)
            return None;

        var issuers = competing.Select(group => group.Key.IssuerId).ToHashSet();
        history.RemoveAll(f => !issuers.Contains(f.EquityIssuerId));
        var filings = sources
            .Values.Where(f => issuers.Contains(f.EquityIssuerId))
            .Select(f => new RevenueFiling(
                f.EquityIssuerId,
                f.AccessionNumber,
                f.Unit,
                f.PeriodStart,
                f.PeriodEnd
            ))
            .ToList();
        var evidence = (
            await RevenueTotalFacts.LoadEvidence(facts, filings, evidenceLines, cancellationToken)
        )
            .Where(f =>
                RevenueFiling.TryOf(f, out var filing)
                && sources.TryGetValue((filing.IssuerId, filing.AccessionNumber), out var source)
                && source.FiledDate == f.FiledDate
                && source.Form == f.Form
            )
            .ToList();
        var claims = RevenueTotalProof
            .Claims(competing, evidence, byId)
            .Where(c => c.Part > 0 && c.Total > c.Part && c.Identities != RevenueIdentities.None)
            .Select(c => c with { NeedsStatement = true })
            .ToList();
        if (claims.Count == 0)
            return None;

        var affected = claims.Select(c => c.Filing.IssuerId).ToHashSet();
        history.RemoveAll(f => !affected.Contains(f.EquityIssuerId));
        // Every filing left is asked, not only those of the sources: one with conflicting stamps gives
        // no payload, but a shared one must still be known as such before an amendment confirms it.
        var statements = await RevenueTotalFacts.LoadStatements(
            facts,
            history
                .Select(f => RevenueFiling.TryOf(f, out var filing) ? filing : default)
                .Where(filing => filing != default)
                .Distinct()
                .ToList(),
            cancellationToken,
            sources.Values
        );
        var confirmed = claims
            .Where(c =>
                statements
                    .Payloads[(c.Filing.IssuerId, c.Filing.AccessionNumber)]
                    .Any(s => RevenueTotalProof.ShowsBreakdown(s, c, byId[c.TotalConceptId]))
            )
            .ToList();
        var totals = RevenueTotalProof.Settle(
            confirmed,
            statements.Payloads,
            statements.SharedFilings
        );
        if (totals.Claims.Count == 0)
            return None;

        // Keep the comparability checks for derivations, but never move a total between filings.
        var readings = RevenueTotalProof.Readings(totals, history, forComparison: true);
        var verdict = RevenueTotalProof.Weigh(
            totals,
            readings,
            history,
            evidence,
            byId,
            statements.Payloads,
            statements.SharedFilings,
            confirmUnchangedAmendments: true
        );
        return new(verdict.AsOriginallyReported(), history);
    }
}
