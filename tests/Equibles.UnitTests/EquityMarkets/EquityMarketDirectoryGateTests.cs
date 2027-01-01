using Equibles.CommonStocks.Data.Models;
using Equibles.EquityMarkets.BusinessLogic.Directory;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Equibles.Integrations.Gleif.Models;

namespace Equibles.UnitTests.EquityMarkets;

/// <summary>
/// Contract: a row is the market's own share listing when FIRDS records the ISIN as a live share on one of the
/// market's venues and the home decision agrees, taken by the directory's stated primary market when it states one
/// (unless FIRDS places the home in another country) and by FIRDS' relevant venue otherwise.
/// </summary>
public class EquityMarketDirectoryGateTests
{
    [Theory]
    [InlineData("euronext-paris", "XPAR", null, "XPAR", "XPAR", "FR", true)]
    [InlineData("euronext-paris", "XPAR", null, "XPAR", "ALXP", "FR", true)]
    [InlineData("euronext-paris", "XPAR", null, "XPAR", "XAMS", "NL", false)]
    [InlineData("euronext-paris", "XPAR", null, "XAMS", "XPAR", "FR", false)]
    [InlineData("euronext-paris", "XAMS", null, "XPAR", "XPAR", "FR", false)]
    [InlineData("euronext-paris", "XPAR", "XAMS", "XPAR", "XPAR", "FR", false)]
    [InlineData("xetra", "XETR", "XFRA", "XETA", "FRAA", "DE", true)]
    [InlineData("xetra", "XETR", "XFRA", "XETA", "MUNB", "DE", true)]
    [InlineData("xetra", "XETR", "FRAB", "XETB", "XGAT", "DE", true)]
    [InlineData("xetra", "XETR", "XFRA", "XETA", "XETA", "LV", true)]
    [InlineData("xetra", "XETR", null, "XETA", "XETA", "LV", true)]
    [InlineData("xetra", "XETR", null, "XETA", "FRAA", "DE", true)]
    [InlineData("xetra", "XETR", "XFRA", "XETA", "WBAH", "AT", false)]
    [InlineData("xetra", "XETR", "XWBO", "XETB", "FRAB", "DE", false)]
    [InlineData("xetra", "XETR", "XNAS", "XETA", "HAMB", "DE", false)]
    [InlineData("xetra", "XETR", null, "XETA", "MUNB", "DE", true)]
    [InlineData("xetra", "XETR", "XHAN", "XETA", "FRAA", "DE", true)]
    [InlineData("xetra", "XETR", "XSTU", "XETA", "XETA", "DE", true)]
    [InlineData("xetra", "XETR", "MUNB", "XETB", "MUNB", "DE", true)]
    [InlineData("xetra", "XETR", "XNYS", "XETB", "FRAB", "DE", false)]
    [InlineData("xetra", "XETR", "XFRA", "XPAR", "FRAA", "DE", false)]
    [InlineData("xetra", "XETR", "XFRA", "XETR", "FRAA", "DE", false)]
    [InlineData("nasdaq-stockholm", "XSTO", null, "DSTO", "XSTO", "SE", true)]
    [InlineData("nasdaq-stockholm", "XSTO", null, "XSTO", "MSTO", "SE", true)]
    [InlineData("nasdaq-stockholm", "XSTO", null, "XSTO", "XHEL", "FI", false)]
    [InlineData("nasdaq-stockholm", "FNSE", null, "DNSE", "MNSE", "SE", true)]
    [InlineData("nasdaq-stockholm", "FNSE", null, "SSME", "SSME", "SE", true)]
    [InlineData("nasdaq-stockholm", "FNSE", null, "FNSE", "XSTO", "SE", true)]
    [InlineData("nasdaq-stockholm", "XSTO", null, "XSTO", "SSME", "SE", true)]
    [InlineData("nasdaq-stockholm", "XSTO", null, "XSTO", "XCSE", "DK", false)]
    [InlineData("nasdaq-helsinki", "FNFI", null, "FSME", "FSME", "FI", true)]
    [InlineData("nasdaq-copenhagen", "XCSE", null, "DCSE", "XCSE", "DK", true)]
    [InlineData("nasdaq-copenhagen", "FNDK", null, "DSME", "DNDK", "DK", true)]
    [InlineData("bme", "XMAD", null, "DMAD", "XMAD", "ES", true)]
    [InlineData("bme", "XMAD", null, "XMAD", "DMAD", "ES", true)]
    [InlineData("bme", "XMAD", null, "XMAD", "XAMS", "NL", false)]
    [InlineData("bme", "XMAD", null, "XMAD", "XLON", "GB", false)]
    [InlineData("gpw", "XWAR", null, "XWAR", "XWAR", "PL", true)]
    [InlineData("gpw", "XWAR", null, "XWAR", "XPAR", "FR", false)]
    [InlineData("gpw", "XNCO", null, "XWAR", "XWAR", "PL", false)]
    [InlineData("lse", "XLON", null, "XLON", "XLON", "GB", true)]
    [InlineData("lse", "AIMX", null, "AIMX", "AIMX", "GB", true)]
    [InlineData("lse", "AIMX", null, "AIMX", "XLON", "GB", true)]
    [InlineData("lse", "XLON", null, "XLON", "AIMX", "GB", true)]
    [InlineData("lse", "XLON", null, "XLOM", "XLON", "GB", false)]
    [InlineData("lse", "XLON", null, "XLON", "XLOM", "GB", false)]
    [InlineData("lse", "XLON", null, "XLON", "XSTO", "SE", false)]
    public void IsHomeShare_CombinesTheDirectorysPrimaryMarketWithFirds(
        string marketCode,
        string rowMic,
        string statedPrimaryMarket,
        string firdsMic,
        string relevantVenue,
        string competentAuthority,
        bool expected
    )
    {
        var market = EquityMarketCatalog.TryGet(marketCode);
        var row = Row(rowMic, statedPrimaryMarket);
        var firds = Firds(firdsMic, relevantVenue, competentAuthority);
        EquityMarketDirectoryGate.IsHomeShare(market, row, firds).Should().Be(expected);
    }

    [Fact]
    public void IsHomeShare_RefusesAMissingOrForeignFirdsLine()
    {
        var market = EquityMarketCatalog.TryGet("euronext-paris");
        var row = Row("XPAR", null);
        EquityMarketDirectoryGate.IsHomeShare(market, row, null).Should().BeFalse();
        var other = Firds("XPAR", "XPAR", "FR");
        other.Isin = "FR0000120073";
        EquityMarketDirectoryGate.IsHomeShare(market, row, other).Should().BeFalse();
        var gate = () =>
            EquityMarketDirectoryGate.IsHomeShare(null, row, Firds("XPAR", "XPAR", "FR"));
        gate.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void IsHomeShare_TakesTheIssuerRequestedLineWhenFirdsHomesTheShareOnAVenueTheIssuerNeverSought()
    {
        // A new Madrid ISIN that a German venue traded first: FIRDS homes it there, the issuer sought only Madrid.
        var market = EquityMarketCatalog.TryGet("bme");
        var row = Row("XMAD", null);
        var firds = Line("XMAD", "EQTB", true, "DE");
        List<FirdsInstrumentRecord> lines =
        [
            firds,
            Line("DMAD", "EQTB", true, "DE"),
            Line("EQTB", "EQTB", false, "DE"),
            Line("DUSB", "EQTB", false, "DE"),
        ];

        EquityMarketDirectoryGate.IsHomeShare(market, row, firds).Should().BeFalse();
        EquityMarketDirectoryGate.IsHomeShare(market, row, firds, lines).Should().BeTrue();
        EquityMarketDirectoryGate
            .IsHomeShare(market, Row("XMAD", "XMAD"), firds, lines)
            .Should()
            .BeTrue();
        EquityMarketDirectoryGate
            .IsHomeShare(EquityMarketCatalog.TryGet("xetra"), Row("XETR", null), firds, lines)
            .Should()
            .BeFalse("the share has no line on Xetra's own venues");

        var unflagged = Line("DMAD", "EQTB", null, "DE");
        EquityMarketDirectoryGate
            .IsHomeShare(
                market,
                row,
                unflagged,
                [unflagged, firds, Line("EQTB", "EQTB", false, "DE")]
            )
            .Should()
            .BeTrue(
                "any line the issuer sought on the market grants it, not only the one looked up first"
            );
        EquityMarketDirectoryGate
            .IsHomeShare(market, row, firds, [.. lines, Line("XETB", "EQTB", false, "DE")])
            .Should()
            .BeTrue("Xetra homes a share only where the issuer sought a German admission");
    }

    [Theory]
    [InlineData("CA03753D1042")]
    [InlineData("US0378331005")]
    [InlineData("JP3633400001")]
    public void IsHomeShare_LeavesTheRequestRuleToSharesIssuedWhereFirdsSeesEveryHome(string isin)
    {
        // A Canadian issuer's requested Paris line may be secondary to a Toronto home that no FIRDS register reports.
        var market = EquityMarketCatalog.TryGet("euronext-paris");
        var row = Row("ALXP", null);
        var firds = Line("ALXP", "FRAB", true, "DE");
        var unsought = Line("FRAB", "FRAB", false, "DE");
        EquityMarketDirectoryGate
            .IsHomeShare(market, row, firds, [firds, unsought])
            .Should()
            .BeTrue();

        row.Isin = isin;
        firds.Isin = isin;
        unsought.Isin = isin;
        EquityMarketDirectoryGate
            .IsHomeShare(market, row, firds, [firds, unsought])
            .Should()
            .BeFalse();
    }

    [Fact]
    public void IsHomeShare_AdmitsAGrowthTransferWhoseRelevantVenueIsAnUnsoughtMtf()
    {
        var market = EquityMarketCatalog.TryGet("euronext-paris");
        var firds = Line("ALXP", "SGMU", true, "FR");
        List<FirdsInstrumentRecord> lines = [firds, Line("SGMU", "SGMU", false, "FR")];

        EquityMarketDirectoryGate.IsHomeShare(market, Row("ALXP", null), firds).Should().BeFalse();
        EquityMarketDirectoryGate
            .IsHomeShare(market, Row("ALXP", null), firds, lines)
            .Should()
            .BeTrue();
    }

    [Fact]
    public void IsHomeShare_LeavesTheRequestRuleWhenAnotherHomeIsPossible()
    {
        var market = EquityMarketCatalog.TryGet("euronext-paris");
        var row = Row("ALXP", null);
        var firds = Line("ALXP", "SGMU", true, "FR");
        var unsought = Line("SGMU", "SGMU", false, "FR");
        bool Gate(params FirdsInstrumentRecord[] others) =>
            EquityMarketDirectoryGate.IsHomeShare(market, row, firds, [firds, .. others]);

        Gate(unsought).Should().BeTrue();
        Gate(unsought, Line("XMAD", "SGMU", true, "FR"))
            .Should()
            .BeFalse("the issuer also sought Madrid, so Paris is not its only home");
        Gate(unsought, Line("XMAD", "SGMU", null, "FR"))
            .Should()
            .BeFalse("an unknown flag elsewhere counts as sought");
        Gate(Line("SGMU", "SGMU", null, "FR"))
            .Should()
            .BeFalse("the relevant line's flag is unknown");
        Gate(Line("SGMU", "SGMU", true, "FR"))
            .Should()
            .BeFalse("the issuer sought the relevant venue");
        Gate().Should().BeFalse("FIRDS states no line on the relevant venue");

        var firstNorth = Line("ALXP", "FNSE", true, "SE");
        EquityMarketDirectoryGate
            .IsHomeShare(market, row, firstNorth, [firstNorth, Line("FNSE", "FNSE", false, "SE")])
            .Should()
            .BeFalse("Stockholm homes the share through its own First North line");

        var london = Line("XLON", "XLON", true, "GB");
        london.Authority = "FCA";
        Gate(unsought, london).Should().BeFalse("the FCA register homes the share in London");

        var unknownHere = Line("ALXP", "SGMU", null, "FR");
        EquityMarketDirectoryGate
            .IsHomeShare(market, row, unknownHere, [unknownHere, unsought])
            .Should()
            .BeFalse("only an explicit request grants a home");
    }

    [Theory]
    [InlineData("CEOGES", true)]
    [InlineData("EYAYFT", true)]
    [InlineData("ESVUFR", false)]
    [InlineData("CIOGES", false)]
    public void ProductLine_IsAnyLiveFundOrNoteLineOnTheMarketWhateverItsHomeVenue(
        string cfi,
        bool admitted
    )
    {
        var xetra = EquityMarketCatalog.TryGet("xetra");
        var row = Row("XETR", statedPrimaryMarket: "XLON");
        var firds = Firds("XETA", relevantVenue: "XLON", authority: "IE");
        firds.Cfi = cfi;

        EquityMarketDirectoryGate
            .IsExchangeTradedProductLine(xetra, row, firds)
            .Should()
            .Be(admitted);
    }

    [Fact]
    public void ProductLine_RefusesALineOfAnotherMarketOrAnotherSecurity()
    {
        var xetra = EquityMarketCatalog.TryGet("xetra");
        var firds = Firds("XETA", relevantVenue: "XLON", authority: "IE");
        firds.Cfi = "CEOGES";

        EquityMarketDirectoryGate
            .IsExchangeTradedProductLine(xetra, Row("XPAR", null), firds)
            .Should()
            .BeFalse();
        firds.Isin = "IE00B5BMR087";
        EquityMarketDirectoryGate
            .IsExchangeTradedProductLine(xetra, Row("XETR", null), firds)
            .Should()
            .BeFalse();
        EquityMarketDirectoryGate
            .IsExchangeTradedProductLine(xetra, Row("XETR", null), null)
            .Should()
            .BeFalse();
    }

    [Theory]
    [InlineData("CEOGES", false, EquitySecurityKind.ExchangeTradedFund)]
    [InlineData("CEOGES", true, EquitySecurityKind.ExchangeTradedFund)]
    [InlineData("EYAYFT", false, EquitySecurityKind.ExchangeTradedNote)]
    [InlineData("ESVUFR", true, null)]
    // Debt is a note only where the exchange's own commodity or note list names the line.
    [InlineData("DAZSPR", true, EquitySecurityKind.ExchangeTradedNote)]
    [InlineData("DAZSPR", false, null)]
    [InlineData(null, true, null)]
    public void ProductKind_ComesFromTheCfiAndForDebtAlsoTheExchangesOwnList(
        string cfi,
        bool listed,
        EquitySecurityKind? kind
    ) =>
        EquityMarketDirectoryGate
            .ProductKind(new EquityMarketDirectoryRow { ListedAsCommodityOrNote = listed }, cfi)
            .Should()
            .Be(kind);

    [Theory]
    [InlineData("EDSXDR", EquitySecurityKind.DepositaryReceipt)]
    [InlineData("EMXXXR", null)]
    [InlineData("ECVUFB", null)]
    [InlineData("ESVUFR", null)]
    [InlineData(null, null)]
    public void ShareKind_NamesOnlyADepositaryReceipt(string cfi, EquitySecurityKind? kind) =>
        EquityMarketDirectoryGate.ShareKind(cfi).Should().Be(kind);

    // The Oslo receipts of three companies registered abroad, as ESMA's register and GLEIF stated them on 2026-12-02:
    // GLEIF maps each ISIN to the registrar that keeps the receipts, the register names each company.
    private const string Registrar = "6367005P4D1VRKCB0O07";
    private const string OmcTankers = "213800UN25ILPRUQVA75";
    private const string OmcTankersReceipt = "NO0013759159";

    private static readonly string[] RegistrarIsins =
    [
        "NO0012785098",
        "NO0013597419",
        "NO0013036814",
        "NO0013758250",
        "NO0012843079",
        "NO0012748609",
        "NO0013759159",
        "NO0013326033",
        "NO0012751991",
    ];

    private static FirdsInstrumentRecord Receipt(
        string isin,
        string venue,
        string lei,
        string cfi = "EDSXDR"
    ) =>
        new()
        {
            Authority = "ESMA",
            Isin = isin,
            Mic = venue,
            RelevantTradingVenue = venue,
            Cfi = cfi,
            Lei = lei,
        };

    private static List<FirdsInstrumentRecord> RegistrarLines() =>
        [
            Receipt("NO0013036814", "MERK", "2138002THGIF5AGMVR57"),
            Receipt("NO0013597419", "XOSL", "5493005YJTU769NW5I10"),
            Receipt(OmcTankersReceipt, "MERK", OmcTankers),
        ];

    private static GleifIssuerIdentity RegisteredTo(string lei = Registrar) =>
        new()
        {
            RequestedIsin = OmcTankersReceipt,
            LegalEntityIdentifier = lei,
            RelatedIsins = [.. RegistrarIsins],
            RelatedIsinCount = RegistrarIsins.Length,
        };

    [Fact]
    public void AReceiptGleifRegistersToItsRegistrar_IsKeptByARegistrar() =>
        EquityMarketDirectoryGate
            .IsReceiptKeptByARegistrar(
                Receipt(OmcTankersReceipt, "MERK", OmcTankers),
                RegisteredTo(),
                RegistrarLines(),
                [OmcTankersReceipt]
            )
            .Should()
            .BeTrue();

    // Each case moves one fact of the real set, and each leaves the two sources in plain disagreement.
    [Theory]
    [InlineData("the register names its issuer for another receipt, as it would a depositary")]
    [InlineData("the register names GLEIF's entity for one of its ISINs")]
    [InlineData("the register holds the entity's ISINs under one issuer only")]
    [InlineData("one of the entity's ISINs is a share")]
    [InlineData("GLEIF's list of the entity's ISINs is not the whole set")]
    [InlineData("the line is a share")]
    [InlineData("the relevant venue's own row names another issuer")]
    [InlineData("the register holds a line outside GLEIF's list")]
    [InlineData("GLEIF names the same issuer")]
    [InlineData("the register holds one of the entity's ISINs twice")]
    [InlineData("a row of the entity's ISINs is off its relevant venue")]
    [InlineData("a row of the entity's ISINs names no issuer")]
    [InlineData("another register holds one of the rows")]
    [InlineData("no register names a receipt of the issuer")]
    public void AReceiptWhoseSourcesDisagreeAnyOtherWay_IsNotKeptByARegistrar(string change)
    {
        var line = Receipt(OmcTankersReceipt, "MERK", OmcTankers);
        var registered = RegisteredTo();
        var lines = RegistrarLines();
        var issuerReceipts = new List<string> { OmcTankersReceipt };
        switch (change)
        {
            case "the register names its issuer for another receipt, as it would a depositary":
                issuerReceipts.Add("SE0011115963");
                break;
            case "the register names GLEIF's entity for one of its ISINs":
                lines[0].Lei = Registrar;
                break;
            case "the register holds the entity's ISINs under one issuer only":
                lines.RemoveRange(0, 2);
                break;
            case "one of the entity's ISINs is a share":
                lines[0].Cfi = "ESVUFR";
                break;
            case "GLEIF's list of the entity's ISINs is not the whole set":
                registered.RelatedIsinCount = 2_400;
                break;
            case "the line is a share":
                line.Cfi = "ESVUFR";
                break;
            case "the relevant venue's own row names another issuer":
                lines[2].Lei = "2138002THGIF5AGMVR57";
                break;
            case "the register holds a line outside GLEIF's list":
                lines.Add(Receipt("SE0011115963", "MNSE", "21380063ZX54EUEMBR73"));
                break;
            case "GLEIF names the same issuer":
                registered = RegisteredTo(OmcTankers);
                break;
            case "the register holds one of the entity's ISINs twice":
                lines.Add(Receipt("NO0013036814", "MERK", "5493005YJTU769NW5I10"));
                break;
            case "a row of the entity's ISINs is off its relevant venue":
                lines[0].Mic = "XOSL";
                break;
            case "a row of the entity's ISINs names no issuer":
                lines[0].Lei = null;
                break;
            case "another register holds one of the rows":
                lines[0].Authority = "FCA";
                break;
            case "no register names a receipt of the issuer":
                issuerReceipts.Clear();
                break;
        }

        EquityMarketDirectoryGate
            .IsReceiptKeptByARegistrar(line, registered, lines, issuerReceipts)
            .Should()
            .BeFalse();
    }

    // A Swiss company's line on Xetra: Switzerland is in no FIRDS register, so no register homes the share, and the
    // catalog's Swiss market allows the line beside its own.
    private const string SwissIsin = "CH0012005267";

    private static FirdsInstrumentRecord SwissLine(
        string mic,
        string relevantVenue,
        bool? issuerRequested,
        string isin = SwissIsin
    )
    {
        var line = Line(mic, relevantVenue, issuerRequested, "DE");
        line.Isin = isin;
        return line;
    }

    private static EquityMarketDirectoryRow SwissRow(
        string statedPrimaryMarket = "XSWX",
        string isin = SwissIsin
    )
    {
        var row = Row("XETR", statedPrimaryMarket);
        row.Isin = isin;
        return row;
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(null, false)]
    [InlineData(false, false)]
    public void IsUnhomedRequestedLine_TakesOnlyALineTheCompanyItselfRequested(
        bool? issuerRequested,
        bool expected
    )
    {
        var xetra = EquityMarketCatalog.TryGet("xetra");
        var firds = SwissLine("XETA", "FRAA", issuerRequested);
        List<FirdsInstrumentRecord> lines = [firds, SwissLine("FRAA", "FRAA", false)];

        EquityMarketDirectoryGate
            .IsHomeShare(xetra, SwissRow(), firds, lines)
            .Should()
            .BeFalse("the directory states Zurich as the primary market");
        EquityMarketDirectoryGate
            .IsUnhomedRequestedLine(xetra, SwissRow(), firds, lines)
            .Should()
            .Be(expected);
    }

    [Fact]
    public void IsUnhomedRequestedLine_TakesTheRequestOnlyFromTheMarketsOwnRegisterAndVenues()
    {
        var xetra = EquityMarketCatalog.TryGet("xetra");
        var firds = SwissLine("XETA", "FRAA", null);
        var requestedInParis = SwissLine("XPAR", "FRAA", true);
        var requestedInLondon = SwissLine("XETA", "FRAA", true);
        requestedInLondon.Authority = "FCA";

        EquityMarketDirectoryGate
            .IsUnhomedRequestedLine(xetra, SwissRow(), firds, [firds, requestedInParis])
            .Should()
            .BeFalse("the company requested a Paris line, not this one");
        EquityMarketDirectoryGate
            .IsUnhomedRequestedLine(xetra, SwissRow(), firds, [firds, requestedInLondon])
            .Should()
            .BeFalse("another register's flag says nothing about this market");
        EquityMarketDirectoryGate
            .IsUnhomedRequestedLine(xetra, SwissRow(), firds, null)
            .Should()
            .BeFalse("no lines were read");
    }

    // STMicroelectronics applied for its line in Paris, while Milan is the register's relevant venue.
    [Theory]
    [InlineData(true, true)]
    [InlineData(null, false)]
    [InlineData(false, false)]
    public void IsRequestedLine_TakesTheCompanysOwnRequestWhereverTheShareIsHomed(
        bool? issuerRequested,
        bool expected
    )
    {
        var paris = EquityMarketCatalog.TryGet("euronext-paris");
        var firds = Line("XPAR", "MTAA", issuerRequested, "IT");
        List<FirdsInstrumentRecord> lines = [firds, Line("MTAA", "MTAA", true, "IT")];

        EquityMarketDirectoryGate
            .IsRequestedLine(paris, Row("XPAR", null), firds, lines)
            .Should()
            .Be(expected);
        EquityMarketDirectoryGate
            .IsUnhomedRequestedLine(paris, Row("XPAR", null), firds, lines)
            .Should()
            .BeFalse("Milan homes the share");
    }

    [Theory]
    [InlineData("US0378331005")]
    [InlineData("JP3633400001")]
    public void IsUnhomedRequestedLine_RefusesAShareIssuedWhereTheRegisterSeesNoHome(string isin)
    {
        var xetra = EquityMarketCatalog.TryGet("xetra");
        var firds = SwissLine("XETA", "FRAA", true, isin);

        EquityMarketDirectoryGate
            .IsUnhomedRequestedLine(xetra, SwissRow(isin: isin), firds, [firds])
            .Should()
            .BeFalse("a company issued there is held through other identifiers");
    }

    [Fact]
    public void IsUnhomedRequestedLine_RefusesAShareAnotherCatalogMarketHomes()
    {
        var xetra = EquityMarketCatalog.TryGet("xetra");
        var firds = SwissLine("XETA", "FRAA", true);
        var paris = SwissLine("XPAR", "XPAR", true);

        EquityMarketDirectoryGate
            .IsUnhomedRequestedLine(xetra, SwissRow(), firds, [firds])
            .Should()
            .BeTrue();
        EquityMarketDirectoryGate
            .IsUnhomedRequestedLine(xetra, SwissRow(), firds, [firds, paris])
            .Should()
            .BeFalse("Paris homes the share by its own relevant venue");
        EquityMarketDirectoryGate
            .IsUnhomedRequestedLine(xetra, SwissRow("XPAR"), firds, [firds])
            .Should()
            .BeFalse("the directory states a Paris primary market");
    }

    // Apple's line on Xetra as ESMA files it: the company never requested it, and the store holds the share in New York.
    [Fact]
    public void IsHeldSecondLine_AdmitsAnUnrequestedLineOfTheExactShareOneCompanyHolds()
    {
        var firds = AppleLine();

        SecondLine(firds, Apple()).Should().BeTrue();
        SecondLine(firds, Apple(lei: null)).Should().BeTrue("a US company often states no LEI yet");
        SecondLine(firds, Apple(kind: EquitySecurityKind.OrdinaryShare)).Should().BeTrue();
        EquityMarketDirectoryGate
            .IsRequestedLine(Xetra, AppleRow(), firds, [firds])
            .Should()
            .BeFalse("the company never requested the line");
    }

    [Fact]
    public void IsHeldSecondLine_RefusesALineNoSingleHeldShareProves()
    {
        var firds = AppleLine();

        SecondLine(firds).Should().BeFalse("no company holds the ISIN");
        SecondLine(firds, Apple(), Apple()).Should().BeFalse("two securities hold the ISIN");
        SecondLine(firds, Apple(isin: "US0378331088")).Should().BeFalse("another share class");
        SecondLine(firds, Apple(lei: "529900S21EQ1BO4ESM68"))
            .Should()
            .BeFalse("the register names another company");
        SecondLine(firds, Apple(kind: EquitySecurityKind.DepositaryReceipt))
            .Should()
            .BeFalse("the register files a share, the store a receipt");
    }

    [Theory]
    [InlineData(EquitySecurityKind.ExchangeTradedFund)]
    [InlineData(EquitySecurityKind.ExchangeTradedNote)]
    [InlineData(EquitySecurityKind.ClosedEndFund)]
    public void IsHeldSecondLine_RefusesAKindThatAnchorsNone(EquitySecurityKind kind) =>
        SecondLine(AppleLine(), Apple(kind: kind)).Should().BeFalse();

    [Theory]
    [InlineData("ESMA", "XETB", "ESVUFR", true)]
    [InlineData("ESMA", "XPAR", "ESVUFR", false)] // a register line on another market only
    [InlineData("FCA", "XETB", "ESVUFR", false)] // another register
    [InlineData("ESMA", "XETB", "CEOGES", false)] // a fund unit
    [InlineData("ESMA", "XETB", "DTVXFB", false)] // a note
    public void IsHeldSecondLine_NeedsTheMarketsOwnRegisterLineOfAShare(
        string authority,
        string mic,
        string cfi,
        bool expected
    )
    {
        var firds = AppleLine();
        firds.Authority = authority;
        firds.Mic = mic;
        firds.Cfi = cfi;

        SecondLine(firds, Apple()).Should().Be(expected);
        SecondLine(null, Apple()).Should().BeFalse();
    }

    [Theory]
    [InlineData("BGEM", "BGEM", "EUR", true)]
    [InlineData("ETLX", "ETLX", "EUR", false)]
    [InlineData("MTAA", "MTAA", "EUR", false)]
    [InlineData("EXGM", "EXGM", "EUR", false)]
    [InlineData("BGEM", "ETLX", "EUR", false)]
    [InlineData("BGEM", "BGEM", null, false)]
    [InlineData("BGEM", "BGEM", "unknown", false)]
    public void IsHeldSecondLine_ARegisteredSegmentNeedsItsOwnShareAndQuoteUnit(
        string directoryMic,
        string registerMic,
        string currency,
        bool admitted
    )
    {
        var row = AppleRow(directoryMic);
        row.ReportedCurrency = currency;
        var line = AppleLine();
        line.Mic = registerMic;
        line.Currency = "USD";

        EquityMarketDirectoryGate
            .IsHeldSecondLine(EquityMarketCatalog.TryGet("euronext-milan"), row, line, [Apple()])
            .Should()
            .Be(admitted);
    }

    [Theory]
    [InlineData("ETLX", "ETLX", true)]
    [InlineData("BGEM", "BGEM", true)]
    [InlineData("ETLX", "BGEM", false)]
    [InlineData("BGEM", "ETLX", false)]
    public void IsHeldSecondLine_WhenSeveralRegisteredSegmentsAreListed_EachNeedsItsOwnRegisterLine(
        string directoryMic,
        string registerMic,
        bool admitted
    )
    {
        var market = EquityMarketCatalog.TryGet("euronext-milan") with
        {
            SecondLineCodes = ["BGEM", "ETLX"],
        };
        var row = AppleRow(directoryMic);
        var line = AppleLine();
        line.Mic = registerMic;
        line.Currency = "USD";

        EquityMarketDirectoryGate
            .IsHeldSecondLine(market, row, line, [Apple()])
            .Should()
            .Be(admitted);
    }

    [Fact]
    public void IsHeldSecondLine_RefusesAMarketOffTheListAndEveryExtendedSession()
    {
        EquityMarketDirectoryGate
            .IsHeldSecondLine(
                Xetra with
                {
                    SecondLineCodes = [],
                },
                AppleRow(),
                AppleLine(),
                [Apple()]
            )
            .Should()
            .BeFalse();

        var milan = EquityMarketCatalog.All.Single(market => market.Contains("MTAH"));
        var firds = AppleLine();
        firds.Mic = "MTAH";
        EquityMarketDirectoryGate
            .IsHeldSecondLine(milan, AppleRow("MTAH"), firds, [Apple()])
            .Should()
            .BeFalse();
        EquityMarketDirectoryGate
            .IsHeldSecondLine(
                milan with
                {
                    SecondLineCodes = ["MTAH"],
                },
                AppleRow("MTAH"),
                firds,
                [Apple()]
            )
            .Should()
            .BeFalse();
    }

    private static readonly EquityMarket Xetra = EquityMarketCatalog.TryGet("xetra");

    private static bool SecondLine(
        FirdsInstrumentRecord firds,
        params EquitySecondLineAnchor[] held
    ) => EquityMarketDirectoryGate.IsHeldSecondLine(Xetra, AppleRow(), firds, held);

    private static EquitySecondLineAnchor Apple(
        string isin = "US0378331005",
        string lei = "HWUPKR0MPOU8FGXBT394",
        EquitySecurityKind kind = EquitySecurityKind.Unknown
    ) => new(Guid.NewGuid(), isin, lei, kind);

    private static EquityMarketDirectoryRow AppleRow(string mic = "XETR") =>
        new()
        {
            Isin = "US0378331005",
            MarketIdentifierCode = mic,
            Symbol = "APC",
            Name = "APPLE INC.",
            ReportedCurrency = "EUR",
            StatedPrimaryMarketIdentifierCode = "XNAS",
            SourceUrl = new Uri(
                "https://www.cashmarket.deutsche-boerse.com/cash-en/trading/Tradable-Instruments-Xetra#US0378331005-XETR"
            ),
        };

    private static FirdsInstrumentRecord AppleLine() =>
        new()
        {
            Authority = "ESMA",
            Isin = "US0378331005",
            Mic = "XETB",
            Lei = "HWUPKR0MPOU8FGXBT394",
            Cfi = "ESVUFR",
            RelevantCompetentAuthority = "DE",
            RelevantTradingVenue = "HAMB",
            IssuerRequested = false,
        };

    private static FirdsInstrumentRecord Line(
        string mic,
        string relevantVenue,
        bool? issuerRequested,
        string authority
    )
    {
        var line = Firds(mic, relevantVenue, authority);
        line.IssuerRequested = issuerRequested;
        return line;
    }

    private static EquityMarketDirectoryRow Row(string mic, string statedPrimaryMarket) =>
        new()
        {
            Isin = "FR0000120271",
            MarketIdentifierCode = mic,
            Symbol = "TTE",
            Name = "TOTALENERGIES",
            ReportedCurrency = "EUR",
            StatedPrimaryMarketIdentifierCode = statedPrimaryMarket,
            SourceUrl = new Uri("https://live.euronext.com/en/product/equities/FR0000120271-XPAR"),
        };

    private static FirdsInstrumentRecord Firds(
        string mic,
        string relevantVenue,
        string authority
    ) =>
        new()
        {
            Authority = "ESMA",
            Isin = "FR0000120271",
            Mic = mic,
            Lei = "529900S21EQ1BO4ESM68",
            Cfi = "ESVUFR",
            RelevantCompetentAuthority = authority,
            RelevantTradingVenue = relevantVenue,
        };
}
