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

    // The sale of 8 December is listed between the two of the 5th under another footnote, which can be
    // another vehicle. Each set is in order by itself, so nothing proves the form's order.
    [Fact]
    public void MiddleRowUnderAnotherFootnote_IsReadByDayOnItsOwn()
    {
        var rows = Recorded().Take(3).ToList();
        rows[1].OwnershipNatureFootnoteIds = ["F2"];

        InsiderFilingOrder
            .Of(rows)
            .Rows.Select(row => row.TransactionOrder)
            .Should()
            .Equal([0, 2, 1], "rows of two vehicles come back by day");
        var balances = InsiderPositionBalances.ResolveBalances(rows);

        balances
            .Select(balance =>
                (
                    balance.Closing.SharesOwnedAfter,
                    string.Join(' ', balance.Rows.Select(row => row.TransactionOrder)),
                    balance.FollowsForm
                )
            )
            .Should()
            .BeEquivalentTo([(2_048_273L, "0 2", false), (2_123_273L, "1", false)]);
        Read(rows).Should().Be((4_171_546, 4_171_546, 0));
    }

    [Fact]
    public void ProvenRowsBesideAnotherVehicles_KeepTheirPlacesAndLeaveItsOwn()
    {
        // The recorded three, and another vehicle's two trades under the same text.
        var rows = Recorded().Take(3).ToList();
        foreach (var (order, day, after) in new[] { (3, 5, 90L), (4, 8, 80L) })
        {
            var other = Row(order, day, 10, after, TransactionCode.Sale);
            other.OwnershipNatureFootnoteIds = ["F2"];
            rows.Add(other);
        }

        InsiderPositionBalances
            .ResolveBalances(rows)
            .Select(balance =>
                (
                    balance.Closing.SharesOwnedAfter,
                    string.Join(' ', balance.Rows.Select(row => row.TransactionOrder)),
                    balance.FollowsForm
                )
            )
            .Should()
            .BeEquivalentTo([(2_048_273L, "0 1 2", true), (80L, "3 4", false)]);
    }

    [Theory]
    [InlineData("accession")]
    [InlineData("table")]
    [InlineData("class")]
    [InlineData("ownership")]
    [InlineData("holder")]
    [InlineData("numbered holder")]
    [InlineData("balance footnote")]
    public void RowThatIsNotOfTheSameBalance_ProvesNothing(string differs)
    {
        var rows = Recorded().Take(3).ToList();
        var middle = rows[1];
        if (differs == "accession")
            middle.AccessionNumber = "0001628280-25-055939";
        else if (differs == "table")
            middle.SecurityKind = InsiderSecurityKind.Derivative;
        else if (differs == "class")
            middle.SecurityTitle = "Class B Common Stock";
        else if (differs == "ownership")
            middle.OwnershipNature = OwnershipNature.Direct;
        else if (differs == "holder")
            middle.NatureOfOwnership = "By Spouse";
        else if (differs == "numbered holder")
            middle.NatureOfOwnership = "See footnote (2)";
        else
            middle.BalanceFootnoteIds = ["F3"];

        var order = InsiderFilingOrder.Of(rows);

        order.Rows.Select(row => row.TransactionOrder).Should().Equal(0, 2, 1);
        (order.FollowsForm, order.IsUndecided).Should().Be((false, false));
    }

    [Fact]
    public void HoldingLineListedBetweenTrades_ComesLast()
    {
        var rows = Recorded().Take(3).ToList();
        var holding = Row(9, 5, 2_048_273, 2_048_273, TransactionCode.Holding);
        rows.Insert(0, holding);

        InsiderFilingOrder.Of(rows).Rows.Should().Equal(rows[1], rows[2], rows[3], holding);
        InsiderPositionBalances
            .Resolve(rows)
            .Rows.Sum(row => row.SharesOwnedAfter)
            .Should()
            .Be(2_048_273);
    }

    // A sale of 10 on the 8th closing at 100, listed before one of 100 on the 5th. With its balance
    // missing the second is stored as closing at 0, where the form's order would seem to run.
    [Theory]
    [InlineData(null)]
    [InlineData(0)] // Stated, yet stored no differently, so it proves no more.
    public void ClosingStoredAsZero_ProvesNothingFromTheDocumentOrTheDatabase(int? stated)
    {
        var rows = new List<InsiderTransaction>
        {
            Filed(Row(0, 8, 10, 100, TransactionCode.Sale), 10, 100),
            Filed(Row(1, 5, 100, 0, TransactionCode.Sale), 100, stated),
        };

        foreach (var read in new[] { rows, Stored(rows) })
        {
            InsiderFilingOrder.Of(read).FollowsForm.Should().BeFalse();
            InsiderPositionBalances
                .Resolve(read)
                .Rows.Should()
                .ContainSingle()
                .Which.SharesOwnedAfter.Should()
                .Be(100);
        }
    }

    [Theory]
    [InlineData("2123273.6", "2048273.1")] // Half a share apart and equal once cut.
    [InlineData("2123273.5", "2048273.5")] // Exact, yet no stored row could show it.
    public void FractionsInTheDocument_ProveNothing(string second, string third)
    {
        var rows = Recorded().Take(3).ToList();
        Filed(rows[0], rows[0].Shares, rows[0].SharesOwnedAfter);
        Filed(rows[1], rows[1].Shares, Amount(second));
        Filed(rows[2], rows[2].Shares, Amount(third));

        var order = InsiderFilingOrder.Of(rows);

        order.FollowsForm.Should().BeFalse();
        order.Rows.Select(row => row.TransactionOrder).Should().Equal(0, 2, 1);

        static decimal Amount(string text) =>
            decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public void StatedWholeAmounts_ProveTheOrderFromTheDocumentAsFromTheDatabase()
    {
        var rows = Recorded()
            .Take(3)
            .Select(row => Filed(row, row.Shares, row.SharesOwnedAfter))
            .ToList();

        foreach (var read in new[] { rows, Stored(rows) })
        {
            InsiderFilingOrder.Of(read).FollowsForm.Should().BeTrue();
            InsiderPositionBalances
                .Resolve(read)
                .Rows.Should()
                .ContainSingle()
                .Which.SharesOwnedAfter.Should()
                .Be(2_048_273);
        }
    }

    // A row as the parser reads it, with the amounts its document states.
    private static InsiderTransaction Filed(InsiderTransaction row, decimal? shares, decimal? after)
    {
        row.FiledShares = shares;
        row.FiledSharesAfter = after;
        row.FiledTerms = "";
        return row;
    }

    // The same rows as the database gives them back, which holds whole numbers alone.
    private static List<InsiderTransaction> Stored(List<InsiderTransaction> rows) =>
        rows.Select(row =>
                Row(
                    row.TransactionOrder,
                    row.TransactionDate.Day,
                    row.Shares,
                    row.SharesOwnedAfter,
                    row.TransactionCode,
                    row.AcquiredDisposed
                )
            )
            .ToList();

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
