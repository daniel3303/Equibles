using Equibles.Sec.FinancialFacts.BusinessLogic;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The member combinations filers state on the cover page's class-of-stock axis. Three readers
/// summed them by three rules, so one cover page gave three share counts.
/// </summary>
public class ShareClassTotalTests
{
    private const string Common = "us-gaap:CommonStockMember";
    private const string ClassA = "us-gaap:CommonClassAMember";
    private const string ClassB = "us-gaap:CommonClassBMember";

    [Fact]
    public void Of_TwoClasses_IsTheirSum() =>
        ShareClassTotal.Of([(ClassA, 600m), (ClassB, 400m)]).Should().Be(1_000m);

    [Fact]
    public void Of_CommonStockMemberBesideAnotherClass_IsTheMainClassAndCounts() =>
        ShareClassTotal.Of([(Common, 35_000_000m), (ClassB, 5_600_000m)]).Should().Be(40_600_000m);

    [Fact]
    public void Of_CommonStockMemberEqualToTheOtherClasses_IsTheirRollUpAndCountsOnce() =>
        ShareClassTotal.Of([(ClassA, 600m), (ClassB, 400m), (Common, 1_000m)]).Should().Be(1_000m);

    // A cover page stating common stock, exchangeable units and their total as a third member.
    [Fact]
    public void Of_AnotherMemberEqualToTheOthers_IsTheirRollUpAndCountsOnce() =>
        ShareClassTotal
            .Of([
                (Common, 154_423_421m),
                ("blk:ExchangeableUnitsMember", 7_606_927m),
                ("blk:FullyDilutedSharesMember", 162_030_348m),
            ])
            .Should()
            .Be(162_030_348m);

    [Fact]
    public void Of_TwoEqualClasses_AreBothCounted() =>
        ShareClassTotal.Of([(ClassA, 500m), (ClassB, 500m)]).Should().Be(1_000m);

    [Fact]
    public void Of_CommonStockMemberAlone_IsTheCount() =>
        ShareClassTotal.Of([(Common, 1_000m)]).Should().Be(1_000m);

    [Theory]
    [InlineData("us-gaap:TreasuryStockMember")]
    [InlineData("us-gaap:TreasuryStockCommonMember")]
    [InlineData("dei:AdrMember")]
    public void Of_TreasuryOrReceiptMember_NeverCounts(string member)
    {
        ShareClassTotal.Of([(ClassA, 600m), (member, 50m)]).Should().Be(600m);
        ShareClassTotal.Of([(member, 50m)]).Should().BeNull();
    }

    [Fact]
    public void Of_ClassStatedTwice_CountsOnce() =>
        ShareClassTotal.Of([(ClassA, 600m), (ClassB, 400m), (ClassB, 400m)]).Should().Be(1_000m);

    [Fact]
    public void Of_AMemberProvenNotToBeCommon_IsLeftOut()
    {
        HashSet<string> preferred = ["test:PreferredMember"];

        ShareClassTotal
            .Of([(ClassA, 600m), (ClassB, 400m), ("test:PreferredMember", 50m)], preferred)
            .Should()
            .Be(1_000m);
        ShareClassTotal.Of([("test:PreferredMember", 50m)], preferred).Should().BeNull();
    }

    // The filer's total holds the preferred shares too, or only the common ones: either way it is a
    // total, and the common classes are counted once.
    [Theory]
    [InlineData(1_050)]
    [InlineData(1_000)]
    public void Of_ATotalBesideAMemberLeftOut_CountsTheCommonClassesOnce(int stated) =>
        ShareClassTotal
            .Of(
                [(ClassA, 600m), (ClassB, 400m), ("test:PreferredMember", 50m), (Common, stated)],
                new HashSet<string> { "test:PreferredMember" }
            )
            .Should()
            .Be(1_000m);

    // The classes of one page are compared with those of another, so a preferred line must not keep the total among them.
    [Fact]
    public void Classes_ATotalBesideAMemberLeftOut_AreTheCommonClassesAlone() =>
        ShareClassTotal
            .Classes(
                [(ClassA, 600m), (ClassB, 400m), ("test:PreferredMember", 50m), (Common, 1_000m)],
                new HashSet<string> { "test:PreferredMember" }
            )
            .Should()
            .Equal((ClassA, 600m), (ClassB, 400m));

    // Beside nothing but a preferred class of the same size, the common stock is no total.
    [Fact]
    public void Of_CommonStockEqualToTheMemberLeftOut_IsCounted() =>
        ShareClassTotal
            .Of(
                [(Common, 500m), ("test:PreferredMember", 500m)],
                new HashSet<string> { "test:PreferredMember" }
            )
            .Should()
            .Be(500m);

    [Fact]
    public void StatesEveryClassAt_ClassDatedElsewhere_IsFalse()
    {
        DateOnly asOf = new(2026, 4, 20),
            earlier = new(2026, 3, 31);

        ShareClassTotal
            .StatesEveryClassAt([(ClassA, asOf), (ClassB, earlier)], asOf)
            .Should()
            .BeFalse();
        ShareClassTotal
            .StatesEveryClassAt([(ClassA, asOf), (ClassB, asOf), (ClassB, earlier)], asOf)
            .Should()
            .BeTrue();
    }
}
