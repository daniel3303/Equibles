using System.Globalization;
using Equibles.Sec.Repositories;
using static Equibles.Sec.Repositories.MovedSymbolFacts;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Pins who owns a number whose symbol moved to another issuer, on the recorded settlement dates,
/// annual reports, directory entries and listing states of real funds and notes. A refusal no
/// recorded number meets today is a proven one with the single fact changed that the refusal is
/// about.
/// </summary>
public class MovedSymbolRuleTests
{
    private const string Etc = "Exchange Traded Concepts Trust";
    private const string Sprott = "Sprott Funds Trust";
    private const string Bitwise = "Bitwise Funds Trust";
    private const string Innovator = "Innovator ETFs Trust";
    private const string Sageworth = "Sageworth Trust Co";
    private const string VanEck = "VanEck Funds";
    private const string VanEckClo = "VanEck CLO Opportunities Fund";
    private const string Montreal = "Bank Of Montreal";
    private const string Ubs = "Ubs AG";
    private const string Edgar = "Quality EDGAR Solutions, LLC";
    private const string TidalThree = "Tidal Trust III";
    private const string TidalOne = "Tidal Trust I";
    private const string SponsorLei = "549300SPONSORCORP001";

    [Fact]
    public void Decide_EarlierNumberOfAFundWithOneLeiUnderBothTrusts_IsTheNewTrusts() =>
        ShouldBeProven(Urnm().Decide("301505715", Etc), MovedSymbolProof.SameFundLei, Sprott);

    [Fact]
    public void Decide_EarlierNumberOfAFundThatTradedThroughTheChange_IsTheNewTrusts()
    {
        var verdict = Bitq().Decide("301505624", Etc);

        ShouldBeProven(verdict, MovedSymbolProof.Continuous, Bitwise);
        verdict.Symbol.Should().Be("BITQ");
        verdict.FirstSettledOn.Should().Be(new DateOnly(2021, 5, 14));
        verdict.LastSettledOn.Should().Be(new DateOnly(2025, 10, 27));
    }

    [Theory]
    [InlineData("85208P303", Sprott)]
    [InlineData("09175C103", Bitwise)]
    public void Decide_OwnersReportNamesTheSymbolWhileTheNumberSettled_IsTheOwners(
        string cusip,
        string owner
    ) =>
        ShouldBeProven(
            (owner == Sprott ? Urnm() : Bitq()).Decide(cusip, Etc),
            MovedSymbolProof.Report,
            owner
        );

    [Fact]
    public void Decide_AnotherFundStatesTheWrongLei_StillFollowsTheReport()
    {
        // Another registrant's portfolio report states this fund's LEI; only the symbol's own
        // reports speak of the symbol.
        var records = Grny().PortfolioLei("S000099999", "2549006IMQU1DGTKW325");

        ShouldBeProven(records.Decide("886364231", Edgar), MovedSymbolProof.Report, TidalThree);
    }

    [Fact]
    public void Decide_OnlyTheNumberBeforeWasTheListers_Refuses() =>
        // The fund left Innovator for another trust that week, and the directory still names
        // Innovator. The number's family has only the sibling fund that left with it.
        ShouldBeRefused(
            Ffty().Decide("14016P206", Sageworth),
            MovedSymbolRefusal.NumberFamilyNotTheirs,
            Innovator
        );

    [Fact]
    public void Decide_FundWhoseNumberFamilyIsTheOwners_IsTheOwners() =>
        ShouldBeProven(Indz().Decide("92107P764", VanEckClo), MovedSymbolProof.Family, VanEck);

    [Fact]
    public void Decide_NoteThatSettledOnAfterItsOldListingStopped_IsTheOwners() =>
        ShouldBeProven(
            Smhd().LastTrade(Ubs, "SMHD", "2026-09-04").Decide("06367V717", Ubs),
            MovedSymbolProof.Family,
            Montreal
        );

    [Fact]
    public void OwnerOf_NumberAlreadyOnItsOwner_NamesTheOwner()
    {
        Bitq().OwnerOf("301505624").Should().Be(Records.Issuer(Bitwise));
        Ffty().OwnerOf("45782C102").Should().Be(Records.Issuer(Innovator));
    }

    [Fact]
    public void Decide_NumberTheArchiveNeverStates_HasNoVerdict() =>
        Urnm().Decide("037833100", Etc).Should().BeNull();

    [Fact]
    public void Decide_TwoNumbersSettleUnderTheSymbolAtOnce_Refuses() =>
        ShouldBeRefused(
            Grny().Span("886364999", "GRNY", "2025-01-02", "2025-06-30").Decide("886364231", Edgar),
            MovedSymbolRefusal.TwoNumbersAtOnce
        );

    [Fact]
    public void Decide_RecordedIssuerStillListsTheSymbol_RefusesAndNamesTheReportingTrust() =>
        ShouldBeRefused(
            new Records()
                .Span("61774R825", "EVSD", "2024-06-18", "2026-11-27")
                .Gone("Morgan Stanley ETF Trust", "EVSD")
                .Live("Everside Health Group, Inc.", "EVSD", cusip: "61774R825")
                .Report(
                    "EVSD",
                    "S000084183",
                    "Morgan Stanley ETF Trust",
                    "254900H1WCGW58VEGZ62",
                    "2024-09-30"
                )
                .Decide("61774R825", "Everside Health Group, Inc."),
            MovedSymbolRefusal.StillListedHere,
            "Morgan Stanley ETF Trust"
        );

    [Theory]
    [InlineData("NVDA", "67066G104", "Nvidia Corp", "S000076107", "2023-03-31")]
    [InlineData("CORZ", "21874A106", "Core Scientific, Inc.", "S000095067", "2026-03-31")]
    public void Decide_AFundsReportGivesACompanysSymbolByMistake_MovesNothing(
        string symbol,
        string cusip,
        string company,
        string series,
        string period
    ) =>
        ShouldBeRefused(
            new Records()
                .Span(cusip, symbol, "2017-06-16", "2026-11-30")
                .Live(company, symbol, reference: false, cusip: cusip)
                .Report(symbol, series, "Investment Managers Series Trust II", SponsorLei, period)
                .Decide(cusip, company),
            MovedSymbolRefusal.StillListedHere,
            "Investment Managers Series Trust II"
        );

    [Fact]
    public void Decide_ReportsOfTwoRegistrantsNameTheSymbol_Refuses() =>
        ShouldBeRefused(
            Grny()
                .Report("GRNY", "S000099999", Sprott, SponsorLei, "2025-12-31")
                .Decide("886364231", Edgar),
            MovedSymbolRefusal.TwoRegistrants
        );

    [Fact]
    public void Decide_RecordedIssuersOwnReportsNameTheSymbol_Refuses() =>
        // The symbol was reused by another fund a year after this one ended.
        ShouldBeRefused(
            new Records()
                .Span("886364678", "SPAX", "2021-06-25", "2025-04-04")
                .Span("26923V431", "SPAX", "2026-06-16", "2026-11-30")
                .Live("ETF Opportunities Trust", "SPAX")
                .Gone(TidalOne, "SPAX")
                .Report(
                    "SPAX",
                    "S000072268",
                    TidalOne,
                    "549300QD1W3TD8YH2H03",
                    "2022-04-30",
                    "2023-04-30",
                    "2024-04-30"
                )
                .Directory("SPAX", "S000105501", "ETF Opportunities Trust")
                .PortfolioLei("S000105501", "254900WAJRGP6YIRW583")
                .Decide("886364678", TidalOne),
            MovedSymbolRefusal.ReportsNameThisIssuer
        );

    [Fact]
    public void Decide_ReportingRegistrantIsNotTracked_Refuses()
    {
        var verdict = new Records()
            .Span("75605A108", "DIVY", "2017-06-15", "2020-09-24")
            .Span("886364793", "DIVY", "2023-04-04", "2026-11-03")
            .Live(TidalOne, "DIVY")
            .Gone(Edgar, "DIVY")
            .ReportOfUntracked(
                "DIVY",
                "S000043912",
                "1573496",
                "549300PVEBE2DX622963",
                "2018-10-31",
                "2019-10-31"
            )
            .Report(
                "DIVY",
                "S000070511",
                TidalOne,
                "549300GE3V0GYJ131M18",
                "2023-11-30",
                "2024-11-30"
            )
            .Decide("75605A108", Edgar);

        ShouldBeRefused(verdict, MovedSymbolRefusal.RegistrantNotTracked);
    }

    [Fact]
    public void Decide_StillListedHereAndAnUntrackedRegistrantReportsTheSymbol_NamesItsCik()
    {
        var verdict = new Records()
            .Span("67066G104", "NVDA", "2017-06-16", "2026-11-30")
            .Live("Nvidia Corp", "NVDA", cusip: "67066G104")
            .ReportOfUntracked("NVDA", "S000076107", "1587982", null, "2023-03-31")
            .Decide("67066G104", "Nvidia Corp");

        ShouldBeRefused(verdict, MovedSymbolRefusal.StillListedHere);
        verdict.UntrackedCik.Should().Be("1587982");
    }

    [Fact]
    public void Decide_ReportingTrustHasNoListingOfTheSymbol_Refuses() =>
        ShouldBeRefused(
            new Records()
                .Span("53656F474", "DIVZ", "2021-02-02", "2025-06-16")
                .Span("210322731", "DIVZ", "2025-06-17", "2026-11-30")
                .Live("RBB Fund Trust", "DIVZ")
                .Gone("Elevation Series Trust", "DIVZ")
                .Gone("Core Alternative Capital", "DIVZ")
                .Report(
                    "DIVZ",
                    "S000070814",
                    "Listed Funds Trust",
                    "549300HDZ3ZBMFM40D82",
                    "2021-12-31",
                    "2024-12-31"
                )
                .Report(
                    "DIVZ",
                    "S000092120",
                    "Elevation Series Trust",
                    "529900CY0X91VL5PJ024",
                    "2025-12-31"
                )
                .Decide("53656F474", "Core Alternative Capital"),
            MovedSymbolRefusal.OwnerHasNoListing,
            "Listed Funds Trust"
        );

    [Fact]
    public void Decide_OwnersSecurityStatesAnotherNumber_Refuses() =>
        ShouldBeRefused(
            Grny(ownersCusip: "886364999").Decide("886364231", Edgar),
            MovedSymbolRefusal.OwnerHasAnotherNumber,
            TidalThree
        );

    [Fact]
    public void Decide_TwoIssuersListTheSymbolAndNoReportSpeaks_Refuses() =>
        ShouldBeRefused(
            Smhd()
                .Live("Another Bank", "SMHD")
                .LastTrade(Ubs, "SMHD", "2026-09-04")
                .Decide("06367V717", Ubs),
            MovedSymbolRefusal.NoSingleLister
        );

    [Fact]
    public void Decide_LaterNumberAndNoFundRecordOfTheSymbol_Refuses() =>
        ShouldBeRefused(
            Smhd().LastTrade(Ubs, "SMHD", "2026-09-04").Decide("90274D838", Ubs),
            MovedSymbolRefusal.LaterNumber,
            Montreal
        );

    [Fact]
    public void Decide_CompanyUsedTheFundsSymbolFirst_Refuses() =>
        ShouldBeRefused(
            new Records()
                .Span("550424105", "LAZR", "2020-12-03", "2024-11-21")
                .Span("550424303", "LAZR", "2024-11-22", "2025-12-24")
                .Span("87975E743", "LAZR", "2026-07-01", "2026-11-24")
                .Live("Tema ETF Trust", "LAZR")
                .Gone("Luminar Technologies, Inc.", "LAZR")
                .Directory("LAZR", "S000105991", "Tema ETF Trust")
                .PortfolioLei("S000105991", "529900C3KPZQJ9ZXVQ65")
                .Decide("550424105", "Luminar Technologies, Inc."),
            MovedSymbolRefusal.EarlierUser,
            "Tema ETF Trust"
        );

    [Fact]
    public void Decide_NumbersOfOtherFundsLieBetween_Refuses() =>
        ShouldBeRefused(
            new Records()
                .Span("18383Q796", "SEA", "2017-06-16", "2018-04-09")
                .Span("73936Q579", "SEA", "2018-04-10", "2018-05-08")
                .Span("46138G607", "SEA", "2018-06-05", "2020-01-28")
                .Span("26922B865", "SEA", "2022-01-24", "2026-11-30")
                .Live("ETF Series Solutions", "SEA")
                .Gone("Little Harbor Advisors, LLC", "SEA")
                .Report(
                    "SEA",
                    "S000060821",
                    "Invesco Exchange-Traded Fund Trust II",
                    "5493007EPP9DZYJ67J52",
                    "2018-08-31",
                    "2019-08-31"
                )
                .Report(
                    "SEA",
                    "S000072692",
                    "ETF Series Solutions",
                    "54930042C14KZNH0Z454",
                    "2022-12-31"
                )
                .Decide("18383Q796", "Little Harbor Advisors, LLC"),
            MovedSymbolRefusal.NotTheNumberBefore,
            "ETF Series Solutions"
        );

    [Fact]
    public void Decide_SymbolLayUnusedForYears_Refuses() =>
        ShouldBeRefused(
            new Records()
                .Span("00509T102", "GOP", "2017-10-19", "2018-04-26")
                .Span("886364181", "GOP", "2025-03-26", "2026-11-24")
                .Live(TidalOne, "GOP")
                .Gone(Edgar, "GOP")
                .Report(
                    "GOP",
                    "S000056879",
                    "Listed Funds Trust",
                    "549300730EBZIJWERH44",
                    "2018-08-31"
                )
                .Report("GOP", "S000088364", TidalOne, "254900XGL8DAJISHEF68", "2025-09-30")
                .Decide("00509T102", Edgar),
            MovedSymbolRefusal.GapTooLong,
            TidalOne
        );

    [Theory]
    [InlineData("a step no fund makes in a day")]
    [InlineData("days without a trade")]
    [InlineData("no stored close")]
    public void Decide_TradingDidNotGoOnThroughTheChange_IsNotContinuous(string broken)
    {
        // The day before the change is the one altered or left out. The earlier trust's reports
        // stop before the number began here, so nothing else speaks.
        var records = Bitq(
            broken switch
            {
                "a step no fund makes in a day" =>
                [
                    ("2025-10-20", 28.92m),
                    ("2025-10-21", 27.85m),
                    ("2025-10-22", 25.94m),
                    ("2025-10-23", 26.89m),
                    ("2025-10-24", 28.72m),
                    ("2025-10-27", 2.94m),
                    ("2025-10-28", 29.08m),
                ],
                "days without a trade" =>
                [
                    ("2025-10-15", 30.43m),
                    ("2025-10-16", 28.48m),
                    ("2025-10-17", 28.03m),
                    ("2025-10-20", 28.92m),
                    ("2025-10-21", 27.85m),
                    ("2025-10-28", 29.08m),
                    ("2025-10-29", 28.52m),
                ],
                _ => [],
            },
            reportPeriods: ["2026-03-31"]
        );

        ShouldBeRefused(records.Decide("301505624", Etc), MovedSymbolRefusal.TradingBroke, Bitwise);
    }

    [Fact]
    public void Decide_DirectoryGivesTheSymbolToAnotherTrust_Refuses() =>
        ShouldBeRefused(
            Indz(directoryOwner: Sprott).Decide("92107P764", VanEckClo),
            MovedSymbolRefusal.DirectoryNamesAnother,
            VanEck
        );

    [Fact]
    public void Decide_AnotherTrustReportedTheSymbolSince_Refuses() =>
        ShouldBeRefused(
            Indz()
                .Report("INDZ", "S000099999", Sprott, SponsorLei, "2026-12-31")
                .Decide("92107P764", VanEckClo),
            MovedSymbolRefusal.ReportsNameAnother,
            VanEck
        );

    [Fact]
    public void Decide_NumberFamilyIsNotTheListers_Refuses() =>
        ShouldBeRefused(
            new Records()
                .Span("53656F169", "SEPQ", "2026-08-24", "2026-11-24")
                .Live("Shelton Tactical Growth & Income ETF", "SEPQ")
                .Gone("Listed Funds Trust", "SEPQ")
                .Decide("53656F169", "Listed Funds Trust"),
            MovedSymbolRefusal.NumberFamilyNotTheirs,
            "Shelton Tactical Growth & Income ETF"
        );

    [Theory]
    [InlineData("2026-11-10")]
    [InlineData(null)]
    public void Decide_NoteMayHaveSettledOnlyWhileItsOldListingTraded_Refuses(string lastTrade)
    {
        var records = Smhd();
        if (lastTrade != null)
            records.LastTrade(Ubs, "SMHD", lastTrade);

        ShouldBeRefused(records.Decide("06367V717", Ubs), MovedSymbolRefusal.NotOutlived, Montreal);
    }

    private static void ShouldBeProven(
        MovedSymbolVerdict verdict,
        MovedSymbolProof proof,
        string owner
    )
    {
        verdict.Refusal.Should().BeNull();
        verdict.Proof.Should().Be(proof);
        verdict.ToIssuerId.Should().Be(Records.Issuer(owner));
    }

    private static void ShouldBeRefused(
        MovedSymbolVerdict verdict,
        MovedSymbolRefusal refusal,
        string pointsTo = null
    )
    {
        verdict.Proof.Should().BeNull();
        verdict.Refusal.Should().Be(refusal);
        verdict.ToIssuerId.Should().Be(pointsTo == null ? null : Records.Issuer(pointsTo));
    }

    private static Records Urnm() =>
        new Records()
            .Span("301505715", "URNM", "2019-12-06", "2022-04-25")
            .Span("85208P303", "URNM", "2022-04-26", "2026-11-23")
            .Live(Sprott, "URNM")
            .Gone(Etc, "URNM")
            .Report("URNM", "S000066759", Etc, "5493005TVT7IVX82QV02", "2020-08-31", "2021-08-31")
            .Report(
                "URNM",
                "S000075060",
                Sprott,
                "5493005TVT7IVX82QV02",
                "2022-08-31",
                "2023-12-31",
                "2024-12-31",
                "2025-12-31"
            );

    private static Records Bitq() =>
        Bitq(
            [
                ("2025-10-15", 30.43m),
                ("2025-10-16", 28.48m),
                ("2025-10-17", 28.03m),
                ("2025-10-20", 28.92m),
                ("2025-10-21", 27.85m),
                ("2025-10-22", 25.94m),
                ("2025-10-23", 26.89m),
                ("2025-10-24", 28.72m),
                ("2025-10-27", 29.45m),
                ("2025-10-28", 29.08m),
                ("2025-10-29", 28.52m),
            ],
            ["2022-03-31", "2023-03-31", "2024-03-31", "2025-03-31"]
        );

    private static Records Bitq((string Day, decimal Close)[] closes, string[] reportPeriods) =>
        new Records()
            .Span("301505624", "BITQ", "2021-05-14", "2025-10-27")
            .Span("09175C103", "BITQ", "2025-10-28", "2026-11-30")
            .Live(Bitwise, "BITQ")
            .Gone(Etc, "BITQ")
            .Report("BITQ", "S000071591", Etc, "549300J7008YMI4U1W02", reportPeriods)
            .Report("BITQ", "S000093581", Bitwise, "529900RV5VBFAXYSZE05", "2025-12-31")
            .Directory("BITQ", "S000093581", Bitwise)
            .Closes(Bitwise, "BITQ", "301505624", closes);

    private static Records Grny(string ownersCusip = null) =>
        new Records()
            .Span("886364231", "GRNY", "2024-11-08", "2026-11-23")
            .Live(TidalThree, "GRNY", cusip: ownersCusip)
            .Gone(Edgar, "GRNY")
            .Report("GRNY", "S000088227", TidalThree, "2549006IMQU1DGTKW325", "2025-10-31")
            .Directory("GRNY", "S000088227", TidalThree);

    private static Records Ffty() =>
        new Records()
            .Span("45782C102", "FFTY", "2017-11-21", "2026-04-27")
            .Span("14016P206", "FFTY", "2026-04-28", "2026-11-19")
            .Span("14016P107", "BOUT", "2026-04-28", "2026-10-27")
            .Live(Innovator, "FFTY")
            .Gone(Sageworth, "FFTY")
            .Live(Innovator, "BOUT")
            .Gone(Sageworth, "BOUT")
            .Report(
                "FFTY",
                "S000047761",
                Innovator,
                "549300QQTQDDIU5RFC17",
                "2023-10-31",
                "2024-10-31",
                "2025-10-31"
            )
            .Directory("FFTY", "S000047761", Innovator);

    private static Records Indz(string directoryOwner = VanEck) =>
        new Records()
            .Span("92107P764", "INDZ", "2026-02-20", "2026-11-12")
            .Span("92107P772", "EMBX", "2025-10-07", "2026-11-25")
            .Span("92107P780", "NODE", "2025-05-15", "2026-11-20")
            .Live(VanEck, "INDZ")
            .Gone(VanEckClo, "INDZ")
            .Live(VanEck, "EMBX")
            .Live(VanEck, "NODE")
            .Directory("INDZ", "S000096628", directoryOwner)
            .Directory("EMBX", "S000094755", VanEck)
            .Directory("NODE", "S000091510", VanEck);

    private static Records Smhd() =>
        new Records()
            .Span("90274D838", "SMHD", "2017-06-16", "2020-01-28")
            .Span("06367V717", "SMHD", "2026-08-05", "2026-11-27")
            .Span("06367V725", "SMHU", "2026-08-05", "2026-11-25")
            .Span("06367V733", "BRZD", "2026-08-21", "2026-11-30")
            .Live(Montreal, "SMHD")
            .Gone(Ubs, "SMHD")
            .Live(Montreal, "SMHU")
            .Live(Montreal, "BRZD");

    /// <summary>The stored rows of one case, written the way the regulators' files state them.</summary>
    private sealed class Records
    {
        private readonly List<Stretch> _spans = [];
        private readonly List<Listing> _listings = [];
        private readonly List<DirectoryFund> _directory = [];
        private readonly List<AnnualReport> _reports = [];
        private readonly List<PortfolioLei> _leis = [];
        private readonly List<LastTrade> _lastTrades = [];
        private readonly List<ChangeClose> _closes = [];
        private readonly HashSet<string> _issuers = [];

        public static Guid Issuer(string name)
        {
            var id = new byte[16];
            System.Text.Encoding.UTF8.GetBytes(name).Take(16).ToArray().CopyTo(id, 0);
            // Two trusts can share their first sixteen letters.
            id[15] = (byte)name.Length;
            return new Guid(id);
        }

        public Records Span(string cusip, string symbol, string first, string last)
        {
            _spans.Add(
                new Stretch
                {
                    Cusip = cusip,
                    Symbol = symbol,
                    First = Day(first),
                    Last = Day(last),
                }
            );
            return this;
        }

        public Records Live(
            string issuer,
            string ticker,
            bool reference = true,
            string cusip = null
        ) => List(issuer, ticker, active: true, reference, cusip);

        public Records Gone(string issuer, string ticker) =>
            List(issuer, ticker, active: false, reference: false, cusip: null);

        public Records Directory(string ticker, string series, string issuer)
        {
            _directory.Add(
                new DirectoryFund
                {
                    SeriesId = series,
                    EquityIssuerId = Issuer(issuer),
                    Ticker = ticker,
                }
            );
            return this;
        }

        public Records PortfolioLei(string series, string lei)
        {
            _leis.Add(new PortfolioLei { SeriesId = series, Lei = lei });
            return this;
        }

        public Records Report(
            string ticker,
            string series,
            string issuer,
            string lei,
            params string[] periods
        )
        {
            _issuers.Add(issuer);
            return ReportOfUntracked(ticker, series, issuer, lei, periods);
        }

        public Records ReportOfUntracked(
            string ticker,
            string series,
            string cik,
            string lei,
            params string[] periods
        )
        {
            _reports.AddRange(
                periods.Select(period => new AnnualReport
                {
                    Ticker = ticker,
                    SeriesId = series,
                    RegistrantCik = cik,
                    Lei = lei,
                    Period = Day(period),
                })
            );
            return this;
        }

        public Records LastTrade(string issuer, string ticker, string day)
        {
            _lastTrades.Add(
                new LastTrade { EquityListingId = ListingOf(issuer, ticker), Date = Day(day) }
            );
            return this;
        }

        public Records Closes(
            string issuer,
            string ticker,
            string cusip,
            (string Day, decimal Close)[] closes
        )
        {
            _closes.AddRange(
                closes.Select(close => new ChangeClose
                {
                    EquityListingId = ListingOf(issuer, ticker),
                    Cusip = cusip,
                    Date = Day(close.Day),
                    Close = close.Close,
                })
            );
            return this;
        }

        public MovedSymbolVerdict Decide(string cusip, string recordedOn) =>
            MovedSymbolRule.Decide(Facts(), cusip, Issuer(recordedOn));

        public Guid? OwnerOf(string cusip) => MovedSymbolRule.OwnerOf(Facts(), cusip);

        private MovedSymbolFacts Facts()
        {
            var facts = new MovedSymbolFacts(
                [],
                _spans,
                _listings,
                _directory,
                _reports,
                _leis,
                // A registrant's name stands in for its CIK.
                _issuers.Select(name => new IssuerCik { Cik = name, EquityIssuerId = Issuer(name) })
            );
            facts.AddPrices(_lastTrades, _closes);
            return facts;
        }

        private Records List(
            string issuer,
            string ticker,
            bool active,
            bool reference,
            string cusip
        )
        {
            _listings.Add(
                new Listing
                {
                    Id = Guid.NewGuid(),
                    EquityIssuerId = Issuer(issuer),
                    Ticker = ticker,
                    Active = active,
                    IsReferenceListed = reference,
                    SecurityCusip = cusip,
                }
            );
            return this;
        }

        private Guid ListingOf(string issuer, string ticker) =>
            _listings
                .Single(listing =>
                    listing.EquityIssuerId == Issuer(issuer) && listing.Ticker == ticker
                )
                .Id;

        private static DateOnly Day(string day) =>
            DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    }
}
