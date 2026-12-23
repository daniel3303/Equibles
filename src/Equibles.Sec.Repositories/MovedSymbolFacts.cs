namespace Equibles.Sec.Repositories;

/// <summary>
/// The stored records <see cref="MovedSymbolRule"/> judges a number by, indexed the way it asks for
/// them. Built from plain rows, so the rule never reads a database.
/// </summary>
/// <remarks>
/// The row types are public and unsealed because the proxy convention validates every type a
/// SqlQuery materializes. CUSIPs are upper case, CIKs carry no leading zero, and symbols are
/// compared as the fails archive writes them, letters and digits only.
/// </remarks>
public class MovedSymbolFacts
{
    /// <summary>How an issuer holds a number.</summary>
    public enum HeldAs
    {
        ListedClaim,
        RetiredNumber,
        Security,
    }

    /// <summary>One number recorded on one issuer.</summary>
    public class RecordedNumber
    {
        /// <summary>The claim, the retired number or the security, by <see cref="HeldAs"/>.</summary>
        public Guid Id { get; set; }
        public HeldAs HeldAs { get; set; }
        public Guid EquityIssuerId { get; set; }
        public string IssuerName { get; set; }

        /// <summary>The claim's symbol, null for the other two.</summary>
        public string ListedTicker { get; set; }
        public string Cusip { get; set; }
    }

    /// <summary>The days the fails archive pairs a number with a symbol.</summary>
    public class Stretch
    {
        public string Cusip { get; set; }
        public string Symbol { get; set; }
        public DateOnly First { get; set; }
        public DateOnly Last { get; set; }
    }

    /// <summary>One US listing.</summary>
    public class Listing
    {
        public Guid Id { get; set; }
        public Guid EquityIssuerId { get; set; }
        public string Ticker { get; set; }
        public bool Active { get; set; }
        public bool IsReferenceListed { get; set; }
        public bool IsPresentation { get; set; }
        public string SecurityCusip { get; set; }
    }

    /// <summary>One fund of SEC's fund directory, under each symbol of its classes.</summary>
    public class DirectoryFund
    {
        public string SeriesId { get; set; }
        public Guid? EquityIssuerId { get; set; }
        public string RegistrantCik { get; set; }
        public string Ticker { get; set; }
    }

    /// <summary>The LEI a fund's newest portfolio report states.</summary>
    public class PortfolioLei
    {
        public string SeriesId { get; set; }
        public string Lei { get; set; }
    }

    /// <summary>A symbol a registrant's own annual report gives one of its funds.</summary>
    public class AnnualReport
    {
        public string Ticker { get; set; }
        public string SeriesId { get; set; }
        public string RegistrantCik { get; set; }

        /// <summary>The fund's LEI, or null where the report states none.</summary>
        public string Lei { get; set; }
        public DateOnly Period { get; set; }
    }

    /// <summary>A CIK, current or former, of an issuer with a US listing.</summary>
    public class IssuerCik
    {
        public string Cik { get; set; }
        public Guid EquityIssuerId { get; set; }
    }

    /// <summary>The last stored trading day of a listing.</summary>
    public class LastTrade
    {
        public Guid EquityListingId { get; set; }
        public DateOnly Date { get; set; }
    }

    /// <summary>A stored close of a listing, read for one number's change.</summary>
    public class ChangeClose
    {
        public Guid EquityListingId { get; set; }
        public string Cusip { get; set; }
        public DateOnly Date { get; set; }
        public decimal Close { get; set; }
    }

    /// <summary>Who filed a report: a tracked issuer, or the CIK of a registrant that is not one.</summary>
    public readonly record struct Registrant(Guid? EquityIssuerId, string UntrackedCik);

    /// <summary>One fund naming a symbol in its annual reports, with the periods it did.</summary>
    internal sealed record ReportedFund(string SeriesId, Registrant Registrant)
    {
        public List<DateOnly> Periods { get; } = [];
    }

    private static readonly IReadOnlySet<string> None = new HashSet<string>();

    private readonly ILookup<string, Stretch> _byCusip;
    private readonly ILookup<string, Stretch> _bySymbol;
    private readonly ILookup<string, string> _family;
    private readonly ILookup<string, Listing> _listings;
    private readonly Dictionary<string, List<Guid>> _ciks;
    private readonly Dictionary<string, Dictionary<Guid, HashSet<string>>> _directory = [];
    private readonly Dictionary<string, List<ReportedFund>> _reports = [];
    private readonly Dictionary<string, HashSet<string>> _leis = [];
    private Dictionary<Guid, DateOnly> _lastTrades = [];
    private ILookup<(Guid EquityListingId, string Cusip), ChangeClose> _closes;

    public MovedSymbolFacts(
        IReadOnlyCollection<RecordedNumber> numbers,
        IEnumerable<Stretch> stretches,
        IEnumerable<Listing> listings,
        IEnumerable<DirectoryFund> directory,
        IEnumerable<AnnualReport> reports,
        IEnumerable<PortfolioLei> portfolioLeis,
        IEnumerable<IssuerCik> ciks
    )
    {
        Numbers = numbers;
        var spans = stretches.ToList();
        _byCusip = spans.ToLookup(span => span.Cusip);
        _bySymbol = spans.ToLookup(span => span.Symbol);
        _family = spans.Select(span => span.Cusip).Distinct().ToLookup(IssuerNumber);
        _listings = listings.ToLookup(listing => SymbolOf(listing.Ticker));
        _ciks = ciks.GroupBy(row => row.Cik)
            .ToDictionary(
                rows => rows.Key,
                rows => rows.Select(row => row.EquityIssuerId).Distinct().ToList()
            );
        foreach (var stated in portfolioLeis)
            AddLei(stated.SeriesId, stated.Lei);
        foreach (var fund in directory)
        {
            if (
                (fund.EquityIssuerId ?? RegistrantOf(fund.RegistrantCik).EquityIssuerId)
                is not { } owner
            )
                continue;
            var symbol = SymbolOf(fund.Ticker);
            if (!_directory.TryGetValue(symbol, out var owners))
                _directory[symbol] = owners = [];
            if (!owners.TryGetValue(owner, out var series))
                owners[owner] = series = [];
            series.Add(fund.SeriesId);
        }
        foreach (
            var fund in reports.GroupBy(report =>
                (Symbol: SymbolOf(report.Ticker), report.SeriesId, report.RegistrantCik)
            )
        )
        {
            var reported = new ReportedFund(
                fund.Key.SeriesId,
                RegistrantOf(fund.Key.RegistrantCik)
            );
            foreach (var report in fund)
            {
                AddLei(report.SeriesId, report.Lei);
                reported.Periods.Add(report.Period);
            }
            if (!_reports.TryGetValue(fund.Key.Symbol, out var funds))
                _reports[fund.Key.Symbol] = funds = [];
            funds.Add(reported);
        }
        _closes = Array.Empty<ChangeClose>().ToLookup(row => (row.EquityListingId, row.Cusip));
    }

    /// <summary>The recorded numbers under judgement.</summary>
    public IReadOnlyCollection<RecordedNumber> Numbers { get; }

    /// <summary>
    /// Adds the price facts, read last because <see cref="MovedSymbolRule.LastTradesNeeded"/> and
    /// <see cref="MovedSymbolRule.ClosesNeeded"/> name the few listings they are needed for.
    /// </summary>
    public void AddPrices(IEnumerable<LastTrade> lastTrades, IEnumerable<ChangeClose> closes)
    {
        _lastTrades = lastTrades.ToDictionary(row => row.EquityListingId, row => row.Date);
        _closes = closes.ToLookup(row => (row.EquityListingId, row.Cusip));
    }

    /// <summary>A ticker as the fails archive spells it.</summary>
    public static string SymbolOf(string ticker) =>
        string.Concat((ticker ?? "").ToUpperInvariant().Where(char.IsAsciiLetterOrDigit));

    internal static string IssuerNumber(string cusip) => cusip.Length > 6 ? cusip[..6] : cusip;

    /// <summary>
    /// The number's last stretch under a symbol a stored listing carries. The archive closes a
    /// retired number under a placeholder no listing ever has.
    /// </summary>
    internal Stretch LastStretch(string cusip)
    {
        var spans = _byCusip[cusip].ToList();
        var listed = spans.Where(span => _listings.Contains(span.Symbol)).ToList();
        return (listed.Count > 0 ? listed : spans)
            .OrderByDescending(span => span.Last)
            .ThenByDescending(span => span.First)
            .ThenBy(span => span.Symbol, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    internal IEnumerable<Stretch> Under(string symbol) => _bySymbol[symbol];

    internal IEnumerable<string> Family(string cusip) => _family[IssuerNumber(cusip)];

    /// <summary>The US listings of a symbol, live or not.</summary>
    public IEnumerable<Listing> Listings(string symbol) => _listings[symbol];

    /// <summary>The directory's funds of a symbol by owner, or null when it names none.</summary>
    internal IReadOnlyDictionary<Guid, HashSet<string>> Directory(string symbol) =>
        _directory.GetValueOrDefault(symbol);

    internal IReadOnlyList<ReportedFund> Reports(string symbol) =>
        _reports.GetValueOrDefault(symbol) ?? [];

    internal IReadOnlySet<string> Leis(string seriesId) =>
        _leis.GetValueOrDefault(seriesId ?? "") ?? None;

    internal DateOnly? LastTraded(Guid listingId) =>
        _lastTrades.TryGetValue(listingId, out var date) ? date : null;

    internal IReadOnlyList<ChangeClose> Closes(Guid listingId, string cusip) =>
        [.. _closes[(listingId, cusip)].OrderBy(close => close.Date)];

    // A CIK two issuers state names neither.
    private Registrant RegistrantOf(string cik) =>
        _ciks.GetValueOrDefault(cik ?? "") is [var only]
            ? new Registrant(only, null)
            : new Registrant(null, cik ?? "");

    // A report without a series id names no fund, so its LEI is nobody's.
    private void AddLei(string seriesId, string lei)
    {
        if (string.IsNullOrEmpty(seriesId) || string.IsNullOrEmpty(lei))
            return;
        if (!_leis.TryGetValue(seriesId, out var stated))
            _leis[seriesId] = stated = [];
        stated.Add(lei);
    }
}
