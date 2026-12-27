using System.Security.Cryptography;
using System.Text;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Models;
using Equibles.Holdings.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Registrations;
using Equibles.Sec.Repositories;
using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Converges stored position listing labels onto the issuer's current identity after its
/// presentation listing or CUSIP claims change.
/// </summary>
/// <remarks>
/// Replays keep a stored row's label, so this pass is what stops one security living under two
/// keys; the invariants are in the holdings-13f-lane skill.
/// </remarks>
[Service]
public class HoldingLabelConvergenceService
{
    /// <summary>
    /// Issuers whose stored labels are read per statement. A multi-class issuer holds hundreds of
    /// thousands of rows, so a small batch keeps each heap read to a few seconds.
    /// </summary>
    internal const int IssuerBatchSize = 50;

    // One issuer can hold 16,000 rows to relabel, and one cut short is rolled back and tried again every cycle.
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromMinutes(10);

    internal sealed class CandidateIssuer
    {
        public Guid Id { get; init; }
        public string Cik { get; init; }
        public string PresentationTicker { get; init; }

        /// <summary>
        /// The presentation carries a CUSIP of its own. Without one, a primary row under another
        /// CUSIP may be the same security renamed onto a new listing, not a different class.
        /// </summary>
        public bool PresentationIdentified { get; init; }

        /// <summary>
        /// US tickers still trading. A retired listing holding a CUSIP is often the same
        /// security before a rename or a reverse split, so history never moves onto one.
        /// </summary>
        public List<string> LiveTickers { get; init; } = [];

        /// <summary>Every US ticker of the issuer, trading or retired.</summary>
        public List<string> UsTickers { get; init; } = [];

        /// <summary>
        /// Non-presentation tickers no CUSIP resolves to any more, so rows stored under them carry a
        /// CUSIP that was moved to another class; set by <see cref="MarkVacatedTickers"/>.
        /// </summary>
        public List<string> VacatedTickers { get; set; } = [];

        /// <summary>Retired US tickers on the issuer's other securities.</summary>
        public List<string> RetiredSiblingTickers { get; init; } = [];

        /// <summary>The fails archive's CUSIP evidence for each retired ticker of the issuer.</summary>
        public List<RetiredCusipStatement> RetiredCusipStatements { get; init; } = [];

        /// <summary>
        /// "TICKER|CUSIP" pairs a primary row may move onto: a retired sibling co-registered with the
        /// presentation on one 12(b) cover page, under a CUSIP stated for that exact ticker, and a
        /// number the handover rule refused as another class (<see cref="AdmitRefusedHandovers"/>).
        /// </summary>
        public List<string> AdmittedRetiredCusips { get; set; } = [];

        /// <summary>
        /// Retired tickers a series of the issuer that has ended carried, where that series did
        /// not carry the presentation's: distinct SEC series are distinct securities, so the
        /// fund's history moves onto its own retired listing once another fund presents the issuer.
        /// </summary>
        public List<string> EndedSeriesTickers { get; set; } = [];

        /// <summary>
        /// The last report of the ended series behind each of <see cref="EndedSeriesTickers"/>;
        /// positions dated more than a quarter later belong to whatever fund holds the CUSIP now.
        /// </summary>
        public Dictionary<string, DateOnly> EndedSeriesLastReports { get; set; } =
            new(StringComparer.Ordinal);
    }

    /// <summary>
    /// The tickers every ended series (<see cref="EndedFundSeries"/>) carried, by the issuer owning
    /// its fund-directory row or, for a ticker only its annual report lists, by its registrant CIK.
    /// </summary>
    internal sealed class EndedSeriesCarriers
    {
        private readonly ILookup<Guid, EndedSeriesTicker> _byIssuer;
        private readonly ILookup<string, EndedSeriesTicker> _byCik;

        public EndedSeriesCarriers(IEnumerable<EndedSeriesTicker> tickers)
        {
            var rows = tickers.ToList();
            _byIssuer = rows.Where(row => row.EquityIssuerId != null)
                .ToLookup(row => row.EquityIssuerId.Value);
            _byCik = rows.Where(row =>
                    row.EquityIssuerId == null && CikOf(row.RegistrantCik) != null
                )
                .ToLookup(row => CikOf(row.RegistrantCik), StringComparer.Ordinal);
        }

        public IEnumerable<EndedSeriesTicker> Of(CandidateIssuer issuer) =>
            _byIssuer[issuer.Id].Concat(CikOf(issuer.Cik) is { } cik ? _byCik[cik] : []);

        private static string CikOf(string cik) =>
            string.IsNullOrWhiteSpace(cik) ? null
            : cik.Trim().TrimStart('0') is { Length: > 0 } trimmed ? trimmed
            : null;
    }

    internal static async Task<EndedSeriesCarriers> LoadEndedSeriesCarriers(
        EquiblesFinancialDbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        var ended = await EndedFundSeries.Load(dbContext, cancellationToken);
        return new EndedSeriesCarriers(
            await EndedFundSeries.LoadTickers(dbContext, ended, cancellationToken)
        );
    }

    internal sealed class RetiredCusipStatement
    {
        public string Ticker { get; init; }
        public string Cusip { get; init; }
        public List<string> Candidates { get; init; } = [];
    }

    internal sealed class StoredLabel
    {
        public Guid EquityIssuerId { get; init; }
        public string Cusip { get; init; }
        public string ListedTicker { get; init; }
        public int Count { get; init; }

        /// <summary>The newest report date among the label's positions.</summary>
        public DateOnly Newest { get; init; }
    }

    /// <summary>
    /// A move onto an ended series' retired class that the pass refuses: positions dated more than a
    /// quarter after the series' last report cannot be that fund's.
    /// </summary>
    internal sealed record HeldMove(
        Guid EquityIssuerId,
        string Cusip,
        string Ticker,
        int Count,
        DateOnly Newest,
        DateOnly LastReport
    );

    internal sealed record Relabel(
        Guid EquityIssuerId,
        string Cusip,
        string FromTicker,
        string ToTicker,
        int Count
    );

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<HoldingLabelConvergenceService> _logger;

    public HoldingLabelConvergenceService(
        IServiceScopeFactory scopeFactory,
        ILogger<HoldingLabelConvergenceService> logger
    )
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    // Only an issuer with a second US listing, a listing claim or a retained CUSIP-bearing
    // security can have written a sibling label, so every other issuer is never scanned.
    internal static IQueryable<CandidateIssuer> BuildCandidateQuery(
        EquiblesFinancialDbContext dbContext
    ) =>
        dbContext
            .Set<EquityIssuer>()
            .Where(issuer =>
                issuer.Presentation != null
                && (
                    dbContext
                        .Set<EquityListingCusipEvidence>()
                        .Any(evidence => evidence.EquityIssuerId == issuer.Id)
                    || issuer
                        .Securities.SelectMany(security => security.Listings)
                        .Count(listing => listing.MarketCountryCode == "US") > 1
                    || issuer.Securities.Any(security =>
                        security.Cusip != null
                        && security.Id != UsEquityDirectory.MainLine(issuer).EquitySecurityId
                    )
                )
            )
            .OrderBy(issuer => issuer.Id)
            .Select(issuer => new CandidateIssuer
            {
                Id = issuer.Id,
                Cik = issuer.Cik,
                PresentationTicker = UsEquityDirectory.MainLine(issuer).Ticker,
                PresentationIdentified =
                    UsEquityDirectory.MainLine(issuer).Security.Cusip != null
                    || dbContext
                        .Set<EquityListingCusipEvidence>()
                        .Any(evidence =>
                            evidence.EquityIssuerId == issuer.Id
                            && evidence.ListedTicker == UsEquityDirectory.MainLine(issuer).Ticker
                        ),
                LiveTickers = issuer
                    .Securities.SelectMany(security => security.Listings)
                    .Where(listing =>
                        listing.MarketCountryCode == "US"
                        && listing.Active
                        && listing.DelistedOn == null
                    )
                    .Select(listing => listing.Ticker)
                    .ToList(),
                UsTickers = issuer
                    .Securities.SelectMany(security => security.Listings)
                    .Where(listing => listing.MarketCountryCode == "US")
                    .Select(listing => listing.Ticker)
                    .ToList(),
                RetiredSiblingTickers = issuer
                    .Securities.Where(security =>
                        security.Id != UsEquityDirectory.MainLine(issuer).EquitySecurityId
                    )
                    .SelectMany(security => security.Listings)
                    .Where(listing =>
                        listing.MarketCountryCode == "US"
                        && (!listing.Active || listing.DelistedOn != null)
                    )
                    .Select(listing => listing.Ticker)
                    .ToList(),
                RetiredCusipStatements = dbContext
                    .Set<EquityListingRetirementEvidence>()
                    .Where(evidence => evidence.EquityIssuerId == issuer.Id)
                    .Select(evidence => new RetiredCusipStatement
                    {
                        Ticker = evidence.ListedTicker,
                        Cusip = evidence.Cusip,
                        Candidates = evidence.HistoricalCusipBackfillCandidates,
                    })
                    .ToList(),
            });

    // Co-registration proves a distinct class, never a renamed predecessor, and the archive's own
    // statement for that ticker proves the CUSIP is the retired class's rather than one it wrongly holds.
    internal static void AdmitRetiredSiblings(
        CandidateIssuer issuer,
        IReadOnlyCollection<(string Symbol, string Accession)> registrations
    ) =>
        issuer.AdmittedRetiredCusips = issuer
            .RetiredSiblingTickers.Where(ticker =>
                !issuer.LiveTickers.Contains(ticker, StringComparer.Ordinal)
                && CoverPageRegistration.RegisteredTogether(
                    registrations,
                    issuer.PresentationTicker,
                    ticker
                )
            )
            .SelectMany(ticker =>
                issuer
                    .RetiredCusipStatements.Where(statement =>
                        string.Equals(statement.Ticker, ticker, StringComparison.OrdinalIgnoreCase)
                    )
                    .Select(statement =>
                        statement.Cusip
                        ?? (statement.Candidates.Count == 1 ? statement.Candidates[0] : null)
                    )
                    .Where(cusip => cusip != null)
                    .Select(cusip => RetiredCusipKey(ticker, cusip))
            )
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

    // The refusals that say the number is another class of the issuer. The others say only that nothing
    // proves it the main share's, or that it may be another issuer's.
    private static readonly CusipHandoverReason?[] AnotherClass =
    [
        CusipHandoverReason.OldNotCommon,
        CusipHandoverReason.MainNotCommon,
        CusipHandoverReason.SameCoverPage,
        CusipHandoverReason.SiblingIsMain,
        CusipHandoverReason.TradedTogether,
    ];

    // The refused pairs of every issuer, or of one. A number that reads as another security's is left
    // out: its rows wait for its owner, not for a label here.
    internal static async Task<ILookup<Guid, (string Ticker, string Cusip)>> LoadRefusedHandovers(
        EquiblesFinancialDbContext dbContext,
        Guid? issuerId,
        CancellationToken cancellationToken
    )
    {
        var rows = await dbContext
            .Set<CusipHandoverVerdict>()
            .Where(verdict =>
                (issuerId == null || verdict.EquityIssuerId == issuerId)
                && verdict.ListedTicker != ""
                && verdict.Verdict == CusipHandoverOutcome.Refused
                && AnotherClass.Contains(verdict.Reason)
                && verdict.WithdrawalProof == null
            )
            .Select(verdict => new
            {
                verdict.EquityIssuerId,
                verdict.ListedTicker,
                verdict.Cusip,
            })
            .ToListAsync(cancellationToken);
        return rows.ToLookup(row => row.EquityIssuerId, row => (row.ListedTicker, row.Cusip));
    }

    // A row moves onto a trading ticker without an admission, so one there would only change the
    // fingerprint of every issuer with several classes.
    internal static void AdmitRefusedHandovers(
        CandidateIssuer issuer,
        IEnumerable<(string Ticker, string Cusip)> refused
    ) =>
        issuer.AdmittedRetiredCusips = issuer
            .AdmittedRetiredCusips.Union(
                refused
                    .Where(pair =>
                        !issuer.LiveTickers.Contains(pair.Ticker, StringComparer.Ordinal)
                    )
                    .Select(pair => RetiredCusipKey(pair.Ticker, pair.Cusip)),
                StringComparer.Ordinal
            )
            .Order(StringComparer.Ordinal)
            .ToList();

    internal static void AdmitEndedSeries(
        CandidateIssuer issuer,
        IEnumerable<EndedSeriesTicker> carried
    )
    {
        var series = carried
            .GroupBy(row => row.SeriesId, StringComparer.Ordinal)
            .Select(rows =>
                (
                    Tickers: rows.Select(row => TickerNormalizer.NormalizeDashListed(row.Ticker))
                        .Where(ticker => ticker != null)
                        .ToHashSet(StringComparer.Ordinal),
                    LastReport: rows.Max(row => row.LastReport)
                )
            )
            .Where(ended => !ended.Tickers.Contains(issuer.PresentationTicker ?? ""))
            .ToList();
        issuer.EndedSeriesTickers = issuer
            .RetiredSiblingTickers.Where(ticker =>
                !issuer.LiveTickers.Contains(ticker, StringComparer.Ordinal)
                && series.Any(ended => ended.Tickers.Contains(ticker))
            )
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        issuer.EndedSeriesLastReports = issuer.EndedSeriesTickers.ToDictionary(
            ticker => ticker,
            ticker =>
                series
                    .Where(ended => ended.Tickers.Contains(ticker))
                    .Max(ended => ended.LastReport),
            StringComparer.Ordinal
        );
    }

    internal static void MarkVacatedTickers(
        CandidateIssuer issuer,
        IEnumerable<string> resolvingTickers
    )
    {
        var claimed = resolvingTickers.ToHashSet(StringComparer.Ordinal);
        issuer.VacatedTickers = issuer
            .UsTickers.Where(ticker =>
                !string.Equals(ticker, issuer.PresentationTicker, StringComparison.Ordinal)
                && !claimed.Contains(ticker)
            )
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private static string RetiredCusipKey(string ticker, string cusip) =>
        $"{ticker}|{cusip.Trim().ToUpperInvariant()}";

    // The label filter is a condition on the unique index, so only the rows it selects are heap-read.
    internal static IQueryable<StoredLabel> BuildStoredLabelQuery(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        string listedTicker
    ) =>
        GroupLabels(
            dbContext
                .Set<InstitutionalHolding>()
                .Where(holding =>
                    holding.EquityIssuerId == issuerId && holding.ListedTicker == listedTicker
                )
        );

    // Only vacated tickers are read, so an issuer whose classes all keep a CUSIP, such as a trust
    // listing hundreds of funds, never has its sibling-labelled rows heap-read.
    internal static IQueryable<StoredLabel> BuildVacatedLabelQuery(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        IReadOnlyCollection<string> vacatedTickers
    ) =>
        GroupLabels(
            dbContext
                .Set<InstitutionalHolding>()
                .Where(holding =>
                    holding.EquityIssuerId == issuerId
                    && holding.ListedTicker != null
                    && vacatedTickers.Contains(holding.ListedTicker)
                )
        );

    private static IQueryable<StoredLabel> GroupLabels(IQueryable<InstitutionalHolding> holdings) =>
        holdings
            .GroupBy(holding => new
            {
                holding.EquityIssuerId,
                holding.Cusip,
                holding.ListedTicker,
            })
            .Select(group => new StoredLabel
            {
                EquityIssuerId = group.Key.EquityIssuerId,
                Cusip = group.Key.Cusip,
                ListedTicker = group.Key.ListedTicker,
                Count = group.Count(),
                Newest = group.Max(holding => holding.ReportDate),
            });

    /// <summary>
    /// Decides which stored labels move. Sibling moves come first, so a primary row vacates its key
    /// before a vacated sibling's or a presentation-ticker row of the same position claims it. A
    /// move onto an ended series' class whose positions postdate the fund goes to <paramref name="held"/>.
    /// </summary>
    internal static List<Relabel> Plan(
        IEnumerable<StoredLabel> labels,
        IReadOnlyDictionary<Guid, CandidateIssuer> issuers,
        IReadOnlyDictionary<string, CusipTarget> mapping,
        ICollection<HeldMove> held = null
    )
    {
        var siblingMoves = new List<Relabel>();
        var vacatedMoves = new List<Relabel>();
        var primaryMoves = new List<Relabel>();
        foreach (var label in labels)
        {
            if (!issuers.TryGetValue(label.EquityIssuerId, out var issuer))
                continue;
            var presentation = issuer.PresentationTicker;
            string resolved = null;
            var resolvesHere =
                label.Cusip != null
                && mapping.TryGetValue(label.Cusip, out var target)
                && target.CommonStockId == label.EquityIssuerId;
            if (resolvesHere)
                resolved = mapping[label.Cusip].ListedTicker;

            if (label.ListedTicker == null)
            {
                if (
                    resolvesHere
                    && resolved != null
                    && CanMoveOnto(issuer, resolved, label.Cusip)
                    && !HoldsAfterItsEnd(issuer, resolved, label, held)
                )
                    siblingMoves.Add(
                        new Relabel(label.EquityIssuerId, label.Cusip, null, resolved, label.Count)
                    );
            }
            else if (
                string.Equals(label.ListedTicker, presentation, StringComparison.Ordinal)
                && (!resolvesHere || resolved == null)
            )
            {
                primaryMoves.Add(
                    new Relabel(
                        label.EquityIssuerId,
                        label.Cusip,
                        label.ListedTicker,
                        null,
                        label.Count
                    )
                );
            }
            else if (
                issuer.VacatedTickers.Contains(label.ListedTicker, StringComparer.Ordinal)
                && resolvesHere
                && !string.Equals(resolved, label.ListedTicker, StringComparison.Ordinal)
                && (
                    resolved == null
                        ? issuer.PresentationIdentified
                        : CanMoveOnto(issuer, resolved, label.Cusip)
                            && !HoldsAfterItsEnd(issuer, resolved, label, held)
                )
            )
            {
                vacatedMoves.Add(
                    new Relabel(
                        label.EquityIssuerId,
                        label.Cusip,
                        label.ListedTicker,
                        resolved,
                        label.Count
                    )
                );
            }
        }
        return [.. siblingMoves, .. vacatedMoves, .. primaryMoves];
    }

    // An ended fund's CUSIP can be reused by the fund that took its symbol, so positions dated after
    // the series' last report plus a quarter stay where they are until a stored fact routes them.
    private static bool HoldsAfterItsEnd(
        CandidateIssuer issuer,
        string ticker,
        StoredLabel label,
        ICollection<HeldMove> held
    )
    {
        if (
            !issuer.EndedSeriesLastReports.TryGetValue(ticker, out var lastReport)
            || !EndedFundSeries.IsAfterItsEnd(label.Newest, lastReport)
        )
            return false;
        held?.Add(
            new HeldMove(
                label.EquityIssuerId,
                label.Cusip,
                ticker,
                label.Count,
                label.Newest,
                lastReport
            )
        );
        return true;
    }

    // A sibling label needs a settled presentation and a class still trading, or a retired class the
    // archive and the cover page or a refused handover prove, since a renamed predecessor shares a
    // CUSIP prefix.
    // An ended series' retired class needs neither: its own SEC series id proves it another security.
    private static bool CanMoveOnto(CandidateIssuer issuer, string ticker, string cusip) =>
        !string.Equals(ticker, issuer.PresentationTicker, StringComparison.Ordinal)
        && (
            issuer.EndedSeriesTickers.Contains(ticker, StringComparer.Ordinal)
            || issuer.PresentationIdentified
                && (
                    issuer.LiveTickers.Contains(ticker, StringComparer.Ordinal)
                    || issuer.AdmittedRetiredCusips.Contains(
                        RetiredCusipKey(ticker, cusip),
                        StringComparer.Ordinal
                    )
                )
        );

    /// <summary>
    /// The identity an issuer's labels are judged against: its presentation, its trading listings
    /// and how every CUSIP it claims resolves. Positions are rescanned only when this changes,
    /// because an import already writes the label this identity resolves to.
    /// </summary>
    internal static string Fingerprint(
        CandidateIssuer issuer,
        IReadOnlyCollection<string> claimedCusips,
        IReadOnlyDictionary<string, CusipTarget> mapping
    )
    {
        var parts = new List<string>
        {
            issuer.PresentationTicker ?? "",
            issuer.PresentationIdentified ? "identified" : "unidentified",
            string.Join(",", issuer.LiveTickers.Order(StringComparer.Ordinal)),
        };
        if (issuer.AdmittedRetiredCusips.Count > 0)
            parts.Add("retired:" + string.Join(",", issuer.AdmittedRetiredCusips));
        if (issuer.EndedSeriesTickers.Count > 0)
            parts.Add(
                "ended:"
                    + string.Join(
                        ",",
                        issuer.EndedSeriesTickers.Select(ticker =>
                            issuer.EndedSeriesLastReports.TryGetValue(ticker, out var lastReport)
                                ? $"{ticker}@{lastReport:O}"
                                : ticker
                        )
                    )
            );
        if (issuer.VacatedTickers.Count > 0)
            parts.Add("vacated:" + string.Join(",", issuer.VacatedTickers));
        foreach (
            var cusip in claimedCusips
                .Select(cusip => cusip.ToUpperInvariant())
                .Distinct()
                .Order(StringComparer.Ordinal)
        )
        {
            var resolution =
                !mapping.TryGetValue(cusip, out var target) ? "-"
                : target.CommonStockId != issuer.Id ? "other"
                : target.ListedTicker ?? "";
            parts.Add($"{cusip}={resolution}");
        }
        return Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", parts)))
        );
    }

    public async Task<int> Converge(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var stockRepo = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();

        var candidates = await BuildCandidateQuery(dbContext).ToListAsync(cancellationToken);
        var registrations = await CoverPageRegistration.Load(dbContext, null, cancellationToken);
        var refused = await LoadRefusedHandovers(dbContext, null, cancellationToken);
        var ended = await LoadEndedSeriesCarriers(dbContext, cancellationToken);
        foreach (var candidate in candidates)
        {
            AdmitRetiredSiblings(candidate, registrations.GetValueOrDefault(candidate.Id, []));
            AdmitRefusedHandovers(candidate, refused[candidate.Id]);
            AdmitEndedSeries(candidate, ended.Of(candidate));
        }
        var claims = await CusipResolution.Load(
            stockRepo,
            stockRepo.GetAll(),
            null,
            cancellationToken
        );
        var mapping = CusipResolution.Resolve(claims, []);
        var resolvingTickers = mapping
            .Values.Where(target => target.ListedTicker != null)
            .ToLookup(target => target.CommonStockId, target => target.ListedTicker);
        foreach (var candidate in candidates)
            MarkVacatedTickers(candidate, resolvingTickers[candidate.Id]);
        var claimedCusips = claims
            .Listed.Select(claim => (claim.EquityIssuerId, claim.Cusip))
            .Concat(claims.Aliases.Select(claim => (claim.EquityIssuerId, claim.Cusip)))
            .Concat(claims.Securities.Select(claim => (claim.EquityIssuerId, claim.Cusip)))
            .ToLookup(claim => claim.EquityIssuerId, claim => claim.Cusip);
        var converged = await dbContext
            .Set<HoldingLabelConvergenceState>()
            .ToDictionaryAsync(
                state => state.EquityIssuerId,
                state => state.Fingerprint,
                cancellationToken
            );
        var due = candidates
            .Select(issuer =>
                (
                    Issuer: issuer,
                    Fingerprint: Fingerprint(issuer, [.. claimedCusips[issuer.Id]], mapping)
                )
            )
            .Where(entry =>
                !converged.TryGetValue(entry.Issuer.Id, out var fingerprint)
                || fingerprint != entry.Fingerprint
            )
            .ToList();

        var relabelled = 0;
        var occupied = 0;
        var changedQuarters = new HashSet<DateOnly>();
        var held = new List<HeldMove>();
        foreach (var batch in due.Chunk(IssuerBatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var issuers = batch.ToDictionary(entry => entry.Issuer.Id, entry => entry.Issuer);
            var labels = new List<StoredLabel>();
            var unsettled = new HashSet<Guid>();
            foreach (var issuer in issuers.Values)
            {
                try
                {
                    labels.AddRange(
                        await BuildStoredLabelQuery(dbContext, issuer.Id, null)
                            .ToListAsync(cancellationToken)
                    );
                    if (issuer.PresentationTicker != null)
                        labels.AddRange(
                            await BuildStoredLabelQuery(
                                    dbContext,
                                    issuer.Id,
                                    issuer.PresentationTicker
                                )
                                .ToListAsync(cancellationToken)
                        );
                    if (issuer.VacatedTickers.Count > 0)
                        labels.AddRange(
                            await BuildVacatedLabelQuery(
                                    dbContext,
                                    issuer.Id,
                                    issuer.VacatedTickers
                                )
                                .ToListAsync(cancellationToken)
                        );
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A failed read leaves this issuer for the next cycle, never the rest of the pass.
                    labels.RemoveAll(label => label.EquityIssuerId == issuer.Id);
                    unsettled.Add(issuer.Id);
                    _logger.LogWarning(
                        ex,
                        "Stored label read failed for issuer {IssuerId}; retrying next cycle",
                        issuer.Id
                    );
                }
            }
            var batchQuarters = new HashSet<DateOnly>();
            var fingerprints = batch.ToDictionary(
                entry => entry.Issuer.Id,
                entry => entry.Fingerprint
            );
            var batchHeld = new List<HeldMove>();
            var moves = Plan(labels, issuers, mapping, batchHeld);
            // A held issuer is planned again every pass, so its warning lists the open work.
            held.AddRange(batchHeld);
            unsettled.UnionWith(batchHeld.Select(move => move.EquityIssuerId));
            foreach (var issuerMoves in moves.GroupBy(move => move.EquityIssuerId))
            {
                try
                {
                    var applied = await Apply(
                        dbContext,
                        stockRepo,
                        issuerMoves.Key,
                        fingerprints[issuerMoves.Key],
                        [.. issuerMoves],
                        ended,
                        scope
                            .ServiceProvider.GetService<IOptions<WorkerOptions>>()
                            ?.Value.EnforceLateCusipPositions == true,
                        cancellationToken
                    );
                    if (applied == null)
                    {
                        unsettled.Add(issuerMoves.Key);
                        continue;
                    }
                    relabelled += applied.Value.Moved;
                    occupied += issuerMoves.Sum(move => move.Count) - applied.Value.Moved;
                    batchQuarters.UnionWith(applied.Value.Dates);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One issuer's failure must not stall every issuer ordered after it.
                    dbContext.ChangeTracker.Clear();
                    unsettled.Add(issuerMoves.Key);
                    _logger.LogWarning(
                        ex,
                        "Stored label convergence failed for issuer {IssuerId}; retrying next cycle",
                        issuerMoves.Key
                    );
                }
            }

            changedQuarters.UnionWith(batchQuarters);
            await RecordConverged(
                dbContext,
                [.. batch.Where(entry => !unsettled.Contains(entry.Issuer.Id))],
                cancellationToken
            );
        }

        foreach (var move in held)
            LogHeldMove(move);
        if (relabelled > 0 || occupied > 0)
        {
            _logger.LogWarning(
                "Converged {Relabelled} stored position label(s) of {Issuers} issuer(s) onto the "
                    + "current listing identity across {Quarters} quarter(s); {Occupied} left under "
                    + "their old label because the target position already exists",
                relabelled,
                due.Count,
                changedQuarters.Count,
                occupied
            );
        }
        return relabelled;
    }

    private static async Task RecordConverged(
        EquiblesFinancialDbContext dbContext,
        IReadOnlyCollection<(CandidateIssuer Issuer, string Fingerprint)> batch,
        CancellationToken cancellationToken
    )
    {
        var ids = batch.Select(entry => entry.Issuer.Id).ToList();
        var states = await dbContext
            .Set<HoldingLabelConvergenceState>()
            .Where(state => ids.Contains(state.EquityIssuerId))
            .ToDictionaryAsync(state => state.EquityIssuerId, cancellationToken);
        var now = DateTime.UtcNow;
        foreach (var (issuer, fingerprint) in batch)
        {
            if (!states.TryGetValue(issuer.Id, out var state))
            {
                state = new HoldingLabelConvergenceState { EquityIssuerId = issuer.Id };
                dbContext.Set<HoldingLabelConvergenceState>().Add(state);
            }
            state.Fingerprint = fingerprint;
            state.ConvergedAt = now;
        }
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    // One issuer per transaction under the same parent lock the import flush takes, so a
    // concurrent flush cannot read a key this pass is moving. Null when the identity changed
    // after planning; the issuer is then left for the next cycle.
    private static async Task<(int Moved, List<DateOnly> Dates)?> Apply(
        EquiblesFinancialDbContext dbContext,
        EquityIssuerRepository stockRepo,
        Guid issuerId,
        string plannedFingerprint,
        List<Relabel> moves,
        EndedSeriesCarriers ended,
        bool enforce,
        CancellationToken cancellationToken
    )
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(
            cancellationToken
        );
        await LockIssuer(dbContext, issuerId, cancellationToken);
        var identity = await LoadIdentity(dbContext, stockRepo, issuerId, ended, cancellationToken);
        if (identity == null || identity.Fingerprint != plannedFingerprint)
            return null;
        var originalTimeout = dbContext.Database.GetCommandTimeout();
        dbContext.Database.SetCommandTimeout(WriteTimeout);
        try
        {
            var applied = await ApplyMoves(
                dbContext,
                issuerId,
                moves,
                identity.Mapping,
                enforce,
                cancellationToken
            );
            await transaction.CommitAsync(cancellationToken);
            return applied;
        }
        finally
        {
            dbContext.Database.SetCommandTimeout(originalTimeout);
        }
    }

    private static Task LockIssuer(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        CancellationToken cancellationToken
    ) =>
        dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            SELECT "Id" FROM "EquityIssuer" WHERE "Id" = {issuerId} FOR NO KEY UPDATE
            """,
            cancellationToken
        );

    // Runs inside a transaction holding the issuer's lock.
    private static async Task<(int Moved, List<DateOnly> Dates)> ApplyMoves(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        List<Relabel> moves,
        IReadOnlyDictionary<string, CusipTarget> mapping,
        bool enforce,
        CancellationToken cancellationToken
    )
    {
        var watches = enforce
            ? await LateWatch.Load(dbContext, [issuerId], cancellationToken)
            : null;
        var dates = new List<DateOnly>();
        foreach (var move in moves)
        {
            // A relabel cannot decide a late count. Only source replay can separate the two
            // legs and check the manager's carry, even when the primary slot is vacant.
            var watch =
                move.ToTicker == null && move.Cusip != null
                    ? watches?.GetValueOrDefault(move.Cusip)
                    : null;
            var through = watch == null ? DateOnly.MaxValue : watch.Last ?? DateOnly.MinValue;
            if (watch != null)
            {
                var late = await dbContext
                    .Set<InstitutionalHolding>()
                    .Where(h =>
                        h.EquityIssuerId == issuerId
                        && h.ListedTicker == move.FromTicker
                        && h.Cusip == move.Cusip
                        && h.FilingType == FilingType.Form13F
                        && h.ShareType == ShareType.Shares
                        && h.OptionType == null
                        && h.ReportDate > through
                    )
                    .Select(h => new
                    {
                        h.AccessionNumber,
                        h.InstitutionalHolder.Cik,
                        h.FilingDate,
                    })
                    .Distinct()
                    .ToListAsync(cancellationToken);
                var failures = new HoldingsImportFailureRepository(dbContext);
                foreach (var filing in late)
                    await failures.EnqueueLate(
                        issuerId,
                        filing.AccessionNumber,
                        filing.Cik,
                        filing.FilingDate,
                        cancellationToken
                    );
            }
            // The source label is written as IS NULL or '=' so the unique index serves it; a
            // null-safe comparison would heap-read every row the issuer holds.
            var update =
                move.FromTicker == null
                    ? dbContext.Database.SqlQuery<DateOnly>(
                        $"""
                        UPDATE "InstitutionalHolding" AS h SET "ListedTicker" = {move.ToTicker}
                        WHERE h."EquityIssuerId" = {issuerId}
                          AND h."ListedTicker" IS NULL
                          AND h."Cusip" IS NOT DISTINCT FROM {move.Cusip}
                          AND (h."ReportDate" <= {through}
                            OR h."FilingType" <> {(int)FilingType.Form13F}
                            OR h."ShareType" <> {(int)
                            ShareType.Shares} OR h."OptionType" IS NOT NULL)
                          AND NOT EXISTS (
                              SELECT 1 FROM "InstitutionalHolding" AS o
                              WHERE o."EquityIssuerId" = h."EquityIssuerId"
                                AND o."InstitutionalHolderId" = h."InstitutionalHolderId"
                                AND o."ReportDate" = h."ReportDate"
                                AND o."ShareType" = h."ShareType"
                                AND o."OptionType" IS NOT DISTINCT FROM h."OptionType"
                                AND o."FilingType" = h."FilingType"
                                AND o."ListedTicker" IS NOT DISTINCT FROM {move.ToTicker})
                        RETURNING h."ReportDate" AS "Value"
                        """
                    )
                    : dbContext.Database.SqlQuery<DateOnly>(
                        $"""
                        UPDATE "InstitutionalHolding" AS h SET "ListedTicker" = {move.ToTicker}
                        WHERE h."EquityIssuerId" = {issuerId}
                          AND h."ListedTicker" = {move.FromTicker}
                          AND h."Cusip" IS NOT DISTINCT FROM {move.Cusip}
                          AND (h."ReportDate" <= {through}
                            OR h."FilingType" <> {(int)FilingType.Form13F}
                            OR h."ShareType" <> {(int)
                            ShareType.Shares} OR h."OptionType" IS NOT NULL)
                          AND NOT EXISTS (
                              SELECT 1 FROM "InstitutionalHolding" AS o
                              WHERE o."EquityIssuerId" = h."EquityIssuerId"
                                AND o."InstitutionalHolderId" = h."InstitutionalHolderId"
                                AND o."ReportDate" = h."ReportDate"
                                AND o."ShareType" = h."ShareType"
                                AND o."OptionType" IS NOT DISTINCT FROM h."OptionType"
                                AND o."FilingType" = h."FilingType"
                                AND o."ListedTicker" IS NOT DISTINCT FROM {move.ToTicker})
                        RETURNING h."ReportDate" AS "Value"
                        """
                    );
            var moved = await update.ToListAsync(cancellationToken);
            dates.AddRange(moved);
            if (moved.Count < move.Count)
                await EnqueueOccupiedReplays(dbContext, issuerId, move, mapping, cancellationToken);
        }
        // The label and its rebuild intent must survive together: a retry cannot discover
        // the old quarter labels after the position update has committed.
        var changedDates = dates.Distinct().ToList();
        await HoldingsRollupRefresher.MarkAumSnapshotsDirty(
            dbContext,
            changedDates,
            cancellationToken
        );
        return (dates.Count, changedDates);
    }

    // Queues a stored 13F replay when convergence skips an occupied slot whose blocking row also
    // resolves to the move's target security, so the importer can retire the split observation.
    private static async Task EnqueueOccupiedReplays(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        Relabel move,
        IReadOnlyDictionary<string, CusipTarget> mapping,
        CancellationToken cancellationToken
    )
    {
        if (!ResolvesToTarget(mapping, issuerId, move.ToTicker, move.Cusip))
            return;

        var fromTicker = move.FromTicker;
        var toTicker = move.ToTicker;
        var moveCusip = move.Cusip;
        // Separate IS NULL and '=' predicates so PostgreSQL seeks the label index instead of
        // scanning every sibling row under a null-safe OR.
        var source =
            fromTicker == null
                ? dbContext
                    .Set<InstitutionalHolding>()
                    .Where(h =>
                        h.EquityIssuerId == issuerId
                        && h.ListedTicker == null
                        && h.Cusip == moveCusip
                        && h.FilingType == FilingType.Form13F
                    )
                : dbContext
                    .Set<InstitutionalHolding>()
                    .Where(h =>
                        h.EquityIssuerId == issuerId
                        && h.ListedTicker == fromTicker
                        && h.Cusip == moveCusip
                        && h.FilingType == FilingType.Form13F
                    );
        var target =
            toTicker == null
                ? dbContext
                    .Set<InstitutionalHolding>()
                    .Where(o =>
                        o.EquityIssuerId == issuerId
                        && o.ListedTicker == null
                        && o.FilingType == FilingType.Form13F
                    )
                : dbContext
                    .Set<InstitutionalHolding>()
                    .Where(o =>
                        o.EquityIssuerId == issuerId
                        && o.ListedTicker == toTicker
                        && o.FilingType == FilingType.Form13F
                    );
        var rows = await (
            from h in source
            join o in target
                on new
                {
                    h.EquityIssuerId,
                    h.InstitutionalHolderId,
                    h.ReportDate,
                    h.ShareType,
                    h.FilingType,
                } equals new
                {
                    o.EquityIssuerId,
                    o.InstitutionalHolderId,
                    o.ReportDate,
                    o.ShareType,
                    o.FilingType,
                }
            join holder in dbContext.Set<InstitutionalHolder>()
                on h.InstitutionalHolderId equals holder.Id
            where o.OptionType == h.OptionType
            select new
            {
                h.AccessionNumber,
                holder.Cik,
                h.FilingDate,
                BlockingCusip = o.Cusip,
            }
        ).ToListAsync(cancellationToken);

        var due = rows.Where(row =>
                !string.IsNullOrWhiteSpace(row.AccessionNumber)
                && !string.IsNullOrWhiteSpace(row.Cik)
                && ResolvesToTarget(mapping, issuerId, move.ToTicker, row.BlockingCusip)
            )
            .Select(row => (row.AccessionNumber, row.Cik, row.FilingDate))
            .Distinct()
            .ToList();
        if (due.Count == 0)
            return;

        var failures = new HoldingsImportFailureRepository(dbContext);
        foreach (var (accession, cik, filingDate) in due)
        {
            await failures.EnqueueRecovery(
                accession,
                cik,
                filingDate,
                cancellationToken,
                reason: HoldingsImportFailureReason.StoredReplay
            );
        }
    }

    private static bool ResolvesToTarget(
        IReadOnlyDictionary<string, CusipTarget> mapping,
        Guid issuerId,
        string toTicker,
        string cusip
    ) =>
        cusip != null
        && mapping.TryGetValue(cusip, out var target)
        && target.CommonStockId == issuerId
        && string.Equals(target.ListedTicker, toTicker, StringComparison.Ordinal);

    // Re-derives one issuer's fingerprint the way the pass does: its own claims decide which
    // CUSIPs count, and every issuer's claims on those CUSIPs decide how they resolve. The ended
    // series are the pass's own read: SEC facts, not an identity a writer changes under the lock.
    internal static async Task<string> CurrentFingerprint(
        EquiblesFinancialDbContext dbContext,
        EquityIssuerRepository stockRepo,
        Guid issuerId,
        EndedSeriesCarriers ended,
        CancellationToken cancellationToken
    ) =>
        (await LoadIdentity(dbContext, stockRepo, issuerId, ended, cancellationToken))?.Fingerprint;

    internal sealed record IssuerIdentity(
        CandidateIssuer Issuer,
        IReadOnlyDictionary<string, CusipTarget> Mapping,
        string Fingerprint
    );

    private static async Task<IssuerIdentity> LoadIdentity(
        EquiblesFinancialDbContext dbContext,
        EquityIssuerRepository stockRepo,
        Guid issuerId,
        EndedSeriesCarriers ended,
        CancellationToken cancellationToken
    )
    {
        var issuer = await BuildCandidateQuery(dbContext)
            .Where(candidate => candidate.Id == issuerId)
            .SingleOrDefaultAsync(cancellationToken);
        if (issuer == null)
            return null;
        var registrations = await CoverPageRegistration.Load(
            dbContext,
            [issuerId],
            cancellationToken
        );
        AdmitRetiredSiblings(issuer, registrations.GetValueOrDefault(issuerId, []));
        var refused = await LoadRefusedHandovers(dbContext, issuerId, cancellationToken);
        AdmitRefusedHandovers(issuer, refused[issuerId]);
        AdmitEndedSeries(issuer, ended.Of(issuer));
        var own = await CusipResolution.Load(
            stockRepo,
            stockRepo.GetAll().Where(stock => stock.Id == issuerId),
            null,
            cancellationToken
        );
        var cusips = own
            .Listed.Select(claim => claim.Cusip)
            .Concat(own.Aliases.Select(claim => claim.Cusip))
            .Concat(own.Securities.Select(claim => claim.Cusip))
            .ToList();
        var claims = await CusipResolution.Load(
            stockRepo,
            stockRepo.GetAll(),
            cusips,
            cancellationToken
        );
        var mapping = CusipResolution.Resolve(claims, []);
        MarkVacatedTickers(
            issuer,
            mapping
                .Values.Where(target =>
                    target.CommonStockId == issuerId && target.ListedTicker != null
                )
                .Select(target => target.ListedTicker)
        );
        return new IssuerIdentity(issuer, mapping, Fingerprint(issuer, cusips, mapping));
    }

    /// <summary>
    /// Converges the given issuers' stored labels inside the caller's open transaction, so a
    /// directory writer that changes an issuer's presentation commits the relabel with it and no
    /// reader ever sees one fund's positions as another's holders. The caller has saved its
    /// changes; issuers whose identity this pass does not settle are left to the bulk cycle.
    /// </summary>
    public static async Task<int> ConvergeWithin(
        EquiblesFinancialDbContext dbContext,
        EquityIssuerRepository stockRepo,
        IReadOnlyCollection<Guid> issuerIds,
        ILogger logger,
        CancellationToken cancellationToken,
        bool? enforceLatePositions = null
    )
    {
        if (issuerIds.Count == 0)
            return 0;
        if (dbContext.Database.CurrentTransaction == null)
            throw new InvalidOperationException(
                "Stored labels converge within the caller's transaction only"
            );
        // Every issuer lock up front in Id order, the order the import flush takes them, so a
        // flush spanning two of these issuers waits behind this transaction instead of deadlocking.
        var enforce =
            enforceLatePositions
            ?? dbContext
                .GetService<IDbContextOptions>()
                .FindExtension<CoreOptionsExtension>()
                ?.ApplicationServiceProvider?.GetService<IOptions<WorkerOptions>>()
                ?.Value.EnforceLateCusipPositions
            ?? false;
        var ordered = issuerIds.Distinct().Order().ToArray();
        await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            SELECT "Id" FROM "EquityIssuer" WHERE "Id" = ANY({ordered}) ORDER BY "Id" FOR NO KEY UPDATE
            """,
            cancellationToken
        );
        var ended = await LoadEndedSeriesCarriers(dbContext, cancellationToken);
        var relabelled = 0;
        var settled = new List<(CandidateIssuer Issuer, string Fingerprint)>();
        foreach (var issuerId in ordered)
        {
            var identity = await LoadIdentity(
                dbContext,
                stockRepo,
                issuerId,
                ended,
                cancellationToken
            );
            if (identity == null)
                continue;
            var issuer = identity.Issuer;
            var labels = await BuildStoredLabelQuery(dbContext, issuerId, null)
                .ToListAsync(cancellationToken);
            if (issuer.PresentationTicker != null)
                labels.AddRange(
                    await BuildStoredLabelQuery(dbContext, issuerId, issuer.PresentationTicker)
                        .ToListAsync(cancellationToken)
                );
            if (issuer.VacatedTickers.Count > 0)
                labels.AddRange(
                    await BuildVacatedLabelQuery(dbContext, issuerId, issuer.VacatedTickers)
                        .ToListAsync(cancellationToken)
                );
            var held = new List<HeldMove>();
            var moves = Plan(
                labels,
                new Dictionary<Guid, CandidateIssuer> { [issuerId] = issuer },
                identity.Mapping,
                held
            );
            if (moves.Count > 0)
                relabelled += (
                    await ApplyMoves(
                        dbContext,
                        issuerId,
                        moves,
                        identity.Mapping,
                        enforce,
                        cancellationToken
                    )
                ).Moved;
            foreach (var move in held)
                HeldMoveLog(
                    logger,
                    move.EquityIssuerId,
                    move.Count,
                    move.Cusip,
                    move.Newest,
                    move.Ticker,
                    move.LastReport,
                    null
                );
            if (held.Count == 0)
                settled.Add((issuer, identity.Fingerprint));
        }
        await RecordConverged(dbContext, settled, cancellationToken);
        return relabelled;
    }

    private void LogHeldMove(HeldMove move) =>
        HeldMoveLog(
            _logger,
            move.EquityIssuerId,
            move.Count,
            move.Cusip,
            move.Newest,
            move.Ticker,
            move.LastReport,
            null
        );

    // A held move is the designed outcome, logged every pass at Information as the worklist dated evidence resolves.
    private static readonly Action<
        ILogger,
        Guid,
        int,
        string,
        DateOnly,
        string,
        DateOnly,
        Exception
    > HeldMoveLog = LoggerMessage.Define<Guid, int, string, DateOnly, string, DateOnly>(
        LogLevel.Information,
        new EventId(1, nameof(HeldMoveLog)),
        "Held stored positions of issuer {IssuerId} on their label: {Count} under CUSIP {Cusip} are "
            + "dated up to {Newest}, more than a quarter after ended fund series ticker {Ticker} last "
            + "reported on {LastReport}, and no stored fact says which fund holds that CUSIP now"
    );
}
