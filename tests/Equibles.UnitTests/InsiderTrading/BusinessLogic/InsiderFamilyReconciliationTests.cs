using System.Xml.Linq;
using Equibles.InsiderTrading.BusinessLogic;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories.Holdings;
using Equibles.TestSupport;

namespace Equibles.UnitTests.InsiderTrading.BusinessLogic;

// Each case is a recorded filing with its amendment, or one with a single value changed where no
// recorded filing shows the rule.
public class InsiderFamilyReconciliationTests
{
    private const string TwelveSales = "0000899140-26-000825";
    private const string OneSaleRestated = "0000899140-26-001169";
    private const string SevenTrades = "0001886518-26-000008";
    private const string WithheldSharesCorrected = "0001886518-26-000009";
    private const string TwoEqualExercises = "0001859690-26-000166";

    private static InsiderFamilyReconciliation Reconcile(params string[] accessions) =>
        InsiderFamilyReconciliation.Reconcile(
            accessions.Select(accession => RecordedOwnershipFilings.FamilyFiling(accession))
        );

    private static List<string> Rows(
        InsiderFamilyReconciliation reconciliation,
        string accession,
        bool holdings = false
    ) =>
        reconciliation
            .Kept.Where(row =>
                row.AccessionNumber == accession
                && (row.TransactionCode == TransactionCode.Holding) == holdings
            )
            .OrderBy(row => row.TransactionOrder)
            .Select(row => $"{row.TransactionOrder}:{row.Shares}")
            .ToList();

    [Fact]
    public void AmendmentOfOneTrade_LeavesTheOthers()
    {
        var family = Reconcile(TwelveSales, OneSaleRestated);

        family
            .Kept.Count(row => row.TransactionCode == TransactionCode.Sale)
            .Should()
            .Be(12, "eleven stay with the original and the restated one counts once");
        Rows(family, OneSaleRestated).Should().Equal("0:8594");
        Rows(family, TwelveSales).Should().HaveCount(11).And.NotContain("0:8594");
        Rows(family, TwelveSales, holdings: true).Should().HaveCount(3);
        family.Unresolved.Should().BeEmpty();
    }

    [Fact]
    public void CorrectedShares_ReplaceTheTradeOfTheSameKey()
    {
        var family = Reconcile(SevenTrades, WithheldSharesCorrected);

        Rows(family, WithheldSharesCorrected).Should().Equal("0:4133");
        Rows(family, SevenTrades)
            .Should()
            .Equal("0:6000", "2:1000", "3:226", "4:113", "5:113", "7:6000");
        Rows(family, SevenTrades, holdings: true).Should().ContainSingle();
    }

    [Fact]
    public void CorrectedExercise_ReplacesBothItsRowsAndKeepsTheSales()
    {
        var family = Reconcile("0001610717-26-000316", "0001610717-26-000402");

        Rows(family, "0001610717-26-000402").Should().Equal("0:71000", "1:71000");
        Rows(family, "0001610717-26-000316")
            .Should()
            .Equal("1:3300", "2:800", "3:600", "4:1100", "5:16100", "6:25964", "7:2300");
        Rows(family, "0001610717-26-000316", holdings: true).Should().HaveCount(7);
    }

    [Fact]
    public void EveryTradeRestated_LeavesNoneOfTheOriginals()
    {
        // Four keys hold two rows each, in another order than the original lists them.
        var family = Reconcile("0000914190-26-000122", "0000914190-26-000169");

        Rows(family, "0000914190-26-000122").Should().BeEmpty();
        Rows(family, "0000914190-26-000169").Should().HaveCount(10);
        Rows(family, "0000914190-26-000122", holdings: true).Should().HaveCount(10);
        family.Unresolved.Should().BeEmpty();
    }

    [Fact]
    public void HoldingsOfOneTable_ReplaceThatTableAsAWhole()
    {
        var family = Reconcile("0001403412-26-000012", "0001403412-26-000019");

        Rows(family, "0001403412-26-000012").Should().HaveCount(4);
        Rows(family, "0001403412-26-000012", holdings: true)
            .Should()
            .BeEmpty("one direct holding restates the four held through trusts");
        Rows(family, "0001403412-26-000019", holdings: true).Should().Equal("0:5410284");
    }

    [Fact]
    public void HoldingsOfOneTable_LeaveTheOtherTable()
    {
        var original = RecordedOwnershipFilings.FamilyFiling("0000914190-26-000122");
        var amendment = RecordedOwnershipFilings.FamilyFiling("0000899751-26-000098");

        var family = InsiderFamilyReconciliation.Reconcile([original, amendment]);

        Rows(family, "0000914190-26-000122", holdings: true).Should().HaveCount(10);
    }

    [Fact]
    public void WithdrawalInWordsOnly_LeavesTheAward()
    {
        // The amendment's remarks withdraw the award of 332,370 shares; its rows state a holding
        // alone. Remarks decide nothing here, so the award stays shown as first filed.
        var family = Reconcile("0000899751-26-000077", "0000899751-26-000098");

        Rows(family, "0000899751-26-000077").Should().Equal("1:332370");
        Rows(family, "0000899751-26-000098", holdings: true).Should().Equal("0:537658");
    }

    [Fact]
    public void ZonedOriginalDate_TradeCountsOnce()
    {
        var family = Reconcile("0001477932-26-005466", "0001477932-26-005514");

        family
            .Kept.Where(row => row.TransactionCode == TransactionCode.Sale)
            .Should()
            .ContainSingle()
            .Which.AccessionNumber.Should()
            .Be("0001477932-26-005514");
    }

    [Theory]
    [InlineData("0", 0, 0)]
    [InlineData("0.5", 1, 1)]
    [InlineData("n/a", 1, 1)]
    [InlineData(null, 1, 1)]
    public void ZeroShares_CancelTheTradeOnlyWhenZeroIsFiled(
        string filed,
        int originalsKept,
        int unresolved
    )
    {
        var family = InsiderFamilyReconciliation.Reconcile([
            RecordedOwnershipFilings.FamilyFiling(SevenTrades),
            RecordedOwnershipFilings.FamilyFiling(
                WithheldSharesCorrected,
                edit: root =>
                    SetShares(root.Descendants("nonDerivativeTransaction").Single(), filed)
            ),
        ]);

        family.Kept.Count(row => row.Shares == 4158).Should().Be(originalsKept);
        family.Unresolved.Should().HaveCount(unresolved);
    }

    [Fact]
    public void FiledZeroShares_CancelTheSaleAndKeepItsConversion()
    {
        // A broker sold 383,800 shares by mistake; the amendment restates the sale with zero shares
        // and is silent on the conversion that supplied them.
        var family = Reconcile("0001734563-26-000024", "0001734563-26-000026");

        Rows(family, "0001734563-26-000024").Should().Equal("0:383800", "5:383800");
        Rows(family, "0001734563-26-000024", holdings: true).Should().HaveCount(5);
        Rows(family, "0001734563-26-000026").Should().Equal("0:0");
        family.Unresolved.Should().BeEmpty();
    }

    [Fact]
    public void ZeroSharesAgainstSeveralTrades_NameNoPredecessorAndCancelNone()
    {
        // The same zero row beside two sales of that day and holding: it cannot be told which of them
        // it cancels.
        var cancelling = RecordedOwnershipFilings.FamilyFiling("0001734563-26-000026");
        cancelling.Rows.Should().ContainSingle().Which.FiledShares.Should().Be(0);
        var original = cancelling with
        {
            AccessionNumber = "0001734563-26-000024",
            FilingDate = new DateOnly(2026, 11, 4),
            IsAmendment = false,
            Rows = [Sale(cancelling.Rows[0], 0, 200_000), Sale(cancelling.Rows[0], 1, 183_800)],
        };

        var family = InsiderFamilyReconciliation.Reconcile([original, cancelling]);

        family.Kept.Count(row => row.Shares > 0).Should().Be(2);
        family.Unresolved.Should().ContainSingle();
    }

    private static InsiderTransaction Sale(InsiderTransaction like, int order, long shares) =>
        new()
        {
            AccessionNumber = "0001734563-26-000024",
            TransactionOrder = order,
            TransactionCode = like.TransactionCode,
            TransactionDate = like.TransactionDate,
            SecurityKind = like.SecurityKind,
            SecurityTitle = like.SecurityTitle,
            AcquiredDisposed = like.AcquiredDisposed,
            OwnershipNature = like.OwnershipNature,
            NatureOfOwnership = like.NatureOfOwnership,
            Shares = shares,
            ParserVersion = InsiderTransaction.CurrentParserVersion,
        };

    [Theory]
    [InlineData("transactionDate")]
    [InlineData("transactionCode")]
    public void CorrectedDayOrCode_ReplacesTheOneTradeEqualOtherwise(string corrected)
    {
        var family = InsiderFamilyReconciliation.Reconcile([
            RecordedOwnershipFilings.FamilyFiling(SevenTrades),
            RecordedOwnershipFilings.FamilyFiling(
                WithheldSharesCorrected,
                edit: root =>
                {
                    var trade = root.Descendants("nonDerivativeTransaction").Single();
                    SetShares(trade, "4158");
                    if (corrected == "transactionDate")
                        trade.Element("transactionDate").Element("value").Value = "2026-11-27";
                    else
                        trade.Descendants("transactionCode").Single().Value = "D";
                }
            ),
        ]);

        Rows(family, SevenTrades).Should().NotContain("1:4158").And.HaveCount(6);
        family
            .Replacements.Should()
            .ContainSingle(replacement => replacement.Rule == InsiderReplacementRule.DayOrCode)
            .Which.Original.TransactionOrder.Should()
            .Be(1);
    }

    [Fact]
    public void TradeThatMatchesNothing_IsAdded()
    {
        var family = InsiderFamilyReconciliation.Reconcile([
            RecordedOwnershipFilings.FamilyFiling(SevenTrades),
            RecordedOwnershipFilings.FamilyFiling(
                WithheldSharesCorrected,
                edit: root =>
                    root.Descendants("transactionDate").Single().Element("value").Value =
                        "2026-11-27"
            ),
        ]);

        Rows(family, SevenTrades).Should().HaveCount(7);
        Rows(family, WithheldSharesCorrected).Should().Equal("0:4133");
        family.Unresolved.Should().BeEmpty("an added trade counts");
    }

    // Recorded filing 0001859690-26-000166 reports two exercises of 84 shares at no price on one
    // day, each a real one. What the day-or-code rule does on such a pair is pinned by both cases.
    [Fact]
    public void OneOfTwoEqualExercisesRestated_NewDayIsReadAsACorrectionOfTheOther()
    {
        var family = ReconcileEqualExercises(restateFirst: true);

        // The first exercise is consumed by its restatement, so the second is the only one left that
        // equals the new day's, and the rule replaces it. If the new day's exercise was really an
        // added one, the second is lost: only its filed balance, 50,387 against 50,471, hints at it.
        // The dry run lists the pair with both balances for that reason.
        var correction = family
            .Replacements.Should()
            .ContainSingle(replacement => replacement.Rule == InsiderReplacementRule.DayOrCode)
            .Subject;
        correction.Original.SharesOwnedAfter.Should().Be(50_387);
        correction.Amended.SharesOwnedAfter.Should().Be(50_471);
        family.Kept.Count(IsEqualExercise).Should().Be(2);
    }

    [Fact]
    public void NewDayBesideTwoEqualExercises_IsAnAddedTrade()
    {
        var family = ReconcileEqualExercises(restateFirst: false);

        family.Replacements.Should().BeEmpty("two originals fit, so neither is meant");
        family.Kept.Count(IsEqualExercise).Should().Be(3);
    }

    private static bool IsEqualExercise(InsiderTransaction row) =>
        row.Shares == 84 && row.SecurityKind == InsiderSecurityKind.NonDerivative;

    private static InsiderFamilyReconciliation ReconcileEqualExercises(bool restateFirst) =>
        InsiderFamilyReconciliation.Reconcile([
            RecordedOwnershipFilings.FamilyFiling(TwoEqualExercises),
            RecordedOwnershipFilings.FamilyFiling(
                "0001859690-26-000198",
                edit: root =>
                {
                    var exercises = RecordedOwnershipFilings
                        .Root(TwoEqualExercises)
                        .Descendants("nonDerivativeTransaction")
                        .Skip(3)
                        .ToList();
                    exercises[1].Element("transactionDate").Element("value").Value = "2026-10-02";
                    exercises[1]
                        .Descendants("sharesOwnedFollowingTransaction")
                        .Single()
                        .Element("value")
                        .Value = "50471";
                    root.Element("nonDerivativeTable")
                        .ReplaceNodes(restateFirst ? exercises : exercises.Skip(1));
                }
            ),
        ]);

    [Theory]
    [InlineData(84, 84, 0)] // Shares tell neither apart, so the amended row is left unresolved.
    [InlineData(84, 90, 1)] // A share count found once on each side pairs its rows.
    public void FewerAmendedRows_PairOnlyByAValueUniqueOnBothSides(
        long first,
        long second,
        int replaced
    )
    {
        var original = Filing(false, Row(0, first, 100), Row(1, second, 200));
        var amendment = Filing(true, Row(0, first, 300));

        var family = InsiderFamilyReconciliation.Reconcile([amendment, original]);

        family.Replacements.Should().HaveCount(replaced);
        family.Unresolved.Should().HaveCount(1 - replaced);
        family.Kept.Should().HaveCount(3 - replaced);
    }

    [Fact]
    public void MoreAmendedRows_AddOnlyTheSurplus()
    {
        var original = Filing(false, Row(0, 10, 100));
        var amendment = Filing(true, Row(0, 10, 150), Row(1, 20, 170));

        var family = InsiderFamilyReconciliation.Reconcile([original, amendment]);

        family.Kept.Select(row => row.SharesOwnedAfter).Should().Equal(150, 170);
        family.Unresolved.Should().BeEmpty();
    }

    [Fact]
    public void IdenticalLots_AreConsumedOneForOne()
    {
        var original = Filing(false, Row(0, 10, 100), Row(1, 10, 100), Row(2, 10, 100));
        var amendment = Filing(true, Row(0, 10, 100));

        InsiderFamilyReconciliation
            .Reconcile([original, amendment])
            .Kept.Should()
            .HaveCount(3, "three lots were sold, and the amendment restates one of them");
    }

    [Fact]
    public void AmendmentOfAnAmendment_ReplacesTheCorrectedTrade()
    {
        var original = Filing(false, Row(0, 10, 100), Row(1, 20, 80, TransactionCode.Gift));
        var first = Filing(true, Row(0, 12, 98));
        var second = Filing(true, Row(0, 13, 97)) with
        {
            AccessionNumber = "0000000001-26-000003",
            FilingDate = first.FilingDate.AddDays(1),
        };

        var family = InsiderFamilyReconciliation.Reconcile([second, original, first]);

        family.Kept.Select(row => row.Shares).Should().BeEquivalentTo([20L, 13L]);
    }

    [Fact]
    public void NoSecuritiesDeclared_ClearsEveryHolding()
    {
        var original = Filing(false, Row(0, 10, 10, TransactionCode.Holding));
        var amendment = Filing(true) with { DeclaresNoSecurities = true };

        InsiderFamilyReconciliation.Reconcile([original, amendment]).Kept.Should().BeEmpty();
    }

    [Fact]
    public void HoldingOfAnotherSecurity_StaysAndIsNotReported()
    {
        var other = Row(1, 20, 20, TransactionCode.Holding);
        other.SecurityTitle = "Class B Common Stock";
        var original = Filing(false, Row(0, 10, 10, TransactionCode.Holding), other);
        var amendment = Filing(true, Row(0, 11, 11, TransactionCode.Holding));

        var family = InsiderFamilyReconciliation.Reconcile([original, amendment]);

        family.Kept.Should().BeEquivalentTo([other, amendment.Rows[0]]);
        family.HoldingsKept.Should().BeEmpty("the amendment does not list that security");
    }

    [Fact]
    public void Coverage_TellsAnAmendmentOfAnotherOriginal()
    {
        static InsiderTradeCoverage Of(string amendment, string original) =>
            InsiderFamilyReconciliation.CoverageOf(
                RecordedOwnershipFilings.FamilyFiling(amendment),
                RecordedOwnershipFilings.FamilyFiling(original)
            );

        // Five trades, one with its direction corrected, against the filing of the named date.
        Of("0002117905-26-000023", "0002117905-26-000019").Should().Be(InsiderTradeCoverage.None);
        Of("0002117905-26-000023", "0002117905-26-000020").Should().Be(InsiderTradeCoverage.Every);
        Of("0001193125-26-494928", "0001193125-26-494795").Should().Be(InsiderTradeCoverage.None);
        Of("0001403412-26-000019", "0001403412-26-000012")
            .Should()
            .Be(InsiderTradeCoverage.NoTrades);
    }

    [Theory]
    [InlineData("by HCWG LLC.", "HCWG LLC")]
    [InlineData("By HCWG, L.L.C.", "HCWG LLC")]
    [InlineData("SC  L1 LLC", "SC L1 LLC")]
    [InlineData("See footnote (2)", "")]
    [InlineData("See Footnotes(1)(3)", "")]
    [InlineData("By Trust (See footnote 4)", "TRUST")]
    [InlineData("By Trust (2)", "TRUST")]
    [InlineData("The Tarang Amin 2025 GRAT", "TARANG AMIN 2025 GRAT")]
    [InlineData(null, "")]
    public void HolderNames_HaveOneSpelling(string filed, string expected) =>
        InsiderHolderNames.Holder(filed).Should().Be(expected);

    private static void SetShares(XElement trade, string shares)
    {
        var element = trade.Descendants("transactionShares").Single();
        if (shares == null)
            element.Remove();
        else
            element.Element("value").Value = shares;
    }

    private static InsiderFamilyFiling Filing(bool isAmendment, params InsiderTransaction[] rows)
    {
        var accession = isAmendment ? "0000000001-26-000002" : "0000000001-26-000001";
        foreach (var row in rows)
            row.AccessionNumber = accession;
        return new InsiderFamilyFiling(
            accession,
            new DateOnly(2026, 3, isAmendment ? 12 : 4),
            isAmendment,
            false,
            rows
        );
    }

    private static InsiderTransaction Row(
        int order,
        long shares,
        long after,
        TransactionCode code = TransactionCode.Sale
    ) =>
        new()
        {
            TransactionOrder = order,
            TransactionCode = code,
            TransactionDate = new DateOnly(2026, 3, 2),
            SecurityKind = InsiderSecurityKind.NonDerivative,
            SecurityTitle = "Common Stock",
            AcquiredDisposed = AcquiredDisposed.Disposed,
            Shares = shares,
            FiledShares = shares,
            SharesOwnedAfter = after,
            ReportedPricePerShare = 5,
            ParserVersion = InsiderTransaction.CurrentParserVersion,
        };
}
