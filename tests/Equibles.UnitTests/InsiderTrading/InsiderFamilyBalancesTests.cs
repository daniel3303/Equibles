using Equibles.InsiderTrading.BusinessLogic;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.TestSupport;

namespace Equibles.UnitTests.InsiderTrading;

// What each way of reading a contradicted balance answers on the recorded families. Direct and
// indirect totals, before splits.
public class InsiderFamilyBalancesTests
{
    private static (long Direct, long Indirect, bool Ambiguous) Read(
        string original,
        string amendment,
        ContradictedBalance contradicted
    )
    {
        var rows = InsiderFamilyReconciliation
            .Reconcile([
                RecordedOwnershipFilings.FamilyFiling(original),
                RecordedOwnershipFilings.FamilyFiling(amendment),
            ])
            .Kept.Where(row => row.SecurityKind == InsiderSecurityKind.NonDerivative)
            .ToList();
        var closings = InsiderFamilyBalances.Resolve(rows, contradicted);
        long Sum(OwnershipNature nature) =>
            closings.Rows.Where(r => r.OwnershipNature == nature).Sum(r => r.SharesOwnedAfter);
        return (
            Sum(OwnershipNature.Direct),
            Sum(OwnershipNature.Indirect),
            closings.IndirectAmbiguous
        );
    }

    // The amendment corrects the withholding of 30 November and files 81,510 after it; the original's
    // gift of 1 December files 81,485, 25 below the corrected chain.
    [Theory]
    [InlineData(ContradictedBalance.NewestDayAsFiled, 81_485)]
    [InlineData(ContradictedBalance.LastUnrestatedRow, 81_485)]
    [InlineData(ContradictedBalance.Withheld, 0)]
    public void LaterOriginalRow(object contradicted, long direct)
    {
        var position = Read(
            "0001886518-26-000008",
            "0001886518-26-000009",
            (ContradictedBalance)contradicted
        );
        position.Direct.Should().Be(direct);
        position.Indirect.Should().Be(825 + 826 + 1_628);
    }

    // The amendment's exercise and the original's seven sales share one day. Its note calls 131,332
    // the correct balance after all of them; the original's last sale files 110,496.
    [Theory]
    [InlineData(ContradictedBalance.NewestDayAsFiled, 131_332)]
    [InlineData(ContradictedBalance.LastUnrestatedRow, 110_496)]
    [InlineData(ContradictedBalance.Withheld, 0)]
    public void SameDayOriginalRows(object contradicted, long direct)
    {
        var position = Read(
            "0001610717-26-000316",
            "0001610717-26-000402",
            (ContradictedBalance)contradicted
        );
        position.Direct.Should().Be(direct);
        position.Indirect.Should().Be(1_152_070, "the seven trusts stay with the original");
    }

    // The amendment restates the sale of 11 August, whose balance the original's next sale starts
    // from: no contradiction, and the last sale's 906,625 closes the holding under every option.
    [Theory]
    [InlineData(ContradictedBalance.NewestDayAsFiled)]
    [InlineData(ContradictedBalance.LastUnrestatedRow)]
    [InlineData(ContradictedBalance.Withheld)]
    public void BalancePassedOnTheWay(object contradicted)
    {
        var position = Read(
            "0000899140-26-000825",
            "0000899140-26-001169",
            (ContradictedBalance)contradicted
        );
        position.Indirect.Should().Be(906_625 + 31_282 + 129_669 + 6_099 + 420_339 + 1_545);
    }

    // The amendment's holding of 5,410,284 takes in four trusts and is dated the day of the
    // original's trades, which close at 3,883,045.
    [Theory]
    [InlineData(ContradictedBalance.NewestDayAsFiled, 5_410_284)]
    [InlineData(ContradictedBalance.LastUnrestatedRow, 3_883_045)]
    [InlineData(ContradictedBalance.Withheld, 0)]
    public void RestatedHoldingOnTheDayOfTheTrades(object contradicted, long direct)
    {
        var position = Read(
            "0001403412-26-000012",
            "0001403412-26-000019",
            (ContradictedBalance)contradicted
        );
        position.Direct.Should().Be(direct);
        position.Indirect.Should().Be(0);
    }

    [Fact]
    public void OneFiling_ReadsAsBefore()
    {
        var rows = RecordedOwnershipFilings
            .FamilyFiling("0001610717-26-000316")
            .Rows.Where(row => row.SecurityKind == InsiderSecurityKind.NonDerivative)
            .ToList();

        InsiderFamilyBalances
            .Resolve(rows)
            .Rows.Should()
            .Equal(InsiderPositionBalances.Resolve(rows).Rows);
    }
}
