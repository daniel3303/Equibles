using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// The stored per-share figures of European reports that <see cref="PerShareScaleGate"/> compares, and the reports read
/// before it existed whose fault only that comparison shows. The worker that knows the gate picks them itself: a
/// migration that sent them back would run while the previous release still reads, and that one would store them the old
/// way.
/// </summary>
internal static class PerShareScaleReplay
{
    // One company batch takes about a second, so a minute means the wrong plan is back.
    private static readonly TimeSpan ScanTimeout = TimeSpan.FromMinutes(1);
    private const int BatchSize = 500;

    /// <summary>
    /// The IFRS concepts a European report files in money per share: each says so in its name. Read before the facts,
    /// because the index of the facts takes a list of concepts and not a condition on their names. The rule itself goes
    /// by the unit.
    /// </summary>
    public static Task<List<Guid>> PerShareConcepts(
        EquiblesFinancialDbContext dbContext,
        CancellationToken cancellationToken
    ) =>
        dbContext
            .Set<FinancialConcept>()
            .Where(concept =>
                concept.Taxonomy == FactTaxonomy.IfrsFull && concept.Tag.Contains("PerShare")
            )
            .Select(concept => concept.Id)
            .ToListAsync(cancellationToken);

    /// <summary>The stored consolidated figures of European reports in money per share.</summary>
    public static IQueryable<FinancialFact> PerShareFigures(
        EquiblesFinancialDbContext dbContext,
        List<Guid> conceptIds
    ) =>
        dbContext
            .Set<FinancialFact>()
            .AsNoTracking()
            .Where(EsefXbrlOwnership.Fact)
            .Where(fact =>
                conceptIds.Contains(fact.FinancialConceptId)
                && fact.DimensionsKey == ""
                && EF.Functions.Like(fact.Unit, "___/shares")
            );

    /// <summary>
    /// The xBRL-JSON reports holding a thousand or a million times what another report states, which have no scale to show
    /// it by, and every report holding a hundred times, whose page or profit can say that it counts in pence or cents.
    /// </summary>
    public static Task<List<Guid>> Due(
        EquiblesFinancialDbContext dbContext,
        IQueryable<Document> documents,
        CancellationToken cancellationToken
    ) => Due(dbContext, documents, BatchSize, cancellationToken);

    internal static async Task<List<Guid>> Due(
        EquiblesFinancialDbContext dbContext,
        IQueryable<Document> documents,
        int batchSize,
        CancellationToken cancellationToken
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

        var timeout = dbContext.Database.GetCommandTimeout();
        dbContext.Database.SetCommandTimeout(ScanTimeout);
        try
        {
            var copies = await Unread(
                    documents,
                    XbrlFactExtractionService.PerShareScaleReplayVersion
                )
                .Where(document =>
                    document.XbrlType == XbrlType.JsonXbrl
                    && !string.IsNullOrEmpty(document.AccessionNumber)
                )
                .Select(document => new DueCopy(
                    document.Id,
                    document.EquityIssuerId,
                    document.AccessionNumber
                ))
                .ToListAsync(cancellationToken);
            var minorUnits = await Unread(
                    documents,
                    XbrlFactExtractionService.MinorUnitReplayVersion
                )
                .Where(document =>
                    !string.IsNullOrEmpty(document.AccessionNumber)
                    && (
                        document.XbrlFactsVersion
                            < XbrlFactExtractionService.FirstMinorUnitReplayVersion
                        || document.XbrlType == XbrlType.InlineIxbrl
                    )
                )
                .Select(document => new DueMinorUnit(
                    document.Id,
                    document.EquityIssuerId,
                    document.AccessionNumber,
                    document.XbrlFactsVersion
                        < XbrlFactExtractionService.FirstMinorUnitReplayVersion,
                    document.XbrlType == XbrlType.InlineIxbrl
                ))
                .ToListAsync(cancellationToken);
            if (copies.Count == 0 && minorUnits.Count == 0)
                return [];

            var conceptIds = await PerShareConcepts(dbContext, cancellationToken);
            if (conceptIds.Count == 0)
                return [];

            // An older read can still need the original comparison for any per-share concept.
            // Once it has run, only an inline EPS row can supply the new evidence.
            var earnings = minorUnits.Any(document =>
                !document.BelowFirstMinorUnit && document.IsInline
            )
                ? await dbContext
                    .Set<FinancialConcept>()
                    .Where(concept =>
                        concept.Taxonomy == FactTaxonomy.IfrsFull
                        && (
                            concept.Tag == "BasicEarningsLossPerShare"
                            || concept.Tag == "DilutedEarningsLossPerShare"
                        )
                    )
                    .Select(concept => concept.Id)
                    .ToHashSetAsync(cancellationToken)
                : [];

            var copiesByKey = copies.ToLookup(
                document => (document.EquityIssuerId, document.AccessionNumber),
                document => document.Id,
                DocumentKeyComparer.Instance
            );
            var minorUnitsByKey = minorUnits.ToLookup(
                document => (document.EquityIssuerId, document.AccessionNumber),
                DocumentKeyComparer.Instance
            );
            var issuerIds = copies
                .Select(document => document.EquityIssuerId)
                .Concat(minorUnits.Select(document => document.EquityIssuerId))
                .Distinct()
                .Order()
                .ToList();

            var due = new HashSet<Guid>();
            foreach (var batch in issuerIds.Chunk(batchSize).Select(ids => ids.ToList()))
            {
                var figures = await PerShareFigures(dbContext, conceptIds)
                    .Where(fact => batch.Contains(fact.EquityIssuerId))
                    .Select(fact => new Figure(
                        fact.EquityIssuerId,
                        fact.FinancialConceptId,
                        fact.Unit,
                        fact.PeriodStart,
                        fact.PeriodEnd,
                        fact.AccessionNumber,
                        fact.Value
                    ))
                    .ToListAsync(cancellationToken);
                CollectMatches(figures, copiesByKey, minorUnitsByKey, earnings, due);
            }
            return due.ToList();
        }
        finally
        {
            dbContext.Database.SetCommandTimeout(timeout);
        }
    }

    // A refused value may have disappeared from the fact store or already been corrected.
    // Probe the issuer's ledger by document and accession. A new evaluator stamp can come
    // from settling a different report and says nothing about which document was read.
    internal static IQueryable<Document> JsonLineEvidence(
        EquiblesFinancialDbContext dbContext,
        IQueryable<Document> documents
    ) =>
        documents.Where(d =>
            d.XbrlType == XbrlType.JsonXbrl
            && d.XbrlFactsVersion < XbrlFactExtractionService.JsonPerShareReplayVersion
            && d.XbrlStatus == XbrlCaptureStatus.Captured
            && (
                d.DocumentType == DocumentType.EsefAnnualReport
                || d.DocumentType == DocumentType.EsefReport
            )
            && dbContext
                .Set<FinancialFactRefusal>()
                .Where(EsefXbrlOwnership.Refusal)
                .Any(row =>
                    row.EquityIssuerId == d.EquityIssuerId
                    && row.DocumentId == d.Id
                    && row.AccessionNumber == d.AccessionNumber
                    && row.Form == d.DocumentType
                    && row.DimensionsKey == ""
                    && (
                        row.Rule == nameof(PerShareScaleRule.UnprovenPerShareScale)
                        || row.Rule == nameof(PerShareScaleRule.CorrectedPerShareScale)
                    )
                    && EF.Functions.JsonContains(row.Evidence, """{"fault":"UnscaledCopy"}""")
                    && !EF.Functions.JsonContains(row.Evidence, """{"proof":"InlineCopy"}""")
                )
        );

    internal static IQueryable<Document> JsonLines(
        EquiblesFinancialDbContext dbContext,
        IQueryable<Document> documents
    ) =>
        JsonLineEvidence(dbContext, documents)
            .Where(d =>
                d.XbrlFactsAttempts < Document.MaxXbrlFactsAttempts
                || d.XbrlFactsAttemptVersion < XbrlFactExtractionService.JsonPerShareReplayVersion
            );

    // The selection the worker applies to this list (XbrlFactsExtractionWorker.SelectDueDocuments): a report it would
    // pass over must not keep the list from ever emptying.
    private static IQueryable<Document> Unread(IQueryable<Document> documents, int version) =>
        documents.Where(document =>
            document.XbrlFactsVersion < version
            && (
                document.XbrlFactsAttempts < Document.MaxXbrlFactsAttempts
                || document.XbrlFactsAttemptVersion < version
            )
            && document.XbrlStatus == XbrlCaptureStatus.Captured
            && (
                document.DocumentType == DocumentType.EsefAnnualReport
                || document.DocumentType == DocumentType.EsefReport
            )
        );

    private static void CollectMatches(
        List<Figure> figures,
        ILookup<(Guid IssuerId, string Accession), Guid> copiesByKey,
        ILookup<(Guid IssuerId, string Accession), DueMinorUnit> minorUnitsByKey,
        HashSet<Guid> earnings,
        HashSet<Guid> due
    )
    {
        foreach (
            var group in figures.GroupBy(
                figure =>
                    (
                        figure.EquityIssuerId,
                        figure.FinancialConceptId,
                        figure.Unit,
                        figure.PeriodStart,
                        figure.PeriodEnd
                    ),
                SeriesKeyComparer.Instance
            )
        )
        {
            var members = group.ToList();
            if (members.Count < 2)
                continue;

            foreach (var larger in members)
            {
                var key = (larger.EquityIssuerId, larger.AccessionNumber);
                var hasCopies = copiesByKey.Contains(key);
                var hasMinorUnits = minorUnitsByKey.Contains(key);
                if (!hasCopies && !hasMinorUnits)
                    continue;

                foreach (var smaller in members)
                {
                    if (smaller.Value == 0)
                        continue;

                    if (hasCopies && IsCopyScale(larger.Value, smaller.Value))
                    {
                        foreach (var id in copiesByKey[key])
                            due.Add(id);
                    }

                    if (hasMinorUnits && IsHundredfold(larger.Value, smaller.Value))
                    {
                        foreach (var document in minorUnitsByKey[key])
                        {
                            if (
                                document.BelowFirstMinorUnit
                                || document.IsInline
                                    && !string.Equals(
                                        larger.AccessionNumber,
                                        smaller.AccessionNumber,
                                        StringComparison.Ordinal
                                    )
                                    && earnings.Contains(larger.FinancialConceptId)
                                    && IsInlineMinorUnit(larger.Unit)
                            )
                                due.Add(document.Id);
                        }
                    }
                }
            }
        }
    }

    // The rule compares to the digit; a tenth either way only spares it the reports it cannot act on.
    private static bool IsCopyScale(decimal larger, decimal smaller)
    {
        var large = Math.Abs(larger);
        var small = Math.Abs(smaller);
        return WithinRange(large, small, 900, 1100)
            || WithinRange(large, small, 900_000, 1_100_000);
    }

    private static bool WithinRange(decimal larger, decimal smaller, int low, int high)
    {
        if (!TryMultiply(smaller, low, out var lower) || larger < lower)
            return false;
        return !TryMultiply(smaller, high, out var upper) || larger <= upper;
    }

    private static bool IsHundredfold(decimal larger, decimal smaller) =>
        TryMultiply(smaller, 100, out var scaled) && larger == scaled;

    private static bool TryMultiply(decimal value, int factor, out decimal product)
    {
        try
        {
            product = value * factor;
            return true;
        }
        catch (OverflowException)
        {
            product = default;
            return false;
        }
    }

    private static bool IsInlineMinorUnit(string unit) =>
        string.Equals(unit, "AUD/shares", StringComparison.Ordinal)
        || string.Equals(unit, "EUR/shares", StringComparison.Ordinal)
        || string.Equals(unit, "USD/shares", StringComparison.Ordinal);

    private sealed record DueCopy(Guid Id, Guid EquityIssuerId, string AccessionNumber);

    private sealed record DueMinorUnit(
        Guid Id,
        Guid EquityIssuerId,
        string AccessionNumber,
        bool BelowFirstMinorUnit,
        bool IsInline
    );

    private sealed record Figure(
        Guid EquityIssuerId,
        Guid FinancialConceptId,
        string Unit,
        DateOnly PeriodStart,
        DateOnly PeriodEnd,
        string AccessionNumber,
        decimal Value
    );

    private sealed class DocumentKeyComparer : IEqualityComparer<(Guid IssuerId, string Accession)>
    {
        public static readonly DocumentKeyComparer Instance = new();

        public bool Equals(
            (Guid IssuerId, string Accession) x,
            (Guid IssuerId, string Accession) y
        ) =>
            x.IssuerId == y.IssuerId
            && string.Equals(x.Accession, y.Accession, StringComparison.Ordinal);

        public int GetHashCode((Guid IssuerId, string Accession) obj) =>
            HashCode.Combine(
                obj.IssuerId,
                obj.Accession is null ? 0 : StringComparer.Ordinal.GetHashCode(obj.Accession)
            );
    }

    private sealed class SeriesKeyComparer
        : IEqualityComparer<(
            Guid IssuerId,
            Guid ConceptId,
            string Unit,
            DateOnly Start,
            DateOnly End
        )>
    {
        public static readonly SeriesKeyComparer Instance = new();

        public bool Equals(
            (Guid IssuerId, Guid ConceptId, string Unit, DateOnly Start, DateOnly End) x,
            (Guid IssuerId, Guid ConceptId, string Unit, DateOnly Start, DateOnly End) y
        ) =>
            x.IssuerId == y.IssuerId
            && x.ConceptId == y.ConceptId
            && string.Equals(x.Unit, y.Unit, StringComparison.Ordinal)
            && x.Start == y.Start
            && x.End == y.End;

        public int GetHashCode(
            (Guid IssuerId, Guid ConceptId, string Unit, DateOnly Start, DateOnly End) obj
        ) =>
            HashCode.Combine(
                obj.IssuerId,
                obj.ConceptId,
                obj.Unit is null ? 0 : StringComparer.Ordinal.GetHashCode(obj.Unit),
                obj.Start,
                obj.End
            );
    }
}
