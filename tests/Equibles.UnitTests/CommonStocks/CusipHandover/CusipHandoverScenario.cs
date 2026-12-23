using System.Globalization;
using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;

namespace Equibles.UnitTests.CommonStocks.CusipHandover;

/// <summary>One issuer's evidence, written as the sources state it. Its 8-K list is read and clean unless said otherwise.</summary>
internal sealed class CusipHandoverScenario(string mainTicker, string mainCusip)
{
    private static readonly Guid Issuer = Guid.NewGuid();
    private static readonly Guid Another = Guid.NewGuid();
    private const string OwnCik = "1000";

    private readonly List<CusipSpan> _spans = [];
    private readonly HashSet<string> _own = mainCusip == null ? [] : [mainCusip];
    private readonly HashSet<string> _others = [];
    private readonly Dictionary<string, RegisteredSecurity> _registrations = [];
    private readonly SymbolStatements _statements = new();
    private readonly List<FiledTitleCount> _titles = [];
    private readonly List<(string Cusip, OwnershipSubject Subject)> _subjects = [];
    private readonly List<RegistrantSuccession> _successions = [];
    private readonly List<(string Symbol, DateOnly? On)> _listings = [];
    private readonly List<DateOnly> _bankruptcies = [];
    private bool _eightKsRead = true;
    private DateOnly? _firstReport;

    public CusipHandoverScenario Own(params string[] cusips)
    {
        _own.UnionWith(cusips);
        return this;
    }

    public CusipHandoverScenario HeldByAnother(string cusip)
    {
        _others.Add(cusip);
        return this;
    }

    public CusipHandoverScenario Span(string cusip, string symbol, string first, string last)
    {
        _spans.Add(new(cusip, symbol, Day(first), Day(last)));
        return this;
    }

    public CusipHandoverScenario Registered(string symbol, string title, string accession = null)
    {
        _registrations[symbol] = new(
            symbol,
            title,
            ListedSecurityClassifier.Classify(title),
            title.Contains("American Depositary", StringComparison.OrdinalIgnoreCase),
            accession
        );
        return this;
    }

    public CusipHandoverScenario Untitled()
    {
        _registrations.Clear();
        return this;
    }

    public CusipHandoverScenario Stated(string symbol, params string[] dates) =>
        State(Issuer, symbol, dates);

    public CusipHandoverScenario StatedByAnother(string symbol, params string[] dates) =>
        State(Another, symbol, dates);

    public CusipHandoverScenario Titled(string cusip, params (string Title, int Holders)[] titles)
    {
        _titles.AddRange(
            titles.Select(title => new FiledTitleCount(cusip, title.Title, title.Holders))
        );
        return this;
    }

    public CusipHandoverScenario OwnershipNamesUs(string cusip, int filers)
    {
        _subjects.Add((cusip, new(OwnCik, filers, filers)));
        return this;
    }

    public CusipHandoverScenario OwnershipNamesAnother(string cusip, int filers)
    {
        _subjects.Add((cusip, new("2000", filers, filers)));
        return this;
    }

    public CusipHandoverScenario Succeeded(string on, string releasedCusip = null)
    {
        _successions.Add(new(Day(on), releasedCusip));
        return this;
    }

    public CusipHandoverScenario Listed(string symbol, string delistedOn = null)
    {
        _listings.Add((symbol, delistedOn == null ? null : Day(delistedOn)));
        return this;
    }

    public CusipHandoverScenario Bankrupt(string on)
    {
        _bankruptcies.Add(Day(on));
        return this;
    }

    public CusipHandoverScenario EightKsUnread()
    {
        _eightKsRead = false;
        return this;
    }

    public CusipHandoverScenario FirstReport(string on)
    {
        _firstReport = Day(on);
        return this;
    }

    public CusipHandoverDecision Judge(string symbol, string cusip) =>
        CusipHandoverRule.Judge(Evidence(), symbol, cusip);

    public CusipWithdrawalDecision Withdraw(string symbol, string cusip) =>
        CusipWithdrawalRule.Judge(Evidence(), symbol, cusip, Judge(symbol, cusip).Outcome);

    public CusipHandoverEvidence Evidence() =>
        new()
        {
            IssuerId = Issuer,
            MainTicker = mainTicker,
            MainCusip = mainCusip,
            Archive = new(_spans),
            OwnCusips = _own,
            CusipHolders = _own.Select(cusip => (Cusip: cusip, Holder: Issuer))
                .Concat(_others.Select(cusip => (Cusip: cusip, Holder: Another)))
                .ToLookup(row => row.Cusip, row => row.Holder),
            OwnCiks = new HashSet<string> { OwnCik },
            Listings = _listings.ToLookup(row => row.Symbol, row => row.On),
            Registrations = _registrations,
            Statements = _statements,
            FiledTitles = _titles.ToLookup(title => title.Cusip),
            OwnershipSubjects = _subjects.ToLookup(row => row.Cusip, row => row.Subject),
            Successions = _successions,
            BankruptcyReads = _eightKsRead
                ? [new(DateOnly.MinValue, DateOnly.MaxValue, _bankruptcies)]
                : [],
            FirstReportOn = _firstReport,
        };

    private CusipHandoverScenario State(Guid issuer, string symbol, string[] dates)
    {
        foreach (var date in dates)
            _statements.Add(symbol, issuer, Day(date));
        return this;
    }

    private static DateOnly Day(string date) =>
        DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
}
