using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.TestSupport;

namespace Equibles.UnitTests.Sec;

public class BankSignedRevenueTests
{
    private const string Accession = "0000000001-25-000001";
    private const string Lines =
        "GROSS=120040 IE=68805 NII=51235 NONII=-71022 PROV3=6440 COST=45630 PRETAX2=-71857 TAX=-22612 NI=-49245";
    private static readonly DateOnly Filed = new(2025, 3, 11);
    private static readonly Guid Issuer = Guid.NewGuid();
    private static readonly Guid Document = Guid.NewGuid();
    private static readonly PublishedIncomeStatement.SourceFiling Receipt = new(
        Document,
        Issuer,
        Accession,
        DocumentType.TenK,
        Filed,
        new(2024, 12, 31)
    );

    [Theory]
    [InlineData("Q4", "2024-10-01")]
    [InlineData("FY", "2024-01-01")]
    public void Read_ExactSignedWitnessesKeepTheAmountAndFiling(string period, string start)
    {
        var facts = Column(Lines + " NII=51235 AFTER=44795", period, start);
        BankSumProof.CandidateNegativeRevenueDocuments(facts).Should().Equal(Document);
        var proof = BankSumProof.Of(facts, [], [Receipt]);
        var total = proof.ReadVerifiedNegativeRevenue().Should().ContainSingle().Which;
        total.Value.Should().Be(-19_787_000m);
        total.PeriodStart.Should().Be(DateOnly.Parse(start));
        total.PeriodEnd.Should().Be(new DateOnly(2024, 12, 31));
        total.AccessionNumber.Should().Be(Accession);
        total.FiledDate.Should().Be(Filed);
        total.Form.Should().Be(DocumentType.TenK);
        total.DocumentId.Should().Be(Document);
        BankSumProof.IsVerifiedNegativeRevenue(total).Should().BeTrue();
        proof
            .ReadVerifiedNegativeRevenue(asOriginallyReported: true)
            .Should()
            .ContainSingle()
            .Which.Value.Should()
            .Be(total.Value);
        proof.ReadVerifiedNegativeRevenue(formFilter: DocumentType.TenQ).Should().BeEmpty();
    }

    [Fact]
    public void Read_QuarterLengthFiscalYearLabel_DoesNotBecomeASignedFourthQuarter()
    {
        var facts = Column(Lines, "FY", "2024-10-01");
        var proof = BankSumProof.Of(facts, [], [Receipt]);

        proof.ReadVerifiedNegativeRevenue().Should().BeEmpty();
        proof.ReadVerifiedNegativeRevenue(asOriginallyReported: true).Should().BeEmpty();
    }

    [Theory]
    [InlineData(" TAX=-22612", "")]
    [InlineData(" TAX=-22612", " TAX=22612")]
    [InlineData(" NII=51235", " NII=-51235")]
    [InlineData(" NI=-49245", " NI=-49245 NI=-49246")]
    [InlineData(" NI=-49245", " NI=-49245 AFTER=44794")]
    [InlineData(" PROV3=6440", "")]
    public void Read_MissingOrConflictingSignedWitnessesLeaveThePeriodEmpty(
        string old,
        string replacement
    )
    {
        var facts = Column(Lines.Replace(old, replacement, StringComparison.Ordinal));
        BankSumProof.Of(facts, [], [Receipt]).ReadVerifiedNegativeRevenue().Should().BeEmpty();
    }

    [Theory]
    [InlineData("document")]
    [InlineData("currency")]
    [InlineData("scope")]
    [InlineData("span")]
    [InlineData("copied")]
    public void Read_AWitnessOutsideTheFiledColumnCannotCompleteIt(string difference)
    {
        var facts = Column(Lines);
        var index = facts.FindIndex(pair => pair.Tag == "IncomeTaxExpenseBenefit");
        var (tag, fact) = facts[index];
        switch (difference)
        {
            case "document":
                fact.DocumentId = Guid.NewGuid();
                break;
            case "currency":
                fact.Unit = "CAD";
                break;
            case "scope":
                fact.DimensionsKey = "Segment";
                break;
            case "span":
                fact.PeriodStart = fact.PeriodStart.AddDays(1);
                break;
            case "copied":
                facts[index] = (tag, fact.RestampedAsComputed(fact.FiscalYear, fact.FiscalPeriod));
                break;
        }
        BankSumProof.Of(facts, [], [Receipt]).ReadVerifiedNegativeRevenue().Should().BeEmpty();
    }

    [Fact]
    public void Read_TheFactsNeedAReceiptForTheSameFilingAndDate()
    {
        var facts = Column(Lines);
        BankSumProof.Of(facts).ReadVerifiedNegativeRevenue().Should().BeEmpty();
        var late = Receipt with { FiledDate = Filed.AddDays(1) };
        BankSumProof.Of(facts, [], [late]).ReadVerifiedNegativeRevenue().Should().BeEmpty();
        var wrongSpan = Receipt with { PeriodEnd = new(2024, 12, 30) };
        BankSumProof.Of(facts, [], [wrongSpan]).ReadVerifiedNegativeRevenue().Should().BeEmpty();
    }

    [Fact]
    public void Read_LaterContraryEvidenceDoesNotBackdateTheRefusal()
    {
        var facts = Column(Lines);
        var later = Column("NI=-49246");
        foreach (var (_, fact) in later)
        {
            fact.AccessionNumber = "0000000001-26-000001";
            fact.FiledDate = Filed.AddYears(1);
        }
        var dated = BankSumProof.Of(facts, [], [Receipt]);
        dated.ReadVerifiedNegativeRevenue().Should().ContainSingle();
        var latest = BankSumProof.Of(facts.Concat(later), [], [Receipt]);
        latest.ReadVerifiedNegativeRevenue().Should().BeEmpty();
        latest.ReadVerifiedNegativeRevenue(asOriginallyReported: true).Should().ContainSingle();
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(0, false)]
    public void Read_OnlyDatedContraryEvidenceCanRefuseTheSameDaysReading(int? days, bool expected)
    {
        var facts = Column(Lines);
        var contrary = Column("NII=51235 NONII=-51235");
        foreach (var (_, fact) in contrary)
        {
            fact.AccessionNumber = "0000000001-25-000002";
            fact.FiledDate = days is { } offset ? Filed.AddDays(offset) : default;
        }

        var proof = BankSumProof.Of(facts.Concat(contrary), [], [Receipt]);
        proof.ReadVerifiedNegativeRevenue().Count.Should().Be(expected ? 1 : 0);
        proof
            .ReadVerifiedNegativeRevenue(asOriginallyReported: true)
            .Count.Should()
            .Be(expected ? 1 : 0);
    }

    [Fact]
    public void Read_TheOriginalAndAmendedLossesKeepTheirOwnDates()
    {
        var original = Column(Lines);
        var amended = Column(
            Lines
                .Replace("NONII=-71022", "NONII=-81022", StringComparison.Ordinal)
                .Replace("PRETAX2=-71857", "PRETAX2=-81857", StringComparison.Ordinal)
                .Replace("NI=-49245", "NI=-59245", StringComparison.Ordinal)
        );
        var amendment = Receipt with
        {
            DocumentId = Guid.NewGuid(),
            AccessionNumber = "0000000001-25-000002",
            FiledDate = Filed.AddDays(10),
            Form = DocumentType.TenKa,
        };
        foreach (var (_, fact) in amended)
        {
            fact.AccessionNumber = amendment.AccessionNumber;
            fact.FiledDate = amendment.FiledDate;
            fact.Form = amendment.Form;
            fact.DocumentId = amendment.DocumentId;
        }

        var proof = BankSumProof.Of(original.Concat(amended), [], [Receipt, amendment]);
        var latest = proof.ReadVerifiedNegativeRevenue().Should().ContainSingle().Which;
        (latest.Value, latest.FiledDate).Should().Be((-29_787_000m, amendment.FiledDate));
        var first = proof
            .ReadVerifiedNegativeRevenue(asOriginallyReported: true)
            .Should()
            .ContainSingle()
            .Which;
        (first.Value, first.FiledDate).Should().Be((-19_787_000m, Filed));
    }

    [Theory]
    [InlineData("Q1", "2024-07-01", "2024-09-30", true)]
    [InlineData("Q1", "2024-07-01", "2024-09-30", false)]
    [InlineData("FY", "2023-07-01", "2024-06-30", true)]
    [InlineData("FY", "2023-07-01", "2024-06-30", false)]
    public void Read_TheFiscalLabelFollowsTheSpanOfANonCalendarComparative(
        string period,
        string start,
        string end,
        bool repeatsCurrentYear
    )
    {
        var comparativeStart = DateOnly.Parse(start);
        var comparativeEnd = DateOnly.Parse(end);
        var current = Column("NII=52000", period);
        var comparative = Column(Lines, period);
        var currentFiscalYear = period == "FY" ? 2025 : 2026;
        var receipt = Receipt with
        {
            PeriodEnd = comparativeEnd.AddYears(1),
            FiledDate = new(2025, 11, 10),
        };
        foreach (var (_, fact) in current)
        {
            fact.PeriodStart = comparativeStart.AddYears(1);
            fact.PeriodEnd = receipt.PeriodEnd;
            fact.FiscalYear = currentFiscalYear;
            fact.FiledDate = receipt.FiledDate;
        }
        foreach (var (_, fact) in comparative)
        {
            fact.PeriodStart = comparativeStart;
            fact.PeriodEnd = comparativeEnd;
            fact.FiscalYear = repeatsCurrentYear ? currentFiscalYear : currentFiscalYear - 1;
            fact.FiledDate = receipt.FiledDate;
        }

        var totals = BankSumProof
            .Of(comparative.Concat(current), [], [receipt])
            .ReadVerifiedNegativeRevenue();
        if (repeatsCurrentYear)
            totals.Should().BeEmpty();
        else
        {
            var total = totals.Should().ContainSingle().Which;
            (total.Value, total.FiscalYear, total.PeriodEnd, total.FiledDate)
                .Should()
                .Be((-19_787_000m, currentFiscalYear - 1, comparativeEnd, receipt.FiledDate));
        }
    }

    [Fact]
    public void Fill_TheLossCanReplaceTheFeeRemainderButKeepsAValidPositiveAmount()
    {
        var facts = Column(Lines);
        var proof = BankSumProof.Of(facts, [], [Receipt]);
        var tag = Guid.NewGuid();
        var exact = proof.ReadVerifiedNegativeRevenue().Single();
        var remainder = new FinancialFact
        {
            EquityIssuerId = Issuer,
            FinancialConceptId = tag,
            FiscalYear = exact.FiscalYear,
            FiscalPeriod = exact.FiscalPeriod,
            PeriodType = exact.PeriodType,
            PeriodStart = exact.PeriodStart,
            PeriodEnd = exact.PeriodEnd,
            Unit = exact.Unit,
            Value = 2_180_000m,
            WorkedOutFrom = [facts[0].Fact],
        };
        var concepts = new Dictionary<Guid, FinancialConceptAliases.ConceptRef>
        {
            [tag] = new(FactTaxonomy.UsGaap, "RevenueFromContractWithCustomerIncludingAssessedTax"),
        };
        var signed = proof
            .FillVerifiedNegativeRevenue([remainder], concepts)
            .Should()
            .ContainSingle()
            .Which;
        (signed.Value, signed.DocumentId).Should().Be((exact.Value, exact.DocumentId));

        var positive = facts[0].Fact.RestampedAsComputed(exact.FiscalYear, exact.FiscalPeriod);
        positive.FinancialConceptId = BankTopLine.ConceptId;
        positive.Value = 49_018_000m;
        proof.FillVerifiedNegativeRevenue([positive], concepts).Should().Equal(positive);

        var alternateBasis = Column("NII=49018", "Q3", "2024-07-01")[0].Fact;
        alternateBasis.PeriodEnd = new(2024, 9, 30);
        alternateBasis.FinancialConceptId = Guid.NewGuid();
        concepts[alternateBasis.FinancialConceptId] = new(FactTaxonomy.UsGaap, "Revenues");
        proof
            .FillVerifiedNegativeRevenue([alternateBasis], concepts)
            .Should()
            .Equal(alternateBasis);
    }

    [Fact]
    public void FourthQuarterProof_AFiledLossIsNotASubtractionInput()
    {
        var year = BankSumProof
            .Of(Column(Lines, "FY", "2024-01-01"), [], [Receipt])
            .ReadVerifiedNegativeRevenue()
            .Single();
        var quarters = new[] { "Q1", "Q2", "Q3" }
            .Select(
                (period, index) =>
                {
                    var quarter = Column("NII=1000", period, $"2024-{1 + 3 * index:00}-01")[0].Fact;
                    quarter.PeriodEnd = quarter.PeriodStart.AddMonths(3).AddDays(-1);
                    quarter.FinancialConceptId = BankTopLine.ConceptId;
                    return quarter;
                }
            )
            .ToList();
        FourthQuarterProof.Witness(year, quarters, [year, .. quarters]).Should().BeNull();
    }

    private static List<(string Tag, FinancialFact Fact)> Column(
        string amounts,
        string period = "Q4",
        string start = "2024-10-01"
    )
    {
        var facts = RecordedBankQuarters.Read(
            $"{Accession} 10-K 2025-03-11 {start} 2024-12-31 2024 {period} {amounts}"
        );
        foreach (var (_, fact) in facts)
        {
            fact.EquityIssuerId = Issuer;
            fact.DocumentId = Document;
        }
        return facts;
    }
}
