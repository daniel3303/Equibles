using Equibles.InsiderTrading.BusinessLogic;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.TestSupport;

namespace Equibles.UnitTests.InsiderTrading;

// The position recorded families close at when the amendment and the rows it left standing file
// different balances for one holding.
public class InsiderFamilyBalancesTests
{
    private static (long Direct, long Indirect, long InDoubt) Read(
        string original,
        string amendment
    )
    {
        var rows = InsiderFamilyReconciliation
            .Reconcile([
                RecordedOwnershipFilings.FamilyFiling(original),
                RecordedOwnershipFilings.FamilyFiling(amendment),
            ])
            .Kept.Where(row => row.SecurityKind == InsiderSecurityKind.NonDerivative)
            .ToList();
        var position = InsiderOwnershipPositionCalculator.Build(rows, []);
        return (position.DirectShares, position.IndirectShares, position.SharesInDoubt);
    }

    [Fact]
    public void OriginalRowOfALaterDay_ClosesTheHolding()
    {
        // The amendment corrects the withholding of 30 November and files 81,510 after it; the
        // original's gift of 1 December files 81,485, 25 below the corrected chain.
        Read("0001886518-26-000008", "0001886518-26-000009")
            .Should()
            .Be((81_485, 825 + 826 + 1_628, 25));
    }

    [Fact]
    public void OriginalRowsOfTheSameDayAfterTheAmendedTrade_CloseTheHolding()
    {
        // The amended exercise files 131,332; the original's seven sales of that day end at 110,496.
        // The trusts only the original lists stay; its two equal lines "By Family Trust" read as one
        // balance, as they do in a filing read alone.
        Read("0001610717-26-000316", "0001610717-26-000402")
            .Should()
            .Be((110_496, 1_152_070 - 265_769, 20_836));
    }

    [Fact]
    public void BalanceTheNextSaleStartsFrom_IsNoContradiction()
    {
        // The amendment restates the sale of 11 August, and the original's next sale starts from its
        // balance: the last sale's 906,625 is the exact close.
        Read("0000899140-26-000825", "0000899140-26-001169")
            .Should()
            .Be((138_282, 906_625 + 31_282 + 129_669 + 6_099 + 420_339 + 1_545, 0));
    }

    [Fact]
    public void AmendedHoldingLine_StatesThePositionAfterTheTrades()
    {
        // The amended holding moves four trusts' units into 5,410,284 held directly. It is dated the
        // day of the original's trades, whose last balance is 3,883,045.
        Read("0001403412-26-000012", "0001403412-26-000019").Should().Be((5_410_284, 0, 0));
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
