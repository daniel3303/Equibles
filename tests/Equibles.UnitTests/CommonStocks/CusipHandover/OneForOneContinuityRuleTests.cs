using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.UnitTests.CommonStocks.CusipHandover;

/// <summary>
/// An issuer that took over the symbol of a registrant that left the market, without a notice of
/// succession: the verdict refuses the old number as another registrant's. Everything a share-for-share
/// exchange leaves behind is there, and each test takes one thing away.
/// </summary>
public class OneForOneContinuityRuleTests
{
    private const string Main = "000009100";
    private const string Old = "000001100";
    private const string OwnCik = "1";
    private const string OldCik = "2";
    private static readonly Guid Issuer = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();
    private static readonly DateOnly Last = new(2022, 10, 3);

    private readonly List<CusipSpan> _spans =
    [
        new(Main, "CO", Last.AddDays(1), new(2026, 11, 30)),
        new(Old, "CO", new(2018, 1, 2), Last),
    ];
    private readonly List<string> _own = [Main];
    private readonly List<(Guid IssuerId, DateOnly FiledOn)> _statements = [];
    private readonly List<OwnershipFiling> _filings =
    [
        Names(OldCik, "71", new(2021, 1, 1)),
        Names(OldCik, "72", new(2021, 1, 1)),
    ];
    private readonly Dictionary<string, RegistrantFilingList> _lists = new()
    {
        [OwnCik] = List(OwnCik),
        [OldCik] = List(OldCik, exits: [Last]),
    };
    private UnrecordedHolders _holders = new(new(25, 25, 20, 5, 0, null));
    private LateCusipSequence _late = new(LateCusipSequenceState.Clean);
    private ReorgExchangeStatus[] _exchanges = [ReorgExchangeStatus.VerifiedOneForOne];
    private string _exchangeCik = OldCik;
    private string _exchangeClass = "CommonShares|A|share";
    private DateOnly _exchangeLast = Last;
    private CusipClassReading _class = Common("A");

    [Fact]
    public void Judge_EveryTestPassesAndAFilingStatesTheExchange_WouldAdmit()
    {
        var result = Judge();

        Failing(result).Should().BeEmpty();
        result.Outcome.Should().Be(OneForOneOutcome.Admit);
        result.Baseline.Outcome.Should().Be(CusipHandoverOutcome.Refused);
        result.Baseline.Reason.Should().Be(CusipHandoverReason.OwnershipFilersNameOther);
        (result.Named.Company, result.Named.Witnesses).Should().Be((OldCik, 2));
        result.ExitOn.Should().Be(Last);
    }

    [Theory]
    [InlineData(OneForOneTestResult.Unread)]
    [InlineData(OneForOneTestResult.Failed, ReorgExchangeStatus.Proposed)]
    [InlineData(OneForOneTestResult.Failed, ReorgExchangeStatus.Distribution)]
    [InlineData(OneForOneTestResult.Failed, ReorgExchangeStatus.NotOneForOne)]
    [InlineData(OneForOneTestResult.Failed, ReorgExchangeStatus.Disputed)]
    [InlineData(OneForOneTestResult.Failed, ReorgExchangeStatus.Unreadable)]
    [InlineData(
        OneForOneTestResult.Failed,
        ReorgExchangeStatus.VerifiedOneForOne,
        ReorgExchangeStatus.Distribution
    )]
    [InlineData(
        OneForOneTestResult.Failed,
        ReorgExchangeStatus.VerifiedOneForOne,
        ReorgExchangeStatus.Unreadable
    )]
    [InlineData(
        OneForOneTestResult.Passed,
        ReorgExchangeStatus.Proposed,
        ReorgExchangeStatus.VerifiedOneForOne
    )]
    public void Judge_Filings_OnlyAnUncontradictedVerifiedExchangeCarriesIt(
        OneForOneTestResult expected,
        params ReorgExchangeStatus[] exchanges
    )
    {
        _exchanges = exchanges;

        var result = Judge();

        result.Exchange.Should().Be(expected);
        Failing(result).Should().Equal(expected == OneForOneTestResult.Passed ? [] : ["Exchange"]);
        result
            .Outcome.Should()
            .Be(
                expected == OneForOneTestResult.Passed
                    ? OneForOneOutcome.Admit
                    : OneForOneOutcome.KeepGap
            );
    }

    [Theory]
    [InlineData("0000000002", ReorgExchangeStatus.VerifiedOneForOne, OneForOneTestResult.Passed)]
    [InlineData("3", ReorgExchangeStatus.VerifiedOneForOne, OneForOneTestResult.Unread)]
    [InlineData("3", ReorgExchangeStatus.Distribution, OneForOneTestResult.Unread)]
    public void Judge_Filing_CountsOnlyForTheRegistrantItIsAbout(
        string cik,
        ReorgExchangeStatus status,
        OneForOneTestResult expected
    )
    {
        (_exchangeCik, _exchanges) = (cik, [status]);

        Judge().Exchange.Should().Be(expected);
    }

    // An approval, and as well a filing against one, is worth nothing for another share.
    [Theory]
    [InlineData("the same", true)]
    [InlineData("read by filers", true)]
    [InlineData("another letter", false)]
    [InlineData("no letter", false)]
    [InlineData("a receipt", false)]
    [InlineData("disputed", false)]
    [InlineData("unread", false)]
    [InlineData("class not told", false)]
    [InlineData("no basis", false)]
    [InlineData("no basis for an unread class", false)]
    [InlineData("another day", false)]
    public void Judge_Filing_CountsOnlyForTheClassAndTheLastDayItWasReadFor(
        string change,
        bool counts
    )
    {
        if (change == "read by filers")
            _class = _class with { Source = CusipClassSource.Filers };
        else if (change == "another letter")
            _class = Common("B");
        else if (change == "no letter")
            _class = Common(string.Empty);
        else if (change == "a receipt")
            _class = Common("A", isDepositary: true);
        else if (change == "unread")
            _class = _class with { Kind = ListedSecurityType.Unknown };
        else if (change == "class not told")
            _class = _class with { Designator = null };
        else if (change == "no basis")
            _exchangeClass = null;
        else if (change == "no basis for an unread class")
            (_class, _exchangeClass) = (_class with { Designator = null }, null);
        else if (change == "another day")
            _exchangeLast = Last.AddDays(-1);

        // A disputed class ends the verdict before the refusal, so the rule is asked directly.
        var refused = Verdicts(Evidence(), Case()).Single();
        foreach (var status in Enum.GetValues<ReorgExchangeStatus>())
        {
            var judged = Case() with
            {
                OldClass = change == "disputed" ? _class with { Disputed = true } : _class,
            };
            var result = OneForOneContinuityRule.Judge(
                Evidence(),
                judged,
                refused,
                [refused],
                _late,
                [new ReorgExchangeFiling(_exchangeCik, _exchangeClass, _exchangeLast, status)]
            );

            result.OldClassKey.Should().Be(CusipClassKey.Of(judged.OldClass));
            result
                .Exchange.Should()
                .Be(
                    !counts ? OneForOneTestResult.Unread
                        : status == ReorgExchangeStatus.VerifiedOneForOne
                            ? OneForOneTestResult.Passed
                        : OneForOneTestResult.Failed
                );
        }
    }

    [Fact]
    public void Judge_FilersNameTwoPredecessors_FailsAndReadsNobodysList()
    {
        _filings.Add(Names("3", "73", new(2021, 1, 1)));
        _filings.Add(Names("3", "74", new(2021, 1, 1)));

        var result = Judge();

        result.Predecessor.Should().Be(OneForOneTestResult.Failed);
        result.Named.Several.Should().BeTrue();
        // Without a company there is no list to test, which is not a failed test.
        (result.MarketExit, result.Solvency)
            .Should()
            .Be((OneForOneTestResult.Unread, OneForOneTestResult.Unread));
        Failed(result).Should().Equal("Predecessor");
        result.Outcome.Should().Be(OneForOneOutcome.KeepGap);
    }

    [Fact]
    public void Judge_OneFilerAloneNamesThePredecessor_IsNotCorroborated()
    {
        // Two issuers' cover pages refuse the number; a single filer names the company.
        _filings.RemoveAt(1);
        _statements.AddRange([(Other, new(2020, 3, 1)), (Other, new(2021, 3, 1))]);

        var result = Judge();

        result.Baseline.Reason.Should().Be(CusipHandoverReason.OtherRegistrant);
        result.Named.Company.Should().Be(OldCik);
        Failing(result).Should().Equal("Predecessor");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Judge_AnIssuerStatedTheSymbolToo_ItMustBeTheCompanyTheFilersName(
        bool isPredecessor,
        bool fails
    )
    {
        var stranger = Guid.NewGuid();
        _statements.Add((isPredecessor ? Other : stranger, new(2020, 3, 1)));

        var result = Judge();

        result.IsStatedByAnother.Should().Be(fails);
        Failing(result).Should().Equal(fails ? ["Predecessor"] : []);
    }

    [Theory]
    [InlineData(-61, true)]
    [InlineData(-60, false)]
    [InlineData(120, false)]
    [InlineData(121, true)]
    public void Judge_PredecessorLeavesTheMarket_OnlyAroundTheLastDay(int days, bool fails)
    {
        _lists[OldCik] = List(OldCik, exits: [Last.AddDays(days)]);

        var result = Judge();

        result.ExitOn.Should().Be(Last.AddDays(days));
        Failing(result).Should().Equal(fails ? ["MarketExit"] : []);
    }

    [Theory]
    [InlineData(31, true)]
    [InlineData(30, false)]
    public void Judge_NumberComesBackUnderAnotherSymbol_HasNotEnded(int days, bool fails)
    {
        // Its last day under the symbol is the end of the stretch; a gap over the window breaks it.
        _spans.Add(new(Old, "XX", Last.AddDays(days), Last.AddDays(days)));
        // The filing was read for the day the stretch really ends on.
        _exchangeLast = fails ? Last : Last.AddDays(days);

        var result = Judge();

        // Within the window the stretch itself ends later.
        result.Baseline.LastSettledOn.Should().Be(fails ? Last : Last.AddDays(days));
        Failing(result).Should().Equal(fails ? ["MarketExit"] : []);
    }

    [Theory]
    [InlineData(-31, false)]
    [InlineData(-30, true)]
    [InlineData(30, true)]
    [InlineData(31, false)]
    public void Judge_OwnNumberEndsAtTheSameTime_KeepsTheGapWhateverIsFiled(int days, bool fails)
    {
        const string own = "000008200";
        _own.Add(own);
        _spans.Add(new(own, "CO2", new(2015, 1, 2), Last.AddDays(days)));

        var result = Judge();

        result.Exchange.Should().Be(OneForOneTestResult.Passed);
        Failing(result).Should().Equal(fails ? ["OwnNumbers"] : []);
        result.OwnCusipEnded.Should().Be(fails ? own : null);
    }

    [Theory]
    [InlineData(OwnCik, -400, true)]
    [InlineData(OldCik, 30, true)]
    [InlineData(OldCik, -401, false)]
    [InlineData(OwnCik, 31, false)]
    public void Judge_EitherRegistrantIsBankrupt_FailsWithinReach(string cik, int days, bool fails)
    {
        _lists[cik] = _lists[cik] with { Bankruptcies = [Last.AddDays(days)] };

        var result = Judge();

        Failing(result).Should().Equal(fails ? ["Solvency"] : []);
    }

    [Fact]
    public void Judge_AListIsNotRead_IsUnreadAndAskedFor()
    {
        _lists.Remove(OldCik);

        var result = Judge();

        (result.MarketExit, result.Solvency)
            .Should()
            .Be((OneForOneTestResult.Unread, OneForOneTestResult.Unread));
        result.FilingListsNeeded.Should().Equal(OldCik);
        result.Outcome.Should().Be(OneForOneOutcome.KeepGap);
    }

    [Theory]
    [InlineData(19, 5, false, false, true)]
    [InlineData(20, 4, false, false, true)]
    [InlineData(20, 5, true, false, true)]
    [InlineData(20, 5, false, true, true)]
    [InlineData(20, 5, false, false, false)]
    // Five are not one in twenty.
    [InlineData(101, 5, false, false, true)]
    public void Judge_Holders_NeedTwentyInCommonTheSuccessionBarAndNoHold(
        int common,
        int sameCount,
        bool together,
        bool late,
        bool fails
    )
    {
        _holders = new(new(200, 200, common, sameCount, 0, null), together, late);

        Failing(Judge()).Should().Equal(fails ? ["Holders"] : []);
    }

    [Fact]
    public void Judge_HoldersUnread_IsUnread()
    {
        _holders = null;

        Judge().Holders.Should().Be(OneForOneTestResult.Unread);
    }

    [Theory]
    [InlineData(LateCusipSequenceState.Missing)]
    [InlineData(LateCusipSequenceState.Undecided)]
    [InlineData(LateCusipSequenceState.Held)]
    public void Judge_LateQuartersAreNotClean_FailsThatTestAlone(LateCusipSequenceState state)
    {
        _late = new(state);

        var result = Judge();

        result.LatePositions.Should().Be(OneForOneTestResult.Failed);
        Failing(result).Should().Equal("LatePositions");
    }

    [Theory]
    [InlineData("none", LateCusipSequenceState.Missing)]
    [InlineData("inactive", LateCusipSequenceState.Missing)]
    [InlineData("unread quarter", LateCusipSequenceState.Undecided)]
    [InlineData("gap", LateCusipSequenceState.Undecided)]
    [InlineData("another day", LateCusipSequenceState.Undecided)]
    [InlineData("old figures", LateCusipSequenceState.Undecided)]
    [InlineData("held", LateCusipSequenceState.Held)]
    [InlineData("clean", LateCusipSequenceState.Clean)]
    [InlineData("nothing reported", LateCusipSequenceState.Clean)]
    public void Read_StoredSeries_IsCleanOnlyWhenEveryQuarterEndIsDecidedAndFree(
        string stored,
        LateCusipSequenceState expected
    )
    {
        var series = new LateCusipSeries
        {
            Cusip = Old,
            IsActive = stored != "inactive",
            LastSettledOn = stored == "another day" ? Last.AddDays(-1) : Last,
            ChainStatus =
                stored == "gap" ? LateCusipChainStatus.Gap : LateCusipChainStatus.Complete,
            StopsBefore = stored == "unread quarter" ? new(2023, 6, 30) : null,
        };
        (bool, int)[] quarters =
            stored == "nothing reported"
                ? []
                :
                [
                    (false, LateCusipRule.Version),
                    (
                        stored == "held",
                        stored == "old figures" ? LateCusipRule.Version - 1 : LateCusipRule.Version
                    ),
                ];

        LateCusipSequence
            .Read(stored == "none" ? null : series, Last, quarters)
            .State.Should()
            .Be(expected);
    }

    [Fact]
    public void IsRefusedAsOther_IssuerFiledANotice_IsAnotherCase()
    {
        _lists[OwnCik] = _lists[OwnCik] with { SuccessionNotices = [Last] };

        OtherRegistrant.IsRefusedAsOther(Verdicts(Evidence(), Case()).Single()).Should().BeFalse();
    }

    private static List<string> Failing(OneForOneContinuity result) =>
        Results(result)
            .Where(test => test.Result != OneForOneTestResult.Passed)
            .Select(test => test.Name)
            .ToList();

    private static List<string> Failed(OneForOneContinuity result) =>
        Results(result)
            .Where(test => test.Result == OneForOneTestResult.Failed)
            .Select(test => test.Name)
            .ToList();

    private static (string Name, OneForOneTestResult Result)[] Results(OneForOneContinuity row) =>
        [
            ("Predecessor", row.Predecessor),
            ("MarketExit", row.MarketExit),
            ("OwnNumbers", row.OwnNumbers),
            ("Solvency", row.Solvency),
            ("Holders", row.Holders),
            ("LatePositions", row.LatePositions),
            ("Exchange", row.Exchange),
        ];

    private OneForOneContinuity Judge()
    {
        var (evidence, judged) = (Evidence(), Case());
        var verdicts = Verdicts(evidence, judged);
        OtherRegistrant.IsRefusedAsOther(verdicts.Single()).Should().BeTrue();
        return OneForOneContinuityRule.Judge(
            evidence,
            judged,
            verdicts.Single(),
            verdicts,
            _late,
            _exchanges
                .Select(status => new ReorgExchangeFiling(
                    _exchangeCik,
                    _exchangeClass,
                    _exchangeLast,
                    status
                ))
                .ToList()
        );
    }

    private static IReadOnlyList<UnrecordedVerdict> Verdicts(
        UnrecordedVerdictEvidence evidence,
        UnrecordedVerdictCase judged
    ) => UnrecordedVerdictRule.Judge(evidence, [judged]);

    private UnrecordedVerdictCase Case() =>
        new(
            Issuer,
            Old,
            "CO",
            _class,
            IsFollowed: true,
            _holders
        );

    private UnrecordedVerdictEvidence Evidence()
    {
        var archive = new CusipSpanArchive(_spans);
        var statements = new SymbolStatements();
        foreach (var (issuerId, filedOn) in _statements)
            statements.Add("CO", issuerId, filedOn);
        return new UnrecordedVerdictEvidence
        {
            Archive = archive,
            Issuers = new Dictionary<Guid, CusipHandoverEvidence>
            {
                [Issuer] = new()
                {
                    IssuerId = Issuer,
                    MainTicker = "CO",
                    MainCusip = Main,
                    Archive = archive,
                    OwnCiks = new HashSet<string> { OwnCik },
                },
            },
            Statements = statements,
            OwnCusips = _own.ToLookup(_ => Issuer),
            CusipHolders = _own.ToLookup(cusip => cusip, _ => Issuer),
            CikHolders = new[] { (OwnCik, Issuer), (OldCik, Other) }.ToLookup(
                row => row.Item1,
                row => row.Item2
            ),
            Recorded = new Dictionary<(Guid, string), string> { [(Issuer, Main)] = "main" },
            OwnershipFilings = _filings.ToLookup(_ => Old),
            SearchedCusips = new HashSet<string> { Old },
            FilingLists = _lists,
        };
    }

    private static CusipClassReading Common(string designator, bool isDepositary = false) =>
        new(
            ListedSecurityType.CommonShares,
            designator,
            isDepositary,
            CusipClassSource.Registration
        )
        {
            Designator = designator,
            IsDepositary = isDepositary,
        };

    private static OwnershipFiling Names(string company, string filer, DateOnly filedOn) =>
        new(filedOn, company, new HashSet<string> { filer }, IsStored: true);

    private static RegistrantFilingList List(
        string cik,
        IReadOnlyCollection<DateOnly> exits = null
    ) => new(cik, DateOnly.MinValue, new(2026, 11, 30), [], [], [], exits ?? [], null);
}
