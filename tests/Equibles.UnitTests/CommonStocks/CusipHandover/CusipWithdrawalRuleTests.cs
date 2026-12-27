using Equibles.CommonStocks.Data.Models;

namespace Equibles.UnitTests.CommonStocks.CusipHandover;

public class CusipWithdrawalRuleTests
{
    [Fact]
    public void Judge_AFundTookTheFormerSymbol_NamesTheLaterUser()
    {
        SuiGroup().Withdraw("MCVT", "60055P821").Proof.Should().Be(CusipWithdrawalProof.LaterUser);
    }

    [Fact]
    public void Judge_TheCompanyStillStatesTheSymbol_IsInDoubt()
    {
        SuiGroup()
            .Stated("MCVT", "2026-04-15")
            .Withdraw("MCVT", "60055P821")
            .Proof.Should()
            .Be(CusipWithdrawalProof.InDoubt);
    }

    [Fact]
    public void Judge_TheCompanysOwnEarlierNumber_IsLeftAlone()
    {
        SuiGroup().Withdraw("MCVT", "59982U101").Proof.Should().BeNull();
    }

    [Theory]
    [InlineData(2, 0, CusipWithdrawalProof.OwnershipNamesOther)]
    [InlineData(1, 0, null)]
    [InlineData(2, 1, null)]
    public void Judge_OwnershipFilingsNameAnotherCompanyOnly_NamesIt(
        int another,
        int us,
        CusipWithdrawalProof? proof
    )
    {
        var scenario = new CusipHandoverScenario("MAIN", "000002100")
            .Own("000001100")
            .Span("000001100", "OLD", "2020-01-02", "2021-12-31")
            .Span("000002100", "MAIN", "2018-01-02", "2024-12-31")
            .OwnershipNamesAnother("000001100", another)
            .FirstReport("2018-01-02");
        if (us > 0)
            scenario.OwnershipNamesUs("000001100", us);

        scenario.Withdraw("OLD", "000001100").Proof.Should().Be(proof);
    }

    [Theory]
    [InlineData("2020-08-11", CusipWithdrawalProof.BeforeFirstReport)]
    [InlineData("2020-05-29", null)]
    public void Judge_TheNumberEndedBeforeTheCompanyReported_NamesAnEarlierUser(
        string firstReport,
        CusipWithdrawalProof? proof
    )
    {
        Checkmate().FirstReport(firstReport).Withdraw("CORV", "22026V105").Proof.Should().Be(proof);
    }

    [Fact]
    public void Judge_FirstReportUnread_AsksForItAndProvesNothing()
    {
        var decision = Checkmate().Withdraw("CORV", "22026V105");

        decision.NeedsFirstReport.Should().BeTrue();
        decision.Proof.Should().BeNull();
    }

    [Theory]
    [InlineData("2020-08-11")]
    [InlineData(null)]
    public void Judge_IssuerHasNoMainCusip_NeitherWithdrawsBeforeFirstReportNorAsksForIt(
        string firstReport
    )
    {
        var scenario = Checkmate(mainCusip: null);
        if (firstReport != null)
            scenario.FirstReport(firstReport);

        var decision = scenario.Withdraw("CORV", "22026V105");

        decision.Proof.Should().BeNull();
        decision.NeedsFirstReport.Should().BeFalse();
    }

    private static CusipHandoverScenario Checkmate(string mainCusip = "162818108") =>
        new CusipHandoverScenario("CMPI", mainCusip)
            .Own("22026V105")
            .Span("22026V105", "CORV", "2018-05-17", "2020-05-29");

    // A treasury company renamed from MCVT to SUIG, whose old symbol a fund trades under since.
    private static CusipHandoverScenario SuiGroup() =>
        new CusipHandoverScenario("SUIG", "59982U200")
            .Own("59982U101", "60055P821")
            .Span("59982U101", "MCVT", "2017-08-22", "2022-08-09")
            .Span("59982U200", "MCVT", "2022-08-11", "2025-08-26")
            .Span("59982U200", "SUIG", "2025-08-27", "2026-11-30")
            .Span("60055P821", "MCVT", "2026-03-26", "2026-11-16")
            .Registered("MCVT", "Common Stock, par value $0.001 per share")
            .Registered("SUIG", "Common Stock, par value $0.001")
            .Stated("MCVT", "2025-05-09", "2025-08-26")
            .Stated("SUIG", "2025-09-03", "2026-12-08");
}
