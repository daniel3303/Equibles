using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.TestSupport;

namespace Equibles.UnitTests.Sec;

public partial class NormalizedNetInterestIncomeTests
{
    private static readonly DateOnly AnnualNoteDate = new(2013, 2, 25);
    private const string OtherIncomeTag = "NoninterestIncome";

    private static List<(string Tag, FinancialFact Fact)> AnnualPartitionFacts()
    {
        var facts = new List<(string Tag, FinancialFact Fact)>();
        var documents = new Dictionary<string, Guid>();

        void Add(
            string date,
            DocumentType form,
            string start,
            string end,
            SecFiscalPeriod period,
            decimal netTag,
            decimal expense,
            decimal other,
            decimal? gross = null
        )
        {
            if (!documents.TryGetValue(date, out var document))
                documents.Add(date, document = Guid.NewGuid());
            var accession = date.Replace("-", "");
            facts.AddRange(
                Column(
                    IssuerA,
                    accession,
                    form,
                    date,
                    start,
                    end,
                    2011,
                    period,
                    document,
                    (NetInterestTag, netTag),
                    (InterestExpenseTag, expense)
                )
            );
            if (gross is { } amount)
                facts.AddRange(
                    Column(
                        IssuerA,
                        accession,
                        form,
                        date,
                        start,
                        end,
                        2011,
                        period,
                        document,
                        (GrossInterestTag, amount)
                    )
                );
            facts.Add(
                (
                    OtherIncomeTag,
                    Fact(
                        IssuerA,
                        OtherIncomeTag,
                        accession,
                        form,
                        date,
                        start,
                        end,
                        2011,
                        period,
                        other,
                        documentId: document,
                        conceptIdOverride: NoninterestId
                    )
                )
            );
        }

        foreach (var row in AnnualBankInterestRows.Rows)
            Add(
                row.Filed,
                row.Form,
                row.Start,
                row.End,
                row.Period,
                row.NetTag,
                row.Expense,
                row.Other,
                row.Gross
            );
        return facts;
    }

    [Fact]
    public void Read_AnnualNotesWithAnOlderNetOnlyConflict_WithholdsFourthQuarter()
    {
        var evidence = AnnualPartitionFacts();
        var annual = NiiFacts(evidence).Single(f => f.FiledDate == new DateOnly(2012, 2, 29));
        evidence.AddRange(
            Column(
                IssuerA,
                annual.AccessionNumber,
                annual.Form,
                "2012-02-29",
                "2011-10-01",
                "2011-12-31",
                2011,
                SecFiscalPeriod.Q4,
                annual.DocumentId,
                (NetInterestTag, 34_100)
            )
        );

        var reading = NormalizedNetInterestIncome.Read(NiiFacts(evidence), evidence);
        reading.Facts.Should().NotContain(f => f.FiscalPeriod == SecFiscalPeriod.Q4);
        reading
            .WithheldPeriods.Should()
            .Contain(p =>
                p.Start == new DateOnly(2011, 10, 1) && p.End == new DateOnly(2011, 12, 31)
            );
    }

    [Theory]
    [InlineData(InterestExpenseTag, 6_193, "2011-10-01", "2011-12-31", false)]
    [InlineData(GrossInterestTag, 40_260, "2011-10-01", "2011-12-31", false)]
    [InlineData(InterestExpenseTag, 6_193, "2011-10-02", "2011-12-31", false)]
    [InlineData(InterestExpenseTag, 6_192, "2011-10-01", "2011-12-31", true)]
    [InlineData(GrossInterestTag, 40_259, "2011-10-01", "2011-12-31", true)]
    [InlineData(GrossInterestTag, 42_000, "2012-01-01", "2012-03-31", true)]
    public void Read_AnnualNotesChecksOnlyStatedAmountsForTheQuarter(
        string tag,
        int thousands,
        string start,
        string end,
        bool expected
    )
    {
        var evidence = AnnualPartitionFacts();
        evidence.AddRange(
            Column(
                IssuerA,
                "20120420",
                DocumentType.EightK,
                "2012-04-20",
                start,
                end,
                2012,
                SecFiscalPeriod.FullYear,
                Guid.NewGuid(),
                (tag, thousands)
            )
        );
        evidence.AddRange(
            Column(
                IssuerA,
                "20120510",
                DocumentType.TenQ,
                "2012-05-10",
                "2012-01-01",
                "2012-03-31",
                2012,
                SecFiscalPeriod.Q1,
                Guid.NewGuid(),
                (NetInterestTag, 33_321)
            )
        );

        var reading = NormalizedNetInterestIncome.Read(NiiFacts(evidence), evidence);
        reading.Facts.Any(f => f.Value == 34_067_000m).Should().Be(expected);
        reading
            .WithheldPeriods.Any(p =>
                p.Start == new DateOnly(2011, 10, 1) && p.End == new DateOnly(2011, 12, 31)
            )
            .Should()
            .Be(!expected);
        reading.Facts.Should().Contain(f => f.Value == 33_321_000m);
    }

    [Fact]
    public void Read_AnnualNotesTagFourQuartersGross_PrefersReportedNetsAndCalculatesFourthQuarter()
    {
        var evidence = AnnualPartitionFacts();
        var raw = NiiFacts(evidence);
        var reading = NormalizedNetInterestIncome.Read(
            raw,
            BankSumProof.Of(evidence),
            new HashSet<Guid> { NiiId }
        );
        reading
            .Facts.Where(f => f.FiledDate == AnnualNoteDate)
            .Select(f => f.Value)
            .Should()
            .BeEquivalentTo([137_346_000m, 34_067_000m]);
        var q4 = reading.Facts.Single(f => f.FiscalPeriod == SecFiscalPeriod.Q4);
        q4.DocumentId.Should().BeNull();
        q4.Form.Should().BeNull();
        q4.AccessionNumber.Should().BeNull();
        q4.WorkedOutFrom.Select(f => f.DocumentId).Distinct().Count().Should().BeGreaterThan(1);
        reading.IncludesDerived(q4).Should().BeTrue();
        var q4Noninterest = evidence
            .Single(r => r.Tag == OtherIncomeTag && r.Fact.FiscalPeriod == SecFiscalPeriod.Q4)
            .Fact;
        BankTopLine.PickForPeriod(null, q4, q4Noninterest).Should().BeNull();
        reading
            .Facts.Should()
            .Contain(f => f.Value == 34_872_000m && f.FiledDate == new DateOnly(2012, 5, 10));
        reading
            .Facts.Should()
            .Contain(f => f.Value == 34_538_000m && f.FiledDate == new DateOnly(2011, 8, 5));
        reading
            .Facts.Should()
            .Contain(f => f.Value == 33_869_000m && f.FiledDate == new DateOnly(2011, 11, 4));
        raw.Single(f => f.FiscalPeriod == SecFiscalPeriod.Q4).Value.Should().Be(40_259_000m);
    }

    [Fact]
    public void Of_AnnualNotesShiftNoninterest_VetoesGrossPairs()
    {
        var evidence = AnnualPartitionFacts();
        var proof = BankSumProof.Of(evidence);
        var q4 = NiiFacts(evidence).Single(f => f.FiscalPeriod == SecFiscalPeriod.Q4);
        proof.HoldsGrossInterest(q4).Should().BeTrue();
        proof.Refuses(q4).Should().BeTrue();
        proof.Sums.Should().NotContain(f => f.FiledDate == AnnualNoteDate);

        var (folded, _) = BankTopLine.Fold(
            [],
            NiiFacts(evidence),
            evidence.Where(r => r.Tag == OtherIncomeTag).Select(r => r.Fact).ToList(),
            new Dictionary<Guid, int>(),
            [],
            RevenueTotals.None,
            null,
            proof,
            out _
        );
        folded
            .Where(f => f.FiledDate == AnnualNoteDate)
            .Select(f => f.Value)
            .Should()
            .Equal(181_403_000m);
        folded
            .Should()
            .Contain(f => f.Value == 45_898_000m && f.FiledDate == new DateOnly(2012, 5, 10));
    }

    [Theory]
    [InlineData(11_026, true)]
    [InlineData(11_013, false)]
    public void Of_AnnualNotePreservesOnlyCompatibleIndependentlyProvenRevenue(
        int noteNoninterest,
        bool proven
    )
    {
        var evidence = AnnualPartitionFacts();
        var direct = NiiFacts(evidence)
            .Single(f => f.Form == DocumentType.TenQ && f.FiscalPeriod == SecFiscalPeriod.Q1);
        evidence
            .Single(row =>
                row.Tag == OtherIncomeTag
                && row.Fact.FiledDate == AnnualNoteDate
                && row.Fact.FiscalPeriod == SecFiscalPeriod.Q1
            )
            .Fact.Value = noteNoninterest * 1_000m;
        var extra = new (string Tag, decimal Amount)[]
        {
            (AfterProvisionTag, 24_232),
            (ProvisionLoanTag, 10_640),
            ("NoninterestExpense", 25_000),
            ("ResultsOfOperationsIncomeBeforeIncomeTaxes", 10_258),
        };
        foreach (var (tag, amount) in extra)
            evidence.Add(
                (
                    tag,
                    Fact(
                        IssuerA,
                        tag,
                        direct.AccessionNumber,
                        direct.Form,
                        "2012-05-10",
                        "2011-01-01",
                        "2011-03-31",
                        2011,
                        SecFiscalPeriod.Q1,
                        amount,
                        documentId: direct.DocumentId,
                        conceptIdOverride: Guid.NewGuid()
                    )
                )
            );

        var proof = BankSumProof.Of(evidence);
        if (proven)
        {
            var sum = proof.For(direct);
            sum.Value.Should().Be(45_898_000m);
            sum.FiledDate.Should().Be(direct.FiledDate);
            sum.DocumentId.Should().Be(direct.DocumentId);
        }
        else
        {
            proof.For(direct).Should().BeNull();
            proof.Refuses(direct).Should().BeTrue();
        }
    }

    [Theory]
    [InlineData("missing nine months")]
    [InlineData("contradictory nine months")]
    [InlineData("missing quarterly gross")]
    [InlineData("contradictory quarterly net")]
    [InlineData("quarterly gross filed after the note")]
    public void Read_AnnualNotesWithoutIndependentClosure_WithholdsFourthQuarter(string gap)
    {
        var evidence = AnnualPartitionFacts();
        bool NineMonths(FinancialFact f) =>
            f.PeriodStart == new DateOnly(2011, 1, 1) && f.PeriodEnd == new DateOnly(2011, 9, 30);
        bool DirectQ1(FinancialFact f) =>
            f.Form == DocumentType.TenQ && f.FiscalPeriod == SecFiscalPeriod.Q1;
        switch (gap)
        {
            case "missing nine months":
                evidence.RemoveAll(row => NineMonths(row.Fact));
                break;
            case "contradictory nine months":
                NiiFacts(evidence).Single(NineMonths).Value += 1m;
                break;
            case "missing quarterly gross":
                evidence.RemoveAll(row => DirectQ1(row.Fact) && row.Tag == GrossInterestTag);
                break;
            case "contradictory quarterly net":
                NiiFacts(evidence).Single(DirectQ1).Value += 1m;
                break;
            default:
                foreach (var (_, fact) in evidence.Where(row => DirectQ1(row.Fact)))
                    fact.FiledDate = AnnualNoteDate.AddDays(1);
                break;
        }

        var raw = NiiFacts(evidence);
        var q4 = raw.Single(f => f.FiscalPeriod == SecFiscalPeriod.Q4);
        var reading = NormalizedNetInterestIncome.Read(raw, evidence);
        reading
            .Facts.Should()
            .NotContain(f => f.PeriodStart == q4.PeriodStart && f.PeriodEnd == q4.PeriodEnd);
        reading
            .WithheldPeriods.Should()
            .Contain(p => p.Start == q4.PeriodStart && p.End == q4.PeriodEnd);
        reading
            .FilterDerived([
                new FinancialFact
                {
                    EquityIssuerId = q4.EquityIssuerId,
                    FinancialConceptId = q4.FinancialConceptId,
                    Unit = q4.Unit,
                    PeriodStart = q4.PeriodStart,
                    PeriodEnd = q4.PeriodEnd,
                    WorkedOutFrom = raw,
                },
            ])
            .Should()
            .BeEmpty();
    }

    [Theory]
    [InlineData("noncontiguous")]
    [InlineData("ambiguous")]
    [InlineData("different document")]
    [InlineData("different accession")]
    [InlineData("rounded")]
    [InlineData("contradictory gross")]
    [InlineData("independently proven net tag")]
    public void Read_InexactOrAmbiguousAnnualBlock_KeepsReportedFacts(string change)
    {
        var evidence = AnnualPartitionFacts();
        var noteQ4 = evidence
            .Where(row =>
                row.Fact.FiledDate == AnnualNoteDate && row.Fact.FiscalPeriod == SecFiscalPeriod.Q4
            )
            .ToList();
        var (_, q4) = noteQ4.Single(row => row.Tag == NetInterestTag);
        switch (change)
        {
            case "noncontiguous":
                foreach (var (_, fact) in noteQ4)
                    fact.PeriodStart = fact.PeriodStart.AddDays(1);
                break;
            case "ambiguous":
                evidence.AddRange(
                    Column(
                        IssuerA,
                        q4.AccessionNumber,
                        DocumentType.TenK,
                        AnnualBankInterestRows.NoteDate,
                        "2011-07-01",
                        "2011-10-01",
                        2011,
                        SecFiscalPeriod.FullYear,
                        q4.DocumentId,
                        (NetInterestTag, 40_845),
                        (InterestExpenseTag, 6_976)
                    )
                );
                evidence.AddRange(
                    Column(
                        IssuerA,
                        q4.AccessionNumber,
                        DocumentType.TenK,
                        AnnualBankInterestRows.NoteDate,
                        "2011-10-02",
                        "2011-12-31",
                        2011,
                        SecFiscalPeriod.FullYear,
                        q4.DocumentId,
                        (NetInterestTag, 40_259),
                        (InterestExpenseTag, 6_192)
                    )
                );
                break;
            case "different document":
                noteQ4.Single(row => row.Tag == InterestExpenseTag).Fact.DocumentId =
                    Guid.NewGuid();
                break;
            case "different accession":
                foreach (var (_, fact) in noteQ4)
                    fact.AccessionNumber = "20130225AMENDMENT";
                break;
            case "rounded":
                q4.Value += 1m;
                break;
            case "contradictory gross":
                evidence.AddRange(
                    Column(
                        IssuerA,
                        q4.AccessionNumber,
                        DocumentType.TenK,
                        AnnualBankInterestRows.NoteDate,
                        "2011-10-01",
                        "2011-12-31",
                        2011,
                        SecFiscalPeriod.Q4,
                        q4.DocumentId,
                        (GrossInterestTag, 41_259)
                    )
                );
                break;
            default:
                evidence.AddRange(
                    Column(
                        IssuerA,
                        q4.AccessionNumber,
                        DocumentType.TenK,
                        AnnualBankInterestRows.NoteDate,
                        "2011-10-01",
                        "2011-12-31",
                        2011,
                        SecFiscalPeriod.Q4,
                        q4.DocumentId,
                        (AfterProvisionTag, 35_259),
                        (ProvisionLoanTag, 5_000)
                    )
                );
                break;
        }
        NormalizedNetInterestIncome.Read(NiiFacts(evidence), evidence).Facts.Should().Contain(q4);
        BankSumProof.Of(evidence).HoldsGrossInterest(q4).Should().BeFalse();
    }

    [Fact]
    public void Read_AnnualNotesWithFullYearStampsAndFormFilter_UsesActualSpansAndEligibleForms()
    {
        var evidence = AnnualPartitionFacts();
        foreach (var (_, fact) in evidence.Where(r => r.Fact.FiledDate == AnnualNoteDate))
            (fact.FiscalYear, fact.FiscalPeriod) = (2012, SecFiscalPeriod.FullYear);

        var raw = NiiFacts(evidence);
        var quarter = raw.Single(f => f.FiledDate == AnnualNoteDate && f.Value == 40_259_000m);
        var reading = NormalizedNetInterestIncome.Read([quarter], evidence);
        reading
            .Facts.Should()
            .ContainSingle()
            .Which.Should()
            .Match<FinancialFact>(f =>
                f.FiscalYear == 2011 && f.FiscalPeriod == SecFiscalPeriod.Q4
            );
        BankSumProof
            .Of(evidence)
            .Refused.Should()
            .Contain(f =>
                f.FiscalYear == 2011
                && f.FiscalPeriod == SecFiscalPeriod.Q4
                && f.PeriodStart == quarter.PeriodStart
                && f.PeriodEnd == quarter.PeriodEnd
            );
        var annualOnly = NormalizedNetInterestIncome.Read(
            raw,
            evidence,
            formFilter: DocumentType.TenK
        );
        FlowFactRows
            .Pick(
                annualOnly.Facts,
                new Dictionary<Guid, int> { [NiiId] = 0 },
                false,
                DocumentType.TenK,
                yearsFromReports: false
            )
            .Should()
            .ContainSingle()
            .Which.Value.Should()
            .Be(137_346_000m);
    }
}
