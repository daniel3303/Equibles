using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.Sec.BusinessLogic;

/// <summary>
/// Fiscal year-end common-share figures keyed by the filing's own accession. A missing key
/// means the report cannot be attributed, while a null amount means it was not stated.
/// </summary>
[Service(ServiceLifetime.Scoped)]
public class NCenPerShareReader(
    NCenFilingRepository filings,
    FundSeriesRepository series,
    EquityIssuerRepository issuers,
    IssuerSecurityRegistrationRepository registrations
)
{
    /// <summary>Use the ticker asked for, including when another listing presents the issuer.</summary>
    public Task<Dictionary<string, NCenPerShareValues>> GetForListing(
        Guid issuerId,
        string ticker,
        IReadOnlyCollection<string> accessionNumbers,
        CancellationToken cancellationToken = default
    ) => ReadListing(issuerId, ticker, null, accessionNumbers, cancellationToken);

    /// <summary>Resolve the original directory identifier, preserving any listing it names.</summary>
    public async Task<Dictionary<string, NCenPerShareValues>> GetForFund(
        Guid issuerId,
        string identifier,
        IReadOnlyCollection<string> accessionNumbers,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrWhiteSpace(identifier))
            return [];

        var matches = await series
            .ResolveIdentifier(identifier)
            .Take(2)
            .ToListAsync(cancellationToken);
        if (matches.Count != 1 || matches[0].EquityIssuerId != issuerId)
            return [];

        var profile = matches[0];
        var key = identifier.Trim();
        var profileKey =
            key.Equals(profile.Slug, StringComparison.OrdinalIgnoreCase)
            || key.Equals(profile.SeriesId, StringComparison.OrdinalIgnoreCase);
        if (!profileKey || await UsLines(key).AnyAsync(cancellationToken))
            return await ReadListing(issuerId, key, profile, accessionNumbers, cancellationToken);

        return await ReadProfile(issuerId, profile, accessionNumbers, cancellationToken);
    }

    private async Task<Dictionary<string, NCenPerShareValues>> ReadListing(
        Guid issuerId,
        string ticker,
        FundSeries expected,
        IReadOnlyCollection<string> accessionNumbers,
        CancellationToken cancellationToken
    )
    {
        var requested = await UsLines(ticker)
            .Select(line => new
            {
                line.Id,
                line.Security.EquityIssuerId,
                line.Ticker,
            })
            .Take(2)
            .ToListAsync(cancellationToken);
        if (
            requested.Count != 1
            || requested[0].EquityIssuerId != issuerId
            || !await IsOnlyCommonSecurity(issuerId, requested[0].Id, cancellationToken)
        )
            return [];

        var symbol = TickerNormalizer.NormalizeDashListed(requested[0].Ticker);
        var profile = await series
            .ResolveListedClassTicker(symbol, issuerId)
            .SingleOrDefaultAsync(cancellationToken);

        // A failed resolution can mean competing class claims or a claim by another issuer.
        // Neither is evidence that this is a standalone fund.
        var profileId = profile?.Id;
        if (
            await series
                .GetAll()
                .AnyAsync(
                    fund => fund.ClassTickers.Contains(symbol) && fund.Id != profileId,
                    cancellationToken
                )
            || expected != null
                && expected.Id != profileId
                && (profile != null || expected.SeriesId != "")
        )
            return [];

        return await ReadProfile(issuerId, profile, accessionNumbers, cancellationToken);
    }

    private IQueryable<EquityListing> UsLines(string ticker)
    {
        var literal = TickerNormalizer.NormalizeListed(ticker);
        var dashed = TickerNormalizer.NormalizeDashListed(ticker);
        return issuers
            .GetListings()
            .Where(line =>
                line.Active
                && line.MarketCountryCode == "US"
                && (line.Ticker == literal || line.Ticker == dashed)
            );
    }

    private async Task<bool> IsOnlyCommonSecurity(
        Guid issuerId,
        Guid listingId,
        CancellationToken cancellationToken
    )
    {
        var lines = await issuers
            .GetListings()
            .Where(line =>
                line.Active
                && line.Security.EquityIssuerId == issuerId
                && line.MarketCountryCode == "US"
            )
            .Select(line => new
            {
                line.Id,
                line.Ticker,
                line.EquitySecurityId,
                line.Security.SecurityType,
                line.Security.RegistrationType,
                line.Security.RegistrationTitle,
            })
            .ToListAsync(cancellationToken);
        var titles = await registrations
            .GetByIssuerId(issuerId)
            .Select(row => new { row.TradingSymbol, row.Title })
            .ToDictionaryAsync(row => row.TradingSymbol, row => row.Title, cancellationToken);

        // RegistrationType is copied to the presented security. Only the exact filed symbol
        // can affirm a class, and separator folding must not lend that proof to a sibling.
        var symbols = lines.ToLookup(line => TickerNormalizer.NormalizeIdentity(line.Ticker));
        var common = new HashSet<Guid>();
        var eligible = false;
        foreach (var line in lines)
        {
            var symbol = TickerNormalizer.NormalizeIdentity(line.Ticker);
            if (
                symbol == null
                || ContradictsCommon(line.RegistrationType)
                || ContradictsCommon(ListedSecurityClassifier.Classify(line.RegistrationTitle))
            )
                continue;

            var type = ListedSecurityClassifier.Classify(titles.GetValueOrDefault(symbol));
            if (
                ContradictsCommon(type)
                || symbols[symbol].Any(other => other.EquitySecurityId != line.EquitySecurityId)
            )
                continue;

            if (
                line.SecurityType == EquitySecurityKind.ClosedEndFund
                || line.SecurityType
                    is EquitySecurityKind.OrdinaryShare
                        or EquitySecurityKind.Unknown
                    && type == ListedSecurityType.CommonShares
            )
            {
                common.Add(line.EquitySecurityId);
                eligible |= line.Id == listingId;
            }
        }
        return eligible && common.Count == 1;
    }

    private static bool ContradictsCommon(ListedSecurityType type) =>
        type is not (ListedSecurityType.Unknown or ListedSecurityType.CommonShares);

    private async Task<Dictionary<string, NCenPerShareValues>> ReadProfile(
        Guid issuerId,
        FundSeries profile,
        IReadOnlyCollection<string> accessionNumbers,
        CancellationToken cancellationToken
    )
    {
        var issuer = await issuers
            .GetAll()
            .Where(owner => owner.Id == issuerId)
            .Select(owner => new { owner.Cik, owner.SecondaryCiks })
            .SingleOrDefaultAsync(cancellationToken);
        if (issuer == null)
            return [];

        // Projection bypasses the entity's getter for a database NULL secondary CIK list.
        var ciks = (issuer.SecondaryCiks ?? [])
            .Append(issuer.Cik)
            .Select(CikNormalizer.Canonicalize)
            .Where(cik => cik != null)
            .ToHashSet(StringComparer.Ordinal);
        if (ciks.Count == 0)
            return [];

        if (profile != null && profile.EquityIssuerId == null)
        {
            // A class from the SEC directory may identify a trust outside the tracked issuer feed.
            var registrant = CikNormalizer.Canonicalize(profile.RegistrantCik);
            if (!ciks.Contains(registrant))
                return [];
            ciks = [registrant];
        }

        var reports = filings
            .GetByIssuerId(issuerId)
            .Where(filing =>
                filing.ReportEndingPeriod != default
                && accessionNumbers.Contains(filing.AccessionNumber)
            );
        IQueryable<NCenFundReport> funds;
        if (profile != null && profile.SeriesId != "")
        {
            var seriesId = profile.SeriesId;
            if (string.IsNullOrWhiteSpace(seriesId))
                return [];
            funds = filings.ReportedFunds(reports).Where(fund => fund.SeriesId == seriesId);
        }
        else
        {
            // An empty directory id represents a standalone fund only for an unambiguous owner.
            var owned = await series
                .GetAll()
                .Where(fund => fund.EquityIssuerId == issuerId)
                .Select(fund => new { fund.Id, fund.SeriesId })
                .Take(2)
                .ToListAsync(cancellationToken);
            if (
                owned.Count > 1
                || owned.Any(fund => fund.SeriesId != "")
                || profile != null && owned.SingleOrDefault()?.Id != profile.Id
            )
                return [];

            // The quarterly registrant type can disagree with the primary XML. The latter identifies N-2.
            funds = filings
                .ReportedFunds(reports.Where(filing => filing.InvestmentCompanyType == "N-2"))
                .Where(fund =>
                    fund.SeriesId == null
                    && fund.RegistrantReport.Funds.Count == 1
                    && (fund.RegistrantReport.TotalSeries ?? 0) <= 1
                );
        }

        var rows = await funds
            .Select(fund => new
            {
                fund.AccessionNumber,
                fund.RegistrantCik,
                ReportCik = fund.RegistrantReport.RegistrantCik,
                fund.NavPerShare,
                fund.MarketPricePerShare,
            })
            .ToListAsync(cancellationToken);
        var values = new Dictionary<string, NCenPerShareValues>(StringComparer.Ordinal);
        foreach (var group in rows.GroupBy(row => row.AccessionNumber))
        {
            if (group.Count() != 1)
                continue;
            var row = group.Single();
            var cik = CikNormalizer.Canonicalize(row.ReportCik);
            if (ciks.Contains(cik) && CikNormalizer.Canonicalize(row.RegistrantCik) == cik)
                values.Add(
                    group.Key,
                    new NCenPerShareValues(row.NavPerShare, row.MarketPricePerShare)
                );
        }
        return values;
    }
}
