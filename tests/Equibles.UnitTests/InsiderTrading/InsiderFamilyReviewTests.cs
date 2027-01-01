using System.Xml.Linq;
using Equibles.InsiderTrading.BusinessLogic;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.InsiderTrading.Repositories.Holdings;
using Equibles.InsiderTrading.Repositories.Holdings.Models;
using Equibles.TestSupport;

namespace Equibles.UnitTests.InsiderTrading;

// Trades and balances that look alike and are not one: each was paired, closed or added up wrongly.
public class InsiderFamilyReviewTests
{
    private const string Original = "0000000001-26-000001";
    private const string Amendment = "0000000001-26-000002";
    private const string SecondAmendment = "0000000001-26-000003";

    // The recorded exercise of an option expiring in one year, filed a second time for an option equal
    // in every stored column that expires two years later.
    [Fact]
    public void OptionsThatDifferInTheirExpiryAlone_PairWithTheirOwn()
    {
        static XElement Option(XElement root) =>
            root.Element("derivativeTable").Elements("derivativeTransaction").First();
        static void SetExpiry(XElement option, string date) =>
            option.Element("expirationDate").ReplaceNodes(new XElement("value", date));

        var original = RecordedOwnershipFilings.FamilyFiling(
            "0001610717-26-000316",
            edit: root =>
            {
                SetExpiry(Option(root), "2029-05-15");
                var second = new XElement(Option(root));
                SetExpiry(second, "2031-05-15");
                Option(root).AddAfterSelf(second);
            }
        );
        var amendment = RecordedOwnershipFilings.FamilyFiling(
            "0001610717-26-000402",
            edit: root =>
            {
                root.Element("nonDerivativeTable").RemoveNodes();
                var restated = new XElement(
                    Option(RecordedOwnershipFilings.Root("0001610717-26-000316"))
                );
                SetExpiry(restated, "2031-05-15");
                root.Element("derivativeTable").ReplaceNodes(restated);
            }
        );

        var family = InsiderFamilyReconciliation.Reconcile([original, amendment]);

        var left = original.Rows.Where(row =>
            row.SecurityKind == InsiderSecurityKind.Derivative && family.Kept.Contains(row)
        );
        // The first of the two in the file, which expires first.
        left.Should()
            .ContainSingle()
            .Which.TransactionOrder.Should()
            .Be(
                original
                    .Rows.Where(row => row.SecurityKind == InsiderSecurityKind.Derivative)
                    .Min(row => row.TransactionOrder)
            );
    }

    [Theory]
    [InlineData("100.4", "100.6")] // Both are stored as 100.
    [InlineData("0", null)] // A stated zero and no balance are both stored as 0.
    public void BalancesThatDifferAsFiledAlone_PairWithTheirOwn(string first, string second)
    {
        var rows = new[] { first, second }
            .Select((balance, order) => Row(Original, order, 10, Stated(balance)))
            .ToArray();
        var amended = Row(Amendment, 0, 10, Stated(second));

        InsiderFamilyReconciliation
            .Reconcile([Filing(Original, rows), Filing(Amendment, amended)])
            .Kept.Should()
            .BeEquivalentTo([rows[0], amended]);

        static decimal? Stated(string balance) =>
            balance == null
                ? null
                : decimal.Parse(balance, System.Globalization.CultureInfo.InvariantCulture);
    }

    // The recorded purchase, its holder corrected from the LLC to the trust, with one value of it
    // changed: two holders that trade equal lots and end at nothing made two trades.
    [Theory]
    [InlineData("0.80", 2)]
    [InlineData("0.75", 1)]
    public void AnotherHolderAtAnotherPrice_IsAnotherTradeEvenAtEqualBalances(
        string price,
        int trades
    )
    {
        static void EndsAtZero(XElement root) =>
            root.Descendants("nonDerivativeTransaction")
                .Single()
                .Descendants("sharesOwnedFollowingTransaction")
                .Single()
                .Element("value")
                .Value = "0";

        InsiderFamilyReconciliation
            .Reconcile([
                RecordedOwnershipFilings.FamilyFiling("0001437749-26-038451", edit: EndsAtZero),
                RecordedOwnershipFilings.FamilyFiling(
                    "0001437749-26-039039",
                    edit: root =>
                    {
                        EndsAtZero(root);
                        root.Descendants("transactionPricePerShare")
                            .Single()
                            .Element("value")
                            .Value = price;
                    }
                ),
            ])
            .Kept.Count(row => row.TransactionCode == TransactionCode.Purchase)
            .Should()
            .Be(trades);
    }

    [Fact]
    public void UnresolvedTrade_EndsNoHolding()
    {
        // Two equal sales of the trust, and a third amount that could correct either of them.
        var holding = Holding(Original, 2, 500, "By Trust");
        var original = Filing(
            Original,
            Row(Original, 0, 10, 90, "By Trust"),
            Row(Original, 1, 10, 80, "By Trust"),
            holding
        );
        var amended = Row(Amendment, 0, 12, 0, "By Trust");

        var family = InsiderFamilyReconciliation.Reconcile([original, Filing(Amendment, amended)]);

        family.Unresolved.Should().Equal(amended);
        family.Kept.Should().Contain(holding);
    }

    [Fact]
    public void UnresolvedTrade_LendsNoBalanceToALaterFold()
    {
        // The second amendment holds 600 directly. Read from the unresolved 100 of the first one it
        // would have risen by exactly the trust's 500.
        var trust = Holding(Original, 2, 500, "By Trust");
        var original = Filing(Original, Row(Original, 0, 10, 90), Row(Original, 1, 10, 80), trust);
        var unresolved = Row(Amendment, 0, 12, 100);
        var direct = Holding(SecondAmendment, 0, 600);

        var family = InsiderFamilyReconciliation.Reconcile([
            original,
            Filing(Amendment, unresolved),
            Filing(
                SecondAmendment,
                direct,
                Row(SecondAmendment, 1, 7, 3, code: TransactionCode.Gift)
            ),
        ]);

        family.Unresolved.Should().Equal(unresolved);
        family.Kept.Should().Contain(trust).And.Contain(direct);
    }

    [Fact]
    public void BalanceOfAnotherClass_IsNotFollowed()
    {
        // A sale of Class A starts from 100 on the day Class B closes at 100.
        var classA = Row(Original, 0, 10, 90, title: "Class A Common Stock");
        var classB = Row(Amendment, 0, 5, 100, title: "Class B Common Stock");

        ReadBoth([classA, classB]).Should().Be((190, 190));
    }

    [Fact]
    public void BalanceOfAnotherHolder_IsNotFollowed()
    {
        var spouse = Row(Original, 0, 10, 90, "By Spouse");
        var trust = Row(Amendment, 0, 5, 100, "By Trust");

        ReadBoth([spouse, trust]).Should().Be((190, 190));
    }

    [Theory]
    [InlineData("By Trust", "Trust")]
    [InlineData("By HCWG LLC.", "by HCWG, L.L.C.")]
    public void OneHolderSpeltTwoWaysInOneFiling_IsOneBalance(string first, string second)
    {
        ReadBoth([Row(Original, 0, 10, 100, first), Row(Original, 1, 10, 90, second)])
            .Should()
            .Be((90, 90));
    }

    [Fact]
    public void HoldersNumberedByFootnote_StaySeparateInTheirFiling()
    {
        ReadBoth([
                Row(Original, 0, 10, 100, "By Trust (1)"),
                Row(Original, 1, 10, 90, "By Trust (2)"),
            ])
            .Should()
            .Be((190, 190));
    }

    [Fact]
    public void TradesListedNewestFirst_CloseAtTheNewestDay()
    {
        var newest = Row(Original, 0, 10, 80, "By Trust");
        newest.TransactionDate = newest.TransactionDate.AddDays(1);

        ReadBoth([newest, Row(Original, 1, 10, 90, "By Trust")]).Should().Be((80, 80));
    }

    // The current position and the quarter-end count of the same rows.
    private static (long Current, long Quarter) ReadBoth(List<InsiderTransaction> rows) =>
        (
            InsiderOwnershipPositionCalculator.Build(rows, []).TotalShares,
            InsiderHoldings
                .Count(
                    rows.GroupBy(row => row.AccessionNumber)
                        .Select(filing => new InsiderHoldingsFiling
                        {
                            OwnerCik = "1",
                            OwnerName = "Owner One",
                            Family = InsiderFilingFamilies.KeyOf(filing.First()),
                            Rows = filing.ToList(),
                        })
                        .ToList(),
                    new InsiderHoldingsIssuer("Issuer", new HashSet<string> { "2" }),
                    InsiderHolderDirectory.OfInstitutions([]),
                    new HashSet<string>(),
                    []
                )
                .Shares
        );

    private static InsiderFamilyFiling Filing(string accession, params InsiderTransaction[] rows) =>
        new(accession, rows[0].FilingDate, accession != Original, false, rows);

    private static InsiderTransaction Holding(
        string accession,
        int order,
        long shares,
        string nature = null
    )
    {
        var row = Row(accession, order, shares, shares, nature, code: TransactionCode.Holding);
        row.AcquiredDisposed = AcquiredDisposed.Acquired;
        return row;
    }

    private static InsiderTransaction Row(
        string accession,
        int order,
        long shares,
        decimal? after,
        string nature = null,
        string title = "Common Stock",
        TransactionCode code = TransactionCode.Sale
    ) =>
        new()
        {
            AccessionNumber = accession,
            TransactionOrder = order,
            TransactionCode = code,
            FilingDate = new DateOnly(2026, 3, accession[^1] - '0' + 3),
            TransactionDate = new DateOnly(2026, 3, 2),
            IsAmendment = accession != Original,
            SupersededAccessionNumber = accession == Original ? null : Original,
            SecurityKind = InsiderSecurityKind.NonDerivative,
            SecurityTitle = title,
            AcquiredDisposed = AcquiredDisposed.Disposed,
            OwnershipNature = nature == null ? OwnershipNature.Direct : OwnershipNature.Indirect,
            NatureOfOwnership = nature,
            Shares = shares,
            FiledShares = shares,
            SharesOwnedAfter = (long)(after ?? 0),
            FiledSharesAfter = after,
            ReportedPricePerShare = 5,
            ParserVersion = InsiderTransaction.CurrentParserVersion,
        };
}
