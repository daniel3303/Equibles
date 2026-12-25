using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;

namespace Equibles.UnitTests.Sec;

/// <summary>Which reports of an issuer a class proven in one of them is left out of.</summary>
public class NonCommonShareClassesTests
{
    private const string Preferred = "aa:SeriesAConvertiblePreferredStockMember";
    private static readonly Guid Issuer = Guid.NewGuid();
    private static readonly ShareReport Annual = Filed(Issuer, 2, DocumentType.TenK);
    private static readonly ShareReport Quarterly = Filed(Issuer, 5, DocumentType.TenQ);

    [Fact]
    public void InEveryReport_AnEarlierOrLaterReportOfTheIssuer_LeavesTheClassOutToo()
    {
        var earlier = Filed(Issuer, 1, DocumentType.TenQ);

        var classes = new NonCommonShareClasses([(Annual, Preferred)]).InEveryReport(
            Annual.FiledDate
        );

        classes.In(Quarterly).Should().Equal(Preferred);
        classes.In(earlier).Should().Equal(Preferred);
    }

    [Fact]
    public void InEveryReport_TheProofWasFiledAfterTheDay_LeavesTheOtherReportsAsTheyAre()
    {
        var classes = new NonCommonShareClasses([(Quarterly, Preferred)]).InEveryReport(
            Quarterly.FiledDate.AddDays(-1)
        );

        classes.In(Annual).Should().BeEmpty();
        classes.In(Quarterly).Should().Equal(Preferred);
    }

    [Fact]
    public void InEveryReport_AReportOfAnotherIssuer_IsNotTouched()
    {
        var other = Filed(Guid.NewGuid(), 5, DocumentType.TenQ);

        new NonCommonShareClasses([(Annual, Preferred)])
            .InEveryReport(DateOnly.MaxValue)
            .In(other)
            .Should()
            .BeEmpty();
    }

    [Fact]
    public void InEveryReport_AReportThatStatesTheClassAsCommonStock_KeepsIt()
    {
        new NonCommonShareClasses([(Annual, Preferred)], [(Quarterly, Preferred)])
            .InEveryReport(DateOnly.MaxValue)
            .In(Quarterly)
            .Should()
            .BeEmpty();
    }

    // A history asks for many days at once, and none of them may know what a later report proved.
    [Fact]
    public void InLaterReports_EachReport_KnowsWhatWasFiledByItsOwnDay()
    {
        var between = Filed(Issuer, 3, DocumentType.TenQ);
        var stated = Filed(Issuer, 6, DocumentType.TenQ);
        var classes = new NonCommonShareClasses(
            [(Annual, Preferred), (Quarterly, "aa:WarrantMember")],
            [(stated, Preferred)]
        ).InLaterReports();

        classes.In(Filed(Issuer, 1, DocumentType.TenQ)).Should().BeEmpty();
        classes.In(between).Should().Equal(Preferred);
        classes.In(Quarterly).Should().BeEquivalentTo(Preferred, "aa:WarrantMember");
        classes.In(stated).Should().Equal("aa:WarrantMember");
    }

    private static ShareReport Filed(Guid issuer, int month, DocumentType form) =>
        new(issuer, new DateOnly(2025, month, 20), form);
}
