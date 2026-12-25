using Equibles.Core.AutoWiring;
using Equibles.CorporateActions.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Every issuer's dei:EntityCommonStockSharesOutstanding cover-page count as of a past date, in
/// one read: the count stated for the latest date on or before it, no older than
/// <see cref="MaximumAgeDays"/>. Where the latest date carries per-class counts on a class-of-stock
/// axis, their sum is the entity total and is flagged as such. The balance sheet of a newer report without
/// such a count stands in for it (<see cref="NewerReportShareCountReader"/>). A count whose report proves that
/// it is not the common stock of outside owners is corrected (<see cref="OutsideOwnersShareCount"/>).
/// </summary>
/// <remarks>
/// The as-of rule is the fact's own date (its PeriodEnd, the instant the cover page states), never
/// its fiscal stamp: a cover count is dated a few weeks after the period it reports. The count is
/// on the basis of that date; callers restate it across later splits from it. Unlike
/// <see cref="SharesOutstandingProvider"/>, which answers one issuer today, this answers a
/// quarter for all issuers and runs no collapse check, so callers label it an estimate.
/// </remarks>
[Service(ServiceLifetime.Scoped)]
public class SharesOutstandingAsOfReader
{
    /// <summary>A count stated more than about a year and a month before the date is stale.</summary>
    public const int MaximumAgeDays = 400;

    private const string SharesUnit = "shares";

    private static readonly DocumentType[] ForeignAnnualForms =
    [
        DocumentType.TwentyF,
        DocumentType.TwentyFa,
        DocumentType.FortyF,
        DocumentType.FortyFa,
    ];

    private readonly FinancialFactRepository _financialFactRepository;
    private readonly FinancialConceptRepository _financialConceptRepository;
    private readonly StockSplitRepository _stockSplitRepository;

    public SharesOutstandingAsOfReader(
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        StockSplitRepository stockSplitRepository
    )
    {
        _financialFactRepository = financialFactRepository;
        _financialConceptRepository = financialConceptRepository;
        _stockSplitRepository = stockSplitRepository;
    }

    /// <summary>
    /// Each issuer's count as of <paramref name="asOf"/>; an issuer with none is absent, and so is one whose count is
    /// unproven that day (<see cref="UnprovenShareCount"/>).
    /// </summary>
    public async Task<Dictionary<Guid, SharesOutstandingAsOf>> Read(
        DateOnly asOf,
        CancellationToken cancellationToken = default
    )
    {
        if (!FinancialConceptAliases.TryResolve("shares-outstanding", out var refs))
            return [];
        var tags = refs.Where(r => r.Taxonomy == FactTaxonomy.Dei).Select(r => r.Tag).ToList();
        if (tags.Count == 0)
            return [];
        var conceptIds = await _financialConceptRepository
            .GetMatching([FactTaxonomy.Dei], tags)
            .Select(concept => concept.Id)
            .ToListAsync(cancellationToken);
        if (conceptIds.Count == 0)
            return [];

        var earliest = asOf.AddDays(-MaximumAgeDays);
        var facts = await _financialFactRepository
            .GetAll()
            .Where(fact =>
                conceptIds.Contains(fact.FinancialConceptId)
                && fact.Unit == SharesUnit
                && fact.PeriodEnd <= asOf
                && fact.PeriodEnd > earliest
            )
            .Where(CurrentShareEvidenceDates.Eligible)
            .Select(fact => new FactRow
            {
                Id = fact.Id,
                IssuerId = fact.EquityIssuerId,
                Value = fact.Value,
                PeriodEnd = fact.PeriodEnd,
                FiledDate = fact.FiledDate,
                Form = fact.Form,
                AccessionNumber = fact.AccessionNumber,
                Consolidated = fact.DimensionsKey == "",
                DimensionsKey = fact.DimensionsKey,
            })
            .ToListAsync(cancellationToken);
        var dimensionalKeys = facts
            .Where(f => !f.Consolidated)
            .Select(f => f.DimensionsKey)
            .Distinct()
            .ToList();
        var members = _financialFactRepository.GetDimensionMembers();
        var classByKey = new Dictionary<string, (string Axis, string Member)>(
            StringComparer.Ordinal
        );
        foreach (var chunk in dimensionalKeys.Chunk(5_000))
        {
            var dimensions = await members
                .Where(dimension =>
                    chunk.Contains(dimension.DimensionSetKey)
                    && members.Count(other => other.DimensionSetKey == dimension.DimensionSetKey)
                        == 1
                    && SharesOutstandingProvider.ClassOfStockAxes.Contains(dimension.Axis)
                    && !ShareClassTotal.ExcludedMembers.Contains(dimension.Member)
                )
                .Select(dimension => new
                {
                    dimension.DimensionSetKey,
                    dimension.Axis,
                    dimension.Member,
                })
                .ToListAsync(cancellationToken);
            foreach (var dimension in dimensions)
                classByKey[dimension.DimensionSetKey] = (dimension.Axis, dimension.Member);
        }
        var classMembers = new Dictionary<Guid, (string Axis, string Member)>();
        foreach (var fact in facts.Where(f => !f.Consolidated))
            if (classByKey.TryGetValue(fact.DimensionsKey, out var classMember))
                classMembers[fact.Id] = classMember;
        var proven = await new NonCommonShareClassReader(
            _financialFactRepository,
            _financialConceptRepository
        ).Read(
            facts
                .Where(fact => classMembers.ContainsKey(fact.Id))
                .Select(fact => new NonCommonShareClassReader.ClassCount(
                    fact.Report,
                    classMembers[fact.Id].Member,
                    fact.Value
                )),
            cancellationToken
        );
        var notCommon = proven.InEveryReport(asOf);

        var counts = new Dictionary<Guid, SharesOutstandingAsOf>();
        var stated = new Dictionary<Guid, OutsideOwnersShareCountReader.CoverCount>();
        foreach (var issuer in facts.GroupBy(fact => fact.IssuerId))
            if (Pick(issuer.ToList(), classMembers, notCommon) is var (report, count))
            {
                counts[issuer.Key] = count;
                stated[issuer.Key] = new(report, count.AsOf, count.Shares);
            }
        var sheets = await new NewerReportShareCountReader(
            _financialFactRepository,
            _financialConceptRepository,
            _stockSplitRepository
        ).Read(
            stated.Values.Select(cover => new NewerReportShareCountReader.Question(cover, asOf)),
            notCommon,
            cancellationToken
        );
        foreach (var sheet in sheets.Values)
        {
            var issuerId = sheet.Count.Report.IssuerId;
            counts[issuerId] = new SharesOutstandingAsOf(
                (long)sheet.Count.Shares,
                sheet.Count.AsOf,
                sheet.SumsClasses,
                IsForeignForm: false
            );
            stated[issuerId] = sheet.Count;
        }
        var findings = await new OutsideOwnersShareCountReader(
            _financialFactRepository,
            _financialConceptRepository,
            _stockSplitRepository
        ).Read(stated.Values, notCommon, cancellationToken);
        foreach (var (cover, finding) in findings)
        {
            if (finding.Correction is not { } correction)
            {
                counts.Remove(cover.Report.IssuerId);
                continue;
            }
            var count = counts[cover.Report.IssuerId];
            counts[cover.Report.IssuerId] = count with
            {
                Shares = (long)correction.Shares,
                IsClassSum =
                    count.IsClassSum
                    || correction.Reason == ShareCountCorrectionReason.ClassLeftOut,
            };
        }
        return counts;
    }

    /// <summary>
    /// The latest-dated count: the consolidated fact of the latest filing for that date, or, when
    /// per-class counts are stated for a later date, their <see cref="ShareClassTotal"/> from one
    /// filing and one axis. A consolidated count for the same date is the entity figure itself.
    /// Null when nothing is stated; else the count with the report that states it.
    /// </summary>
    internal static (ShareReport Report, SharesOutstandingAsOf Count)? Pick(
        IReadOnlyList<FactRow> facts,
        IReadOnlyDictionary<Guid, (string Axis, string Member)> classMembers,
        NonCommonShareClasses notCommon = null
    )
    {
        notCommon ??= NonCommonShareClasses.None;
        bool IsCommon(FactRow fact) =>
            !notCommon.In(fact.Report).Contains(classMembers[fact.Id].Member);
        var consolidated = facts
            .Where(fact => fact.Consolidated && fact.Value > 0)
            .OrderByDescending(fact => fact.PeriodEnd)
            .ThenByDescending(fact => fact.FiledDate)
            .ThenByDescending(fact => fact.AccessionNumber, StringComparer.Ordinal)
            .FirstOrDefault();
        var classFacts = facts.Where(fact => classMembers.ContainsKey(fact.Id)).ToList();
        var latestClass = classFacts
            .Where(IsCommon)
            .OrderByDescending(fact => fact.PeriodEnd)
            .ThenByDescending(fact => fact.FiledDate)
            .ThenByDescending(fact => fact.AccessionNumber, StringComparer.Ordinal)
            .FirstOrDefault();
        if (
            latestClass != null
            && (consolidated == null || latestClass.PeriodEnd > consolidated.PeriodEnd)
        )
        {
            var axis = classMembers[latestClass.Id].Axis;
            var axisFacts = classFacts
                .Where(fact =>
                    fact.AccessionNumber == latestClass.AccessionNumber
                    && classMembers[fact.Id].Axis == axis
                )
                .ToList();
            var total = ShareClassTotal.StatesEveryClassAt(
                axisFacts
                    .Where(IsCommon)
                    .Select(fact => (classMembers[fact.Id].Member, fact.PeriodEnd)),
                latestClass.PeriodEnd
            )
                ? ShareClassTotal.Of(
                    axisFacts
                        .Where(fact => fact.PeriodEnd == latestClass.PeriodEnd)
                        .Select(fact => (classMembers[fact.Id].Member, fact.Value)),
                    notCommon.In(latestClass.Report)
                )
                : null;
            if (total > 0 && total <= long.MaxValue)
                return (
                    latestClass.Report,
                    new SharesOutstandingAsOf(
                        (long)total,
                        latestClass.PeriodEnd,
                        true,
                        ForeignAnnualForms.Contains(latestClass.Form)
                    )
                );
        }
        if (consolidated == null || consolidated.Value > long.MaxValue)
            return null;
        return (
            consolidated.Report,
            new SharesOutstandingAsOf(
                (long)consolidated.Value,
                consolidated.PeriodEnd,
                false,
                ForeignAnnualForms.Contains(consolidated.Form)
            )
        );
    }

    internal sealed class FactRow
    {
        public Guid Id { get; init; }
        public Guid IssuerId { get; init; }
        public decimal Value { get; init; }
        public DateOnly PeriodEnd { get; init; }
        public DateOnly FiledDate { get; init; }
        public DocumentType Form { get; init; }
        public string AccessionNumber { get; init; }
        public bool Consolidated { get; init; }
        public string DimensionsKey { get; init; }

        public ShareReport Report => new(IssuerId, FiledDate, Form);
    }
}

/// <summary>
/// An issuer's filed common share count as of a date, on the basis of <see cref="AsOf"/>.
/// <see cref="IsClassSum"/> marks a sum of per-class counts (the entity total across classes);
/// <see cref="IsForeignForm"/> marks a count from a 20-F or 40-F, stated in ordinary shares.
/// </summary>
public sealed record SharesOutstandingAsOf(
    long Shares,
    DateOnly AsOf,
    bool IsClassSum,
    bool IsForeignForm
);
