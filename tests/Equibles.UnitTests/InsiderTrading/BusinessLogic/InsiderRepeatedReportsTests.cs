using Equibles.InsiderTrading.BusinessLogic;
using Equibles.InsiderTrading.Data.Models;
using Equibles.Integrations.Sec.Models;

namespace Equibles.UnitTests.InsiderTrading.BusinessLogic;

// Record-replay against real Forms 4 one reporting owner filed more than once for the same trades
// (and against look-alikes that are separate trades), read from EDGAR.
public class InsiderRepeatedReportsTests
{
    private static readonly Guid Issuer = Guid.NewGuid();
    private static readonly Guid Owner = Guid.NewGuid();

    private static List<InsiderTransaction> Parse(
        string asset,
        string accession,
        DateOnly filingDate,
        Guid? owner = null
    )
    {
        var xml = File.ReadAllText(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "InsiderTrading",
                "RepeatedReports",
                asset
            )
        );
        var root = InsiderFilingParser.TryGetOwnershipRoot(xml);
        var form = root.Element("documentType")!.Value;
        var filing = new FilingData
        {
            AccessionNumber = accession,
            Form = form,
            FilingDate = filingDate,
        };
        return InsiderFilingParser.ParseTransactions(
            root,
            new InsiderOwner
            {
                Id = owner ?? Owner,
                OwnerCik = "1",
                Name = "Owner",
            },
            Issuer,
            filing,
            form.EndsWith("/A", StringComparison.Ordinal)
        );
    }

    private static List<InsiderTransaction> Trades(IEnumerable<InsiderTransaction> rows) =>
        rows.Where(InsiderRepeatedReports.IsTrade).ToList();

    private static List<InsiderTransaction> DoubleSubmission(
        string accessionSuffix,
        DateOnly filed
    ) =>
        Parse(
            $"double-submission-0001976408-26-000{accessionSuffix}.xml",
            $"0001976408-26-000{accessionSuffix}",
            filed
        );

    private static readonly DateOnly SubmissionDay = new(2026, 9, 16);

    [Fact]
    public void Mark_JointReportSplitAcrossTwoAccessions_MarksTheLaterAccessionWhole()
    {
        // A fund manager filed one joint Form 4 for more than ten reporting owners as two accessions
        // under the same lead owner: 0001104659-26-134821 and -134824, both filed 2026-12-04.
        var first = Parse(
            "joint-split-0001104659-26-134821.xml",
            "0001104659-26-134821",
            new DateOnly(2026, 12, 4)
        );
        var second = Parse(
            "joint-split-0001104659-26-134824.xml",
            "0001104659-26-134824",
            new DateOnly(2026, 12, 4)
        );

        // Arrival order never decides which report stays.
        var marked = InsiderRepeatedReports.Mark(second.Concat(first));

        Trades(second).Should().NotBeEmpty();
        marked.Should().BeEquivalentTo(Trades(second));
        Trades(second)
            .Should()
            .AllSatisfy(row => row.RepeatOfAccessionNumber.Should().Be("0001104659-26-134821"));
        first.Should().AllSatisfy(row => row.RepeatOfAccessionNumber.Should().BeNull());
    }

    [Fact]
    public void Mark_JointReportSplitWithRewrappedFootnotes_MarksTheLaterAccessionWhole()
    {
        // 0001104659-26-131715 and -131716, both filed 2026-11-24 under one lead owner: the same
        // trades and footnotes, with the footnote lines wrapped differently in the second.
        var first = Parse(
            "joint-split-wrapped-0001104659-26-131715.xml",
            "0001104659-26-131715",
            new DateOnly(2026, 11, 24)
        );
        var second = Parse(
            "joint-split-wrapped-0001104659-26-131716.xml",
            "0001104659-26-131716",
            new DateOnly(2026, 11, 24)
        );

        InsiderRepeatedReports.Mark(first.Concat(second));

        Trades(second)
            .Should()
            .NotBeEmpty()
            .And.AllSatisfy(row => row.RepeatOfAccessionNumber.Should().Be("0001104659-26-131715"));
        first.Should().AllSatisfy(row => row.RepeatOfAccessionNumber.Should().BeNull());
    }

    [Fact]
    public void Mark_FormSubmittedTwice_KeepsTheFirstAccession()
    {
        // 0001976408-26-000849 and -000850: the same Form 4 submitted twice minutes apart.
        var first = DoubleSubmission("849", SubmissionDay);
        var second = DoubleSubmission("850", SubmissionDay);

        InsiderRepeatedReports.Mark(first.Concat(second));

        Trades(second)
            .Should()
            .HaveCount(2)
            .And.AllSatisfy(row => row.RepeatOfAccessionNumber.Should().Be("0001976408-26-000849"));
        first.Should().AllSatisfy(row => row.RepeatOfAccessionNumber.Should().BeNull());
    }

    [Fact]
    public void Mark_AmendmentOfASupersededOriginal_IsNotARepeatOfTheOriginalsDouble()
    {
        // The 4/A (-000852) supersedes -000849, whose rows the amendment removes; -000850, the
        // double of -000849, is already marked. The amendment now carries the trades.
        var original = DoubleSubmission("849", SubmissionDay);
        var duplicate = DoubleSubmission("850", SubmissionDay);
        var amendment = DoubleSubmission("852", SubmissionDay);
        InsiderRepeatedReports.Mark(original.Concat(duplicate));

        var marked = InsiderRepeatedReports.Mark(duplicate.Concat(amendment));

        marked.Should().BeEmpty();
        amendment.Should().AllSatisfy(row => row.RepeatOfAccessionNumber.Should().BeNull());
    }

    [Fact]
    public void Mark_LaterFormListingEarlierTrades_MarksOnlyTheRelistedDirectRows()
    {
        // 0001104659-26-111575 lists the eight trades -110132 already reported, then one new sale.
        var earlier = Parse(
            "relisted-trades-0001104659-26-110132.xml",
            "0001104659-26-110132",
            new DateOnly(2026, 9, 24)
        );
        var later = Parse(
            "relisted-trades-0001104659-26-111575.xml",
            "0001104659-26-111575",
            new DateOnly(2026, 9, 29)
        );

        InsiderRepeatedReports.Mark(later.Concat(earlier));

        var laterTrades = Trades(later);
        laterTrades.Should().HaveCount(9);
        laterTrades
            .Where(row => row.RepeatOfAccessionNumber == null)
            .Should()
            .ContainSingle()
            .Which.TransactionDate.Should()
            .Be(new DateOnly(2026, 9, 28));
        laterTrades
            .Where(row => row.RepeatOfAccessionNumber != null)
            .Should()
            .HaveCount(8)
            .And.AllSatisfy(row => row.RepeatOfAccessionNumber.Should().Be("0001104659-26-110132"));
        earlier.Should().AllSatisfy(row => row.RepeatOfAccessionNumber.Should().BeNull());
    }

    [Fact]
    public void Mark_EachEarlierDirectRowAbsorbsOneRepeat()
    {
        var earlier = Parse(
            "relisted-trades-0001104659-26-110132.xml",
            "0001104659-26-110132",
            new DateOnly(2026, 9, 24)
        );
        var lastSale = Trades(earlier)
            .Single(row => row.TransactionDate == new DateOnly(2026, 9, 23));
        var later = new List<InsiderTransaction>
        {
            Copy(lastSale, "0001104659-26-111575", new DateOnly(2026, 9, 29), order: 0),
            Copy(lastSale, "0001104659-26-111575", new DateOnly(2026, 9, 29), order: 1),
        };

        InsiderRepeatedReports.Mark(earlier.Concat(later));

        later.Count(row => row.RepeatOfAccessionNumber != null).Should().Be(1);
        later
            .Single(row => row.RepeatOfAccessionNumber != null)
            .TransactionOrder.Should()
            .Be(0, "the first listed row takes the earlier report");
    }

    [Theory]
    [InlineData(
        "other-trusts-b-0001433644-26-000018.xml",
        "other-trusts-b-0001433644-26-000019.xml"
    )]
    [InlineData(
        "other-trusts-a-0001876042-26-000312.xml",
        "other-trusts-a-0001876042-26-000313.xml"
    )]
    public void Mark_SameLotsHeldInOtherTrusts_MarksNothing(string firstAsset, string secondAsset)
    {
        // One filing per set of trusts, filed minutes apart: identical lots and prices, but each
        // trust is its own holder, named in the filed nature of ownership.
        var filed = new DateOnly(2026, 11, 10);
        var first = Parse(firstAsset, "0000000000-26-000001", filed);
        var second = Parse(secondAsset, "0000000000-26-000002", filed);

        InsiderRepeatedReports.Mark(first.Concat(second)).Should().BeEmpty();
    }

    [Fact]
    public void Mark_SameTradesUnderAnotherLeadOwner_MarksNothing()
    {
        var first = Parse(
            "joint-split-0001104659-26-134821.xml",
            "0001104659-26-134821",
            new DateOnly(2026, 12, 4)
        );
        var second = Parse(
            "joint-split-0001104659-26-134824.xml",
            "0001104659-26-134824",
            new DateOnly(2026, 12, 4),
            owner: Guid.NewGuid()
        );

        InsiderRepeatedReports.Mark(first.Concat(second)).Should().BeEmpty();
    }

    [Fact]
    public void Mark_AlreadyMarkedRows_AreNotMarkedAgain()
    {
        var first = DoubleSubmission("849", SubmissionDay);
        var second = DoubleSubmission("850", SubmissionDay);
        InsiderRepeatedReports.Mark(first.Concat(second));

        InsiderRepeatedReports.Mark(first.Concat(second)).Should().BeEmpty();
    }

    [Fact]
    public void TradeKey_PriceWithTrailingZero_IsTheSameTrade()
    {
        var row = Trades(DoubleSubmission("849", SubmissionDay))[0];
        var padded = Copy(row, "0001976408-26-000850", SubmissionDay, order: 0);
        padded.ReportedPricePerShare = decimal.Parse(
            row.ReportedPricePerShare.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + "0",
            System.Globalization.CultureInfo.InvariantCulture
        );

        InsiderRepeatedReports.TradeKey(padded).Should().Be(InsiderRepeatedReports.TradeKey(row));
    }

    private static InsiderTransaction Copy(
        InsiderTransaction row,
        string accession,
        DateOnly filed,
        int order
    ) =>
        new()
        {
            InsiderOwnerId = row.InsiderOwnerId,
            EquityIssuerId = row.EquityIssuerId,
            AccessionNumber = accession,
            FilingDate = filed,
            TransactionOrder = order,
            SecurityKind = row.SecurityKind,
            SecurityTitle = row.SecurityTitle,
            TransactionDate = row.TransactionDate,
            TransactionCode = row.TransactionCode,
            Shares = row.Shares,
            ReportedPricePerShare = row.ReportedPricePerShare,
            PricePerShare = row.PricePerShare,
            SharesOwnedAfter = row.SharesOwnedAfter,
            AcquiredDisposed = row.AcquiredDisposed,
            OwnershipNature = row.OwnershipNature,
            NatureOfOwnership = row.NatureOfOwnership,
        };

    [Theory]
    [InlineData(AcquiredDisposed.Disposed, 0)]
    [InlineData(AcquiredDisposed.Acquired, 1)]
    public void Mark_InsideOneFamily_OnlyADirectionCorrectionRepeats(
        AcquiredDisposed amended,
        int marked
    )
    {
        // Two identical lots, one restated by the amendment: reconciled, each filing holds one.
        var original = Lot("0000000001-26-000001", AcquiredDisposed.Disposed, 2);
        var amendment = Lot("0000000001-26-000002", amended, 9);
        amendment.SupersededAccessionNumber = original.AccessionNumber;

        InsiderRepeatedReports.Mark([original, amendment]).Should().HaveCount(marked);

        // Between separate filings the same two rows are one trade reported twice.
        amendment.SupersededAccessionNumber = null;
        amendment.RepeatOfAccessionNumber = null;
        InsiderRepeatedReports.Mark([original, amendment]).Should().Equal(amendment);

        static InsiderTransaction Lot(string accession, AcquiredDisposed direction, int day) =>
            new()
            {
                AccessionNumber = accession,
                FilingDate = new DateOnly(2026, 3, day),
                TransactionDate = new DateOnly(2026, 3, 1),
                TransactionCode = TransactionCode.Sale,
                AcquiredDisposed = direction,
                SecurityTitle = "Common Stock",
                Shares = 100,
                SharesOwnedAfter = 900,
            };
    }
}
