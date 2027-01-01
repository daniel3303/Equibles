using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;

namespace Equibles.UnitTests.Sec;

public class ReceiptMemberTests
{
    [Theory]
    [InlineData("dei:AdrMember")]
    [InlineData("krkr:AmericanDepositorySharesMember")]
    [InlineData("trib:AmericanDepositaryShareMember")]
    [InlineData("psny:ClassAAmericanDepositarySharesMember")]
    [InlineData("feng:AdsMember")]
    [InlineData("lghl:ADSMember")]
    [InlineData("stg:DepositarySharesMember")]
    public void Is_AReceiptUnderAnyName_IsNoShareClass(string member)
    {
        ReceiptMember.Is(member).Should().BeTrue();
    }

    [Theory]
    [InlineData("us-gaap:CommonClassAMember")]
    [InlineData("ifrs-full:OrdinarySharesMember")]
    // A preferred share held through depositary shares, and names that only contain the letters.
    [InlineData(
        "sf:DepositorySharesEachRepresentingOneByThousandthInterestInShareOfSixPointOneTwoFivePercentageNonCumulativePreferredStockSeriesCPreferredStockMember"
    )]
    [InlineData("evtl:BroadstoneAcquisitionCorpMember")]
    [InlineData(null)]
    public void Is_AShareClass_StaysOne(string member)
    {
        ReceiptMember.Is(member).Should().BeFalse();
    }
}
