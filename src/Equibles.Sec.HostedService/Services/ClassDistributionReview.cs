using System.Diagnostics.Metrics;
using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Core.Configuration;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Prices.Repositories;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Registrations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

[Service]
public class ClassDistributionReview(
    EquiblesFinancialDbContext dbContext,
    CashDividendRepository dividends,
    EquityIssuerRepository issuers,
    EquityListingRepository listings,
    EquityDailyStockPriceRepository prices,
    StockSplitRepository splits,
    ClassDistributionFilings filings,
    IOptions<WorkerOptions> options,
    ILogger<ClassDistributionReview> logger
)
{
    internal const int BatchSize = 8;
    private static readonly Meter Meter = new("Equibles.Sec");
    private static readonly Counter<long> TitleDeferrals = Meter.CreateCounter<long>(
        "equibles.class_distribution.bare_common.deferrals"
    );

    // An unresolved event stays eligible. Continue beyond it on the next pass.
    public async Task<Guid?> Run(Guid? after, CancellationToken token)
    {
        var candidates = await Candidates(after, null, token);
        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (
                candidate.ShareCount is not { } count
                || CikNormalizer.Validate(candidate.Cik) == null
            )
                continue;

            try
            {
                var report = await filings.Read(
                    candidate.IssuerId,
                    candidate.Cik,
                    candidate.ExDate,
                    token
                );
                if (
                    report != null
                    && ClassDistributionEvidence.Confirms(
                        report.Text,
                        candidate.ExDate,
                        count,
                        FiledClassTitle.Letter(candidate.NewTitle)
                    )
                )
                    await Apply(candidate, report, token);
            }
            catch (Exception ex)
                when (ex is HttpRequestException or IOException or TaskCanceledException
                    && !token.IsCancellationRequested
                )
            {
                logger.LogWarning(
                    ex,
                    "Could not read the class distribution filing for dividend {Id}",
                    candidate.Id
                );
            }
        }
        return candidates.Count == BatchSize ? candidates[^1].Id : null;
    }

    private IQueryable<CashDividend> Unconfirmed() =>
        dividends
            .GetAll()
            .Where(row =>
                row.Source == CashDividendSource.ChartFeed
                && row.Currency == "USD"
                && row.AmountPerShare > 0
                && row.EquityListingId != null
                && row.Kinds == CashDividendKinds.None
                && row.InKindPerShare == null
                && row.ReturnOfCapitalPerShare == null
                && row.SecondSourceAmountPerShare == null
                && row.PaymentDate == null
                && row.RecordDate == null
                && row.SupersededPriceExDate == null
                && row.ConvertedFromCurrency == null
                && row.ConvertedFromAmountPerShare == null
                && row.ConversionRate == null
                && row.ConversionRateDate == null
                && row.PriceAdjustmentUnservedTime == null
                && row.PriceAdjustmentAppliedTime != null
                && row.PriceAdjustmentAppliedAmountPerShare == row.AmountPerShare
            );

    // Keep every ordinary line in the third-line veto. Only the pair we act on needs affirmative
    // proof. Read bounded pages so a run of unproven pairs cannot take up the batch.
    private async Task<List<Candidate>> Candidates(Guid? after, Guid? id, CancellationToken token)
    {
        const int pageSize = 4 * BatchSize;
        var selected = new List<Candidate>();
        while (true)
        {
            var page = await CandidatePairs(after, id).Take(pageSize).ToListAsync(token);
            var matches = await BareCommonTitle.MatchSecurities(
                dbContext,
                page.Where(pair => pair.OriginalNeedsProof || pair.NewNeedsProof)
                    .Select(pair => pair.IssuerId)
                    .Distinct()
                    .ToList(),
                token
            );
            foreach (var pair in page)
            {
                // Count a dividend only at the first failing leg. Only a pair that passed this
                // check can reach the locked recheck, where its symbol may have been retired.
                var match = pair.OriginalNeedsProof
                    ? matches.GetValueOrDefault((pair.IssuerId, pair.OriginalSecurityId))
                    : BareCommonTitleMatch.Active;
                if (match == BareCommonTitleMatch.Active && pair.NewNeedsProof)
                    match = matches.GetValueOrDefault((pair.IssuerId, pair.NewSecurityId));
                if (match != BareCommonTitleMatch.Active)
                {
                    TitleDeferrals.Add(
                        1,
                        new KeyValuePair<string, object>("reason", match.ToString())
                    );
                    continue;
                }

                selected.Add(pair);
                if (selected.Count == BatchSize)
                    return selected;
            }
            if (page.Count < pageSize)
                return selected;
            after = page[^1].Id;
        }
    }

    private IQueryable<Candidate> CandidatePairs(Guid? after, Guid? id)
    {
        var ordinary = listings
            .GetAll()
            .Where(line =>
                line.MarketCountryCode == "US"
                && (line.TradingCurrency == null || line.TradingCurrency == "USD")
                && (line.QuoteUnitMultiplier == null || line.QuoteUnitMultiplier == 1m)
                && !line.WasReferenceListed
            )
            .Where(line =>
                line.Security.SecurityType == EquitySecurityKind.OrdinaryShare
                || (
                    line.Security.SecurityType == EquitySecurityKind.Unknown
                    && line.Security.RegistrationType == ListedSecurityType.CommonShares
                )
            )
            .Where(line =>
                line.Security.RegistrationType == ListedSecurityType.Unknown
                || line.Security.RegistrationType == ListedSecurityType.CommonShares
            );
        var traded = prices.GetAllSeries().Where(bar => bar.Volume > 0);
        var refused = dividends.GetRefusals();
        var splitRows = splits.GetAll();
        var rows = Unconfirmed();
        if (options.Value.TickersToSync is { Count: > 0 } selected)
        {
            var allowed = issuers.GetUsByTickers(selected).Select(issuer => issuer.Id);
            rows = rows.Where(row => allowed.Contains(row.EquityIssuerId));
        }
        if (after is Guid cursor)
            rows = rows.Where(row => row.Id.CompareTo(cursor) > 0);
        if (id is Guid dividendId)
            rows = rows.Where(row => row.Id == dividendId);

        // Project the outer listing inside each price probe, as in GetNewestTraded. Otherwise EF can
        // number the whole history instead of looking up a single bar in the listing/date index.
        return (
            from original in ordinary
            join issued in ordinary
                on original.Security.EquityIssuerId equals issued.Security.EquityIssuerId
            where
                original.EquitySecurityId != issued.EquitySecurityId
                && !ordinary.Any(other =>
                    other.Security.EquityIssuerId == original.Security.EquityIssuerId
                    && other.Id != original.Id
                    && other.Id != issued.Id
                )
            from first in traded
                .Where(bar => bar.EquityListingId == issued.Id)
                .OrderBy(bar => bar.Date)
                .Select(bar => new
                {
                    ListingId = issued.Id,
                    bar.Date,
                    bar.Open,
                    bar.Close,
                })
                .Take(1)
            from row in rows.Where(row =>
                row.EquityListingId == original.Id && row.ExDate == first.Date
            )
            where
                row.EquityIssuerId == original.Security.EquityIssuerId
                && row.Issuer.Cik != null
                && first.Open > 0
                && first.Close > 0
                && !issued.Security.Listings.Any(line =>
                    line.Id != issued.Id
                    && traded.Any(bar => bar.EquityListingId == line.Id && bar.Date < row.ExDate)
                )
                && !refused.Any(r => r.EquityListingId == original.Id && r.ExDate == row.ExDate)
                && !splitRows.Any(s =>
                    s.EquityIssuerId == row.EquityIssuerId && s.EffectiveDate == row.ExDate
                )
            from before in traded
                .Where(bar =>
                    bar.EquityListingId == original.Id
                    && bar.Date < row.ExDate
                    && bar.Date
                        >= row.ExDate.AddDays(-CashDividendRepository.PriceWitnessWindowDays)
                )
                .OrderByDescending(bar => bar.Date)
                .Select(bar => new { ListingId = original.Id, bar.Close })
                .Take(1)
            from current in traded.Where(bar =>
                bar.EquityListingId == original.Id && bar.Date == row.ExDate
            )
            where before.Close > 0 && current.Close > 0
            orderby row.Id
            select new Candidate(
                row.Id,
                row.EquityIssuerId,
                row.Issuer.Cik,
                before.ListingId,
                first.ListingId,
                original.EquitySecurityId,
                issued.EquitySecurityId,
                original.Security.SecurityType,
                issued.Security.SecurityType,
                original.Security.RegistrationTitle,
                issued.Security.RegistrationTitle,
                row.ExDate,
                row.AmountPerShare,
                before.Close,
                current.Close,
                first.Open.Value,
                first.Close
            )
        );
    }

    private async Task Apply(
        Candidate candidate,
        ClassDistributionFilings.Report report,
        CancellationToken token
    )
    {
        // Never hold the capture locks over EDGAR. Re-read the event, both lines and the evidence after acquiring them.
        await using var transaction = await issuers.BeginDirectoryIdentityHold(
            candidate.IssuerId,
            token
        );
        if (
            (await Candidates(null, candidate.Id, token)).SingleOrDefault() != candidate
            || !await filings.StillCurrent(candidate.IssuerId, candidate.ExDate, report, token)
        )
            return;

        var changed = await Unconfirmed()
            .Where(row =>
                row.Id == candidate.Id
                && row.EquityIssuerId == candidate.IssuerId
                && row.EquityListingId == candidate.OriginalId
                && row.ExDate == candidate.ExDate
                && row.AmountPerShare == candidate.Amount
            )
            .ExecuteUpdateAsync(
                set =>
                    set.SetProperty(row => row.Kinds, CashDividendKinds.DistributionInShares)
                        .SetProperty(row => row.ReturnOfCapitalPerShare, 0m)
                        .SetProperty(row => row.InKindPerShare, row => row.AmountPerShare),
                token
            );
        await transaction.CommitAsync(token);
        if (changed > 0)
            logger.LogInformation(
                "Classified dividend {Id} as shares from filing {Accession}",
                candidate.Id,
                report.Accession
            );
    }

    private sealed record Candidate(
        Guid Id,
        Guid IssuerId,
        string Cik,
        Guid OriginalId,
        Guid NewId,
        Guid OriginalSecurityId,
        Guid NewSecurityId,
        EquitySecurityKind OriginalKind,
        EquitySecurityKind NewKind,
        string OriginalTitle,
        string NewTitle,
        DateOnly ExDate,
        decimal Amount,
        decimal Before,
        decimal After,
        decimal Open,
        decimal Close
    )
    {
        public bool OriginalNeedsProof =>
            OriginalKind == EquitySecurityKind.Unknown && BareCommonTitle.Is(OriginalTitle);
        public bool NewNeedsProof =>
            NewKind == EquitySecurityKind.Unknown && BareCommonTitle.Is(NewTitle);

        // Allow intraday movement, but only near a whole-share ratio and a matching drop on the original line.
        public int? ShareCount
        {
            get
            {
                if (
                    FiledClassTitle.Letter(OriginalTitle) != ""
                    || ListedSecurityClassifier.IsAmericanDepositary(OriginalTitle)
                    || ListedSecurityClassifier.IsAmericanDepositary(NewTitle)
                    || Amount >= Before
                    || Math.Abs(Before - After - Amount) > Amount * 0.05m
                )
                    return null;
                var count = Math.Round(Amount / Open);
                return
                    count is >= 1 and <= 3
                    && Math.Abs(count * Open - Amount) <= Amount * 0.05m
                    && Math.Abs(count * Close - Amount) <= Amount * 0.10m
                    ? (int)count
                    : null;
            }
        }
    }
}
