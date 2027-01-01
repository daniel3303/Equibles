using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Core.Contracts;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Registrations;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Reads an issuer's operating reports of the last two years for a dividend on its common shares: a
/// common or ordinary share concept, a partnership's unit distribution, an IFRS total paid to the
/// owners, or the US total over every class when no preferred dividend is filed beside it, so a
/// company that pays only preferred dividends never counts. A US line counts only when the issuer's
/// own 12(b) registration names its symbol as common shares, so a preferred series or a unit is
/// never judged by its common shares' dividends.
/// </summary>
public class FiledDividendEvidence : IFiledDividendEvidence
{
    public const int YearsRead = 2;

    // Named for common or ordinary shares, or a partnership's units, in whichever class they state.
    private static readonly HashSet<(FactTaxonomy, string)> CommonShareConcepts =
    [
        (FactTaxonomy.UsGaap, "PaymentsOfDividendsCommonStock"),
        (FactTaxonomy.UsGaap, "CommonStockDividendsPerShareDeclared"),
        (FactTaxonomy.UsGaap, "CommonStockDividendsPerShareCashPaid"),
        (FactTaxonomy.UsGaap, "DividendsCommonStock"),
        (FactTaxonomy.UsGaap, "DividendsCommonStockCash"),
        (FactTaxonomy.UsGaap, "DistributionMadeToLimitedPartnerCashDistributionsPaid"),
        (FactTaxonomy.UsGaap, "DistributionMadeToLimitedPartnerDistributionsDeclaredPerUnit"),
        (FactTaxonomy.UsGaap, "DistributionMadeToLimitedPartnerDistributionsPaidPerUnit"),
        (FactTaxonomy.IfrsFull, "DividendsPaidOrdinaryShares"),
        (FactTaxonomy.IfrsFull, "DividendsPaidOrdinarySharesPerShare"),
        (FactTaxonomy.IfrsFull, "DividendsRecognisedAsDistributionsToOwnersPerShare"),
    ];

    // Totals paid to the entity's owners, read only undimensioned: a class member could be a preference share.
    private static readonly HashSet<(FactTaxonomy, string)> OwnerTotals =
    [
        (FactTaxonomy.IfrsFull, "DividendsPaidClassifiedAsFinancingActivities"),
        (
            FactTaxonomy.IfrsFull,
            "DividendsPaidToEquityHoldersOfParentClassifiedAsFinancingActivities"
        ),
        (FactTaxonomy.IfrsFull, "DividendsRecognisedAsDistributionsToOwnersOfParent"),
    ];

    // The dividends of the IFRS statement of changes in equity, which can all be a subsidiary's to its minorities.
    // Alone, consolidated or in one column of that statement, they prove neither a common dividend nor its absence.
    private static readonly (FactTaxonomy, string) EveryOwnersTotal = (
        FactTaxonomy.IfrsFull,
        "DividendsPaid"
    );

    private static readonly (FactTaxonomy, string) AllClassesTotal = (
        FactTaxonomy.UsGaap,
        "PaymentsOfDividends"
    );

    private static readonly HashSet<(FactTaxonomy, string)> PreferredConcepts =
    [
        (FactTaxonomy.UsGaap, "PreferredStockDividendsIncomeStatementImpact"),
        (FactTaxonomy.UsGaap, "DividendsPreferredStock"),
        (FactTaxonomy.UsGaap, "DividendsPreferredStockCash"),
        (FactTaxonomy.UsGaap, "PaymentsOfDividendsPreferredStockAndPreferenceStock"),
        (FactTaxonomy.UsGaap, "PreferredStockDividendsPerShareDeclared"),
    ];

    private static readonly List<string> Tags = CommonShareConcepts
        .Concat(OwnerTotals)
        .Concat(PreferredConcepts)
        .Append(AllClassesTotal)
        .Append(EveryOwnersTotal)
        .Select(concept => concept.Item2)
        .Distinct()
        .ToList();

    private readonly FinancialFactRepository _facts;
    private readonly IssuerSecurityRegistrationRepository _registrations;

    public FiledDividendEvidence(
        FinancialFactRepository facts,
        IssuerSecurityRegistrationRepository registrations
    )
    {
        _facts = facts;
        _registrations = registrations;
    }

    public async Task<FiledDividends> Read(
        Guid equityIssuerId,
        string usSymbol,
        DateOnly today,
        CancellationToken cancellationToken = default
    )
    {
        if (
            usSymbol != null
            && !await RegisteredAsCommonShares(equityIssuerId, usSymbol, cancellationToken)
        )
            return FiledDividends.Unknown;
        var since = today.AddYears(-YearsRead);
        // Only an operating company's own reports say whether it pays: a fund's or a registration
        // statement's facts would read as a company that files no dividend.
        var recent = _facts
            .GetByIssuerId(equityIssuerId)
            .Where(f =>
                f.PeriodEnd >= since
                && (
                    f.Form == DocumentType.TenK
                    || f.Form == DocumentType.TenKa
                    || f.Form == DocumentType.TenQ
                    || f.Form == DocumentType.TenQa
                    || f.Form == DocumentType.TwentyF
                    || f.Form == DocumentType.TwentyFa
                    || f.Form == DocumentType.FortyF
                    || f.Form == DocumentType.FortyFa
                    || f.Form == DocumentType.EsefAnnualReport
                    || f.Form == DocumentType.EsefReport
                )
            );
        if (!await recent.AnyAsync(cancellationToken))
            return FiledDividends.Unknown;
        var filed = await recent
            .Where(f =>
                f.Value != 0
                && Tags.Contains(f.FinancialConcept.Tag)
                && (
                    f.FinancialConcept.Taxonomy == FactTaxonomy.UsGaap
                    || f.FinancialConcept.Taxonomy == FactTaxonomy.IfrsFull
                )
            )
            .Select(f => new
            {
                f.FinancialConcept.Taxonomy,
                f.FinancialConcept.Tag,
                Consolidated = f.DimensionsKey == "",
            })
            .Distinct()
            .ToListAsync(cancellationToken);
        var concepts = filed.Select(fact => (fact.Taxonomy, fact.Tag)).ToHashSet();
        var consolidated = filed
            .Where(fact => fact.Consolidated)
            .Select(fact => (fact.Taxonomy, fact.Tag))
            .ToHashSet();
        var common =
            concepts.Overlaps(CommonShareConcepts)
            || consolidated.Overlaps(OwnerTotals)
            || consolidated.Contains(AllClassesTotal) && !concepts.Overlaps(PreferredConcepts);
        if (common)
            return FiledDividends.CommonDividendsFiled;
        return concepts.Contains(EveryOwnersTotal)
            ? FiledDividends.Unknown
            : FiledDividends.NoneFiled;
    }

    // Registration rows store the identity-normalized symbol, one row per issuer and symbol.
    private async Task<bool> RegisteredAsCommonShares(
        Guid equityIssuerId,
        string usSymbol,
        CancellationToken cancellationToken
    )
    {
        var identity = TickerNormalizer.NormalizeIdentity(usSymbol);
        if (identity == null)
            return false;
        var row = await _registrations
            .GetByIssuerId(equityIssuerId)
            .Where(row => row.TradingSymbol == identity)
            .Select(row => new { row.Id, row.Title })
            .FirstOrDefaultAsync(cancellationToken);
        if (row == null)
            return false;
        var isReadInFull =
            BareCommonTitle.Is(row.Title)
            && await _registrations
                .GetCommonTitlesReadInFull()
                .AnyAsync(proven => proven.Id == row.Id, cancellationToken)
            && !await _registrations.IsSharedSymbol(equityIssuerId, identity, cancellationToken);
        return StoredRegistrationTitle.Classify(row.Title, isReadInFull)
            == ListedSecurityType.CommonShares;
    }
}
