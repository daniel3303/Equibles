using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.InsiderTrading.Repositories.Holdings;
using Equibles.InsiderTrading.Repositories.Holdings.Models;

namespace Equibles.UnitTests.InsiderTrading;

// A filing may list a later day's trade between two of an earlier day. Its own order is read only
// where every filed amount proves it and the order of the days chains nowhere.
public class InsiderFilingOrderTests
{
    private const string AltEnergy =
        "The shares are held directly by AltEnergy, LLC or AltEnergy Transmission, LLC.";

    // Indirect sales of 5, 8 and 5 December in 0001628280-25-055938 (Eos Energy, filed 8 December
    // 2025), with the 75,000 shares that the last of them moved into the direct balance.
    private static List<InsiderTransaction> Recorded() =>
        [
            Row(0, 5, 500_000, 2_153_272, TransactionCode.Sale),
            Row(1, 8, 29_999, 2_123_273, TransactionCode.Sale),
            Row(2, 5, 75_000, 2_048_273, TransactionCode.Other),
            Direct(3, 5, 75_000, 439_355, TransactionCode.Other, AcquiredDisposed.Acquired),
            Direct(4, 5, 60_000, 379_355, TransactionCode.Gift),
            Direct(5, 5, 15_000, 364_355, TransactionCode.Gift),
        ];

    [Fact]
    public void FormOrderProvenInFull_ClosesAtItsLastTrade()
    {
        var (current, quarter, undecided) = Read(Recorded());

        current.Should().Be(2_048_273 + 364_355, "the 75,000 shares are in the direct balance");
        quarter.Should().Be(current);
        undecided.Should().Be(0);

        var order = InsiderFilingOrder.Of(Recorded().Take(3));
        order.FollowsForm.Should().BeTrue();
        order.Rows.Select(row => row.TransactionOrder).Should().Equal(0, 1, 2);
        order.Rows[1].TransactionDate.Should().Be(new DateOnly(2025, 12, 8), "no date changes");
    }

    [Theory]
    [InlineData(1)] // One share off: a near miss proves nothing.
    [InlineData(-400)]
    public void OneLinkOfTheFormOrderUnproven_ReadsByDay(long miss)
    {
        var rows = Recorded().Take(3).ToList();
        rows[2].SharesOwnedAfter += miss;

        var order = InsiderFilingOrder.Of(rows);

        order.FollowsForm.Should().BeFalse();
        order.Rows.Select(row => row.TransactionOrder).Should().Equal(0, 2, 1);
        order.IsUndecided.Should().BeTrue("neither order is proven and they close apart");
    }

    [Fact]
    public void AmountMissing_ProvesNothing()
    {
        // Both balances stand still, which a trade without a stated amount fits by accident.
        var rows = Recorded().Take(3).ToList();
        rows[2].Shares = 0;
        rows[2].SharesOwnedAfter = rows[1].SharesOwnedAfter;

        InsiderFilingOrder.Of(rows).FollowsForm.Should().BeFalse();
    }

    [Fact]
    public void DaysProven_KeepTheirOrderHoweverTheFormListsThem()
    {
        // Newest first on the form, each balance stated by day.
        var rows = new List<InsiderTransaction>
        {
            Row(0, 8, 10, 70, TransactionCode.Sale),
            Row(1, 6, 10, 80, TransactionCode.Sale),
            Row(2, 5, 10, 90, TransactionCode.Sale),
        };

        var order = InsiderFilingOrder.Of(rows);

        order.Rows.Select(row => row.TransactionOrder).Should().Equal(2, 1, 0);
        (order.FollowsForm, order.IsUndecided).Should().Be((false, false));
        Read(rows).Should().Be((70, 70, 0));
    }

    [Fact]
    public void BothOrdersProven_ReadByDayAndAreCounted()
    {
        // A purchase and a sale of equal size: each order runs through, to another close.
        var rows = new List<InsiderTransaction>
        {
            Row(0, 8, 10, 100, TransactionCode.Purchase, AcquiredDisposed.Acquired),
            Row(1, 5, 10, 90, TransactionCode.Sale),
        };

        var order = InsiderFilingOrder.Of(rows);

        order.Rows.Select(row => row.TransactionOrder).Should().Equal(1, 0);
        (order.FollowsForm, order.IsUndecided).Should().Be((false, true));
        Read(rows).Should().Be((100, 100, 1));
    }

    [Theory]
    [InlineData("F2", "See footnote")] // Another footnote can be another vehicle under one text.
    [InlineData("F1", "By Spouse")]
    public void RowOfAnotherVehicle_ProvesNothing(string footnote, string nature)
    {
        var rows = Recorded().Take(3).ToList();
        rows[1].OwnershipNatureFootnoteIds = [footnote];
        rows[1].NatureOfOwnership = nature;

        // Left are two rows of one day, which the form and the days list alike.
        InsiderPositionBalances.Resolve(rows).UndecidedOrders.Should().Be(0);
        InsiderPositionBalances
            .ResolveBalances(rows)
            .Should()
            .OnlyContain(balance => !balance.FollowsForm);
    }

    private static (long Current, long Quarter, int Undecided) Read(List<InsiderTransaction> rows)
    {
        var count = InsiderHoldings.Count(
            [
                new InsiderHoldingsFiling
                {
                    OwnerCik = "1833275",
                    OwnerName = "Stidolph Russell Monoki",
                    Notes = new Dictionary<string, string> { ["F1"] = AltEnergy },
                    Rows = rows,
                },
            ],
            new InsiderHoldingsIssuer("Eos Energy Enterprises, Inc.", new HashSet<string>()),
            InsiderHolderDirectory.OfInstitutions([]),
            new HashSet<string>(),
            []
        );
        return (
            InsiderOwnershipPositionCalculator.Build(rows, []).TotalShares,
            count.Shares,
            count.UndecidedOrders
        );
    }

    private static InsiderTransaction Direct(
        int order,
        int day,
        long shares,
        long after,
        TransactionCode code,
        AcquiredDisposed direction = AcquiredDisposed.Disposed
    )
    {
        var row = Row(order, day, shares, after, code, direction);
        row.OwnershipNature = OwnershipNature.Direct;
        row.NatureOfOwnership = null;
        row.OwnershipNatureFootnoteIds = [];
        return row;
    }

    private static InsiderTransaction Row(
        int order,
        int day,
        long shares,
        long after,
        TransactionCode code,
        AcquiredDisposed direction = AcquiredDisposed.Disposed
    ) =>
        new()
        {
            AccessionNumber = "0001628280-25-055938",
            TransactionOrder = order,
            FilingDate = new DateOnly(2025, 12, 8),
            TransactionDate = new DateOnly(2025, 12, day),
            TransactionCode = code,
            AcquiredDisposed = direction,
            Shares = shares,
            SharesOwnedAfter = after,
            OwnershipNature = OwnershipNature.Indirect,
            NatureOfOwnership = "See footnote",
            OwnershipNatureFootnoteIds = ["F1"],
            SecurityKind = InsiderSecurityKind.NonDerivative,
            SecurityTitle = "Common Stock",
        };
}
