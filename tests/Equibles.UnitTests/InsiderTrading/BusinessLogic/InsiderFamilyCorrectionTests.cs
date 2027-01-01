using System.Xml.Linq;
using Equibles.InsiderTrading.BusinessLogic;
using Equibles.InsiderTrading.Data.Models;
using Equibles.TestSupport;

namespace Equibles.UnitTests.InsiderTrading.BusinessLogic;

// Recorded amendments that correct more than a trade's day, code or amount: one other part of its key,
// its holder, several holders at once, or some of the holders of a security.
public class InsiderFamilyCorrectionTests
{
    private static List<InsiderTransaction> Kept(
        string original,
        string amendment,
        Action<XElement> edit = null
    )
    {
        var family = InsiderFamilyReconciliation.Reconcile([
            RecordedOwnershipFilings.FamilyFiling(original),
            RecordedOwnershipFilings.FamilyFiling(amendment, edit: edit),
        ]);
        family.Unresolved.Should().BeEmpty();
        return family.Kept.ToList();
    }

    private static List<string> Trades(IEnumerable<InsiderTransaction> rows, string accession) =>
        rows.Where(row => row.AccessionNumber == accession && !IsHolding(row))
            .OrderBy(row => row.TransactionOrder)
            .Select(row => $"{row.TransactionOrder}:{row.Shares}")
            .ToList();

    // Every holding left, as holder and balance.
    private static List<(string Holder, long Shares)> Holdings(
        IEnumerable<InsiderTransaction> rows
    ) =>
        rows.Where(row => IsHolding(row) && row.SecurityKind == InsiderSecurityKind.NonDerivative)
            .Select(row => (row.NatureOfOwnership ?? "Direct", row.SharesOwnedAfter))
            .ToList();

    private static bool IsHolding(InsiderTransaction row) =>
        row.TransactionCode == TransactionCode.Holding;

    [Theory]
    [InlineData("0000025475-26-000100", "0000025475-26-000104")] // Disposed becomes acquired.
    [InlineData("0002150162-26-000001", "0001213900-26-127748")] // The title named the company.
    [InlineData("0001628280-26-079825", "0001628280-26-080022")] // Ten rows a day later, three alike but for their balance.
    public void OnePartOfTheKeyCorrectedAtTheSameBalance_ReplacesTheTrade(
        string original,
        string amendment
    )
    {
        var rows = Kept(original, amendment);

        Trades(rows, original).Should().BeEmpty();
        Trades(rows, amendment)
            .Should()
            .HaveCount(
                RecordedOwnershipFilings.FamilyFiling(amendment).Rows.Count(row => !IsHolding(row))
            );
    }

    [Fact]
    public void ThreeEqualCandidates_StayUnpaired()
    {
        // The same three unit rows with one balance: which was corrected into which cannot be told.
        static void OneBalance(XElement root)
        {
            foreach (
                var balance in root.Element("derivativeTable")
                    .Descendants("sharesOwnedFollowingTransaction")
            )
                balance.Element("value").Value = "190";
        }
        var family = InsiderFamilyReconciliation.Reconcile([
            RecordedOwnershipFilings.FamilyFiling("0001628280-26-079825", edit: OneBalance),
            RecordedOwnershipFilings.FamilyFiling("0001628280-26-080022", edit: OneBalance),
        ]);

        family
            .Kept.Count(row =>
                row.SecurityKind == InsiderSecurityKind.Derivative && !IsHolding(row)
            )
            .Should()
            .Be(6);
    }

    [Fact]
    public void HolderCorrected_ReplacesTheTradeAtTheOtherHoldersBalance()
    {
        // The purchase moves from the LLC to the trust, whose own balance follows it. The trust's old
        // holding is the balance before that purchase, so the new one takes its place.
        var rows = Kept("0001437749-26-038451", "0001437749-26-039039");

        Trades(rows, "0001437749-26-038451").Should().BeEmpty();
        rows.Single(row => !IsHolding(row)).SharesOwnedAfter.Should().Be(1_976_347);
        Holdings(rows).Should().BeEquivalentTo([("By LLC", 102_597L)]);
    }

    [Fact]
    public void IdenticalLotsOfOneDay_ArePairedOnlyWithTheirOwnHolder()
    {
        // Three trusts gave up 48,000 shares each on one day, two of them at one balance.
        const string original = "0001254012-26-000004";
        const string amendment = "0001254012-26-000005";
        Trades(Kept(original, amendment), amendment).Should().HaveCount(6);

        // Restated for a fourth trust alone, the lot could be any of the three, so none goes.
        var rows = Kept(
            original,
            amendment,
            root =>
            {
                var table = root.Element("nonDerivativeTable");
                table.Elements().Skip(1).Remove();
                table.Descendants("natureOfOwnership").Single().Element("value").Value =
                    "By a fourth trust";
            }
        );
        Trades(rows, original).Should().HaveCount(6);
        Trades(rows, amendment).Should().HaveCount(1);
    }

    [Fact]
    public void AddedTradeBesideUnrestatedOnes_Counts()
    {
        var rows = Kept("0001193125-26-494795", "0001193125-26-494928");

        Trades(rows, "0001193125-26-494795").Should().HaveCount(2);
        Trades(rows, "0001193125-26-494928").Should().Equal("0:53030");
    }

    [Fact]
    public void HoldingsOfOtherHoldersListed_KeepTheUnlistedHolder()
    {
        Holdings(Kept("0002095785-26-000001", "0002095785-26-000003"))
            .Should()
            .BeEquivalentTo([
                ("By Daughter", 334L),
                ("By Kesston Group, LLC", 28_811L),
                ("By Son", 334L),
            ]);
    }

    [Fact]
    public void HoldingAddedToAnotherHolders_Goes()
    {
        // The direct holding rose by exactly the corporation's 70,360.
        Holdings(Kept("0002089133-26-000006", "0002089133-26-000008"))
            .Should()
            .BeEquivalentTo([("By Beneficiary IRA", 6_143L), ("Direct", 98_102L)]);
    }

    [Fact]
    public void ShorterListNamingNoEarlierHolder_ReplacesTheSecurity()
    {
        Holdings(Kept("0001403412-26-000012", "0001403412-26-000019"))
            .Should()
            .BeEquivalentTo([("Direct", 5_410_284L)]);
    }

    [Fact]
    public void TradeClosingAHolderAtZero_EndsItsOlderHolding()
    {
        Holdings(Kept("0001628280-26-073770", "0001829238-26-000013"))
            .Should()
            .BeEquivalentTo([
                ("Direct", 105_838L),
                ("by Carriage Square", 4_769L),
                ("by Lester Family Holdings", 16_000L),
            ]);
    }

    [Fact]
    public void SaleRestatedAsTheSumOfItsParts_ReplacesEveryPart()
    {
        // 888,521 shares sold directly and 500,000 through trusts become one direct sale.
        var rows = Kept("0001628280-26-078224", "0001628280-26-078657");

        Trades(rows, "0001628280-26-078224").Should().BeEmpty();
        Trades(rows, "0001628280-26-078657").Should().Equal("0:1388521");
        Holdings(rows)
            .Should()
            .BeEquivalentTo([
                ("By Family Trusts", 24_753_252L),
                ("By Limited Liability Companies", 6_381_734L),
            ]);
    }

    [Fact]
    public void GrantDeniedInWordsButRestated_StaysCounted()
    {
        // The remarks say the grant did not occur; the row restates its 13,060 units at balance zero.
        Trades(Kept("0002160576-26-000004", "0002160576-26-000006"), "0002160576-26-000006")
            .Should()
            .Equal("0:13060", "1:59600");
    }

    [Fact]
    public void ZeroShareRowThatRestatesNothing_DeletesNothing()
    {
        // A row of zero shares corrects a balance; the award of 52 shares is not its predecessor.
        var rows = Kept("0001234544-26-000001", "0001234544-26-000002");

        Trades(rows, "0001234544-26-000001").Should().Equal("0:52");
        Trades(rows, "0001234544-26-000002").Should().Equal("0:0");
    }
}
