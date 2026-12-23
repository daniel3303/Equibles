using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.UnitTests.CommonStocks.CusipHandover;

public class CusipClassReadingTests
{
    private const string Cusip = "000001100";

    [Theory]
    [InlineData("COM", ListedSecurityType.CommonShares, "")]
    [InlineData("SHS CLASS A", ListedSecurityType.CommonShares, "A")]
    [InlineData("COM CL A", ListedSecurityType.CommonShares, "A")]
    [InlineData("SPONSORED ADS", ListedSecurityType.CommonShares, "")]
    [InlineData("UNIT LTD PARTN", ListedSecurityType.CommonShares, "")]
    [InlineData("UNIT 99/99/9999", ListedSecurityType.Units, "")]
    [InlineData("*W EXP 11/10/202", ListedSecurityType.Warrants, "")]
    [InlineData("RIGHT 01/01/2027", ListedSecurityType.Rights, "")]
    [InlineData("PFD SER B", ListedSecurityType.PreferredShares, "B")]
    [InlineData("NOTE 1.250% 5/1", ListedSecurityType.DebtSecurities, "")]
    [InlineData("CALL", ListedSecurityType.Unknown, "")]
    [InlineData("PUT", ListedSecurityType.Unknown, "")]
    [InlineData("STOCK", ListedSecurityType.CommonShares, "")]
    [InlineData("EQUITY", ListedSecurityType.Unknown, "")]
    [InlineData(null, ListedSecurityType.Unknown, "")]
    public void FiledClassTitle_ReadsWhatFilersWrite(
        string title,
        ListedSecurityType kind,
        string letter
    )
    {
        FiledClassTitle.Kind(title).Should().Be(kind);
        FiledClassTitle.Letter(title).Should().Be(letter);
    }

    [Theory]
    [InlineData(4, 0, ListedSecurityType.Unknown)]
    [InlineData(5, 0, ListedSecurityType.CommonShares)]
    [InlineData(18, 2, ListedSecurityType.CommonShares)]
    [InlineData(17, 3, ListedSecurityType.Unknown)]
    [InlineData(11, 9, ListedSecurityType.Unknown)]
    [InlineData(10, 10, ListedSecurityType.Warrants)]
    public void Read_FromFilersAlone_NeedsFiveAndAClearMajority(
        int common,
        int warrants,
        ListedSecurityType kind
    )
    {
        // Options name the number they are written on, never its class.
        var evidence = new CusipHandoverScenario("MAIN", null)
            .Titled(Cusip, ("COM", common), ("*W EXP 08/2027", warrants), ("CALL", 50))
            .Evidence();

        CusipClassReading.Read(evidence, Cusip).Kind.Should().Be(kind);
    }

    [Fact]
    public void Read_PartnershipUnits_AreItsCommonEquityOnlyWithATitle()
    {
        var filed = new CusipHandoverScenario("MAIN", null)
            .Span(Cusip, "LP", "2020-01-02", "2021-01-04")
            .Titled(Cusip, ("UNIT", 40));

        CusipClassReading.Read(filed.Evidence(), Cusip).IsUnitFromFilersOnly.Should().BeTrue();

        var titled = filed.Registered("LP", "Common units representing limited partner interests");
        CusipClassReading.Read(titled.Evidence(), Cusip).IsCommon.Should().BeTrue();
    }

    [Fact]
    public void Read_BlankCheckUnit_IsNotAShare()
    {
        var evidence = new CusipHandoverScenario("MAIN", null)
            .Span(Cusip, "SPACU", "2020-01-02", "2021-01-04")
            .Registered(
                "SPACU",
                "Units, each consisting of one Class A ordinary share and one-half of one warrant"
            )
            .Evidence();

        CusipClassReading.Read(evidence, Cusip).Kind.Should().Be(ListedSecurityType.Units);
    }

    [Theory]
    [InlineData("Units", "Warrants", ListedSecurityType.Units)]
    [InlineData("New Units", "Rights", ListedSecurityType.Units)]
    [InlineData("Units", "8.0% Series A Preferred Stock", ListedSecurityType.CommonShares)]
    [InlineData("Common Units", "Warrants", ListedSecurityType.CommonShares)]
    public void Read_PlainUnits_AreABundleOnlyBesideAWarrantOrARight(
        string title,
        string otherTitle,
        ListedSecurityType kind
    )
    {
        var evidence = new CusipHandoverScenario("MAIN", null)
            .Span(Cusip, "UNT", "2020-01-02", "2021-01-04")
            .Registered("UNT", title)
            .Registered("OTH", otherTitle)
            .Evidence();

        CusipClassReading.Read(evidence, Cusip).Kind.Should().Be(kind);
    }

    [Fact]
    public void Judge_TitleAndFilersDisagree_StaysOpen()
    {
        var decision = new CusipHandoverScenario("NEW", "000002100")
            .Own(Cusip)
            .Span(Cusip, "OLD", "2018-01-02", "2019-12-31")
            .Span("000002100", "NEW", "2020-01-02", "2024-12-31")
            .Registered("OLD", "Common Stock")
            .Registered("NEW", "Common Stock")
            .Titled(Cusip, ("*W EXP 08/2027", 40))
            .Judge("OLD", Cusip);

        decision.Reason.Should().Be(CusipHandoverReason.KindDisputed);
        decision.OldClass.Describe().Should().Be("disputed (both)");
    }
}
