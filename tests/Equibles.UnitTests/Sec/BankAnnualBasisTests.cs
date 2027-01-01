using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

public sealed class BankAnnualBasisTests
{
    private static readonly Guid Issuer = Guid.NewGuid();
    private static readonly Guid Filing = Guid.NewGuid();

    [Theory]
    [InlineData("issuer")]
    [InlineData("span")]
    [InlineData("currency")]
    [InlineData("accession")]
    [InlineData("date")]
    [InlineData("document")]
    [InlineData("segment")]
    [InlineData("reporting basis")]
    [InlineData("conflicting expense")]
    public void Read_ProofRequiresTheSelectedFilingsExactConsolidatedColumn(string difference)
    {
        var interest = Fact(51_247_000m);
        var noninterest = Fact(24_753_000m);
        var expense = Fact(5_200_000m);
        var gross = Fact(81_200_000m);
        BankTopLine
            .ReadAnnualBasis([interest], [noninterest], [expense])(gross)
            .Should()
            .Be(BankRevenueBasis.BeforeInterest);

        List<FinancialFact> expenses = [expense];
        switch (difference)
        {
            case "issuer":
                expense.EquityIssuerId = Guid.NewGuid();
                break;
            case "span":
                expense.PeriodStart = expense.PeriodStart.AddDays(1);
                break;
            case "currency":
                expense.Unit = "CAD";
                break;
            case "accession":
                expense.AccessionNumber = "0000000001-25-000002";
                break;
            case "date":
                expense.FiledDate = expense.FiledDate.AddDays(1);
                break;
            case "document":
                expense.DocumentId = Guid.NewGuid();
                break;
            case "segment":
                expense.DimensionsKey = "Segment";
                break;
            case "reporting basis":
                expense.Source = FinancialFactSource.ReportedStatement;
                break;
            case "conflicting expense":
                expenses.Add(Fact(5_200_001m));
                break;
        }

        BankTopLine.ReadAnnualBasis([interest], [noninterest], expenses)(gross).Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Read_OnlyAnAnnualExpenseMayKeepTheComparativeFilingsYearLabel(bool sameDocument)
    {
        var expense = Fact(5_200_000m);
        expense.FiscalYear++;
        if (!sameDocument)
            expense.DocumentId = Guid.NewGuid();
        var gross = Fact(81_200_000m);
        var interest = Fact(51_247_000m);
        var other = Fact(24_753_000m);
        var basis = BankTopLine.ReadAnnualBasis([interest], [other], [expense]);

        basis(gross).Should().Be(sameDocument ? BankRevenueBasis.BeforeInterest : null);
        BankTopLine
            .IsReportedBeforeInterest(gross, [interest], [other], [expense])
            .Should()
            .Be(sameDocument);
        expense.FiscalPeriod = SecFiscalPeriod.Q4;
        basis(gross).Should().BeNull();
        BankTopLine
            .IsReportedBeforeInterest(gross, [interest], [other], [expense])
            .Should()
            .BeFalse();
    }

    [Fact]
    public void Read_OnlyTheSelectedNetSumCanUseAnAnnualEarningsRelease()
    {
        var interest = Fact(51_247_000m, form: DocumentType.EightK);
        var noninterest = Fact(24_753_000m, form: DocumentType.EightK);
        var expense = Fact(5_200_000m, form: DocumentType.EightK);
        var basis = BankTopLine.ReadAnnualBasis([interest], [noninterest], [expense]);

        basis(BankTopLine.PickForPeriod(null, interest, noninterest))
            .Should()
            .Be(BankRevenueBasis.Net);
        basis(Fact(76_000_000m, form: DocumentType.EightK)).Should().BeNull();
        basis(Fact(81_200_000m, form: DocumentType.EightK)).Should().BeNull();
    }

    [Theory]
    [InlineData("unfiled")]
    [InlineData("dimension")]
    [InlineData("currency")]
    [InlineData("fiscal period")]
    [InlineData("span")]
    [InlineData("filed date")]
    [InlineData("derived")]
    public void Read_AnEarningsReleaseSumStillRequiresAValidFiledAnnualRow(string difference)
    {
        var sum = Fact(
            76_000_000m,
            form: DocumentType.EightK,
            workedOutFrom: difference == "derived" ? [Fact(76_000_000m)] : null
        );
        sum.FinancialConceptId = BankTopLine.ConceptId;
        switch (difference)
        {
            case "unfiled":
                sum.AccessionNumber = null;
                break;
            case "dimension":
                sum.DimensionsKey = "Segment";
                break;
            case "currency":
                sum.Unit = "shares";
                break;
            case "fiscal period":
                sum.FiscalPeriod = SecFiscalPeriod.Q4;
                break;
            case "span":
                sum.PeriodStart = new(2025, 10, 1);
                break;
            case "filed date":
                sum.FiledDate = sum.PeriodEnd.AddDays(-1);
                break;
        }

        BankTopLine.ReadAnnualBasis([], [], [])(sum).Should().BeNull();
    }

    [Fact]
    public void Read_OneAnnualComparisonDoesNotUseYearsBetweenItsEndpoints()
    {
        var firstGross = Fact(81_200_000m, 2022);
        var net = Fact(76_000_000m, 2024);
        var latestGross = Fact(81_200_000m);
        var basis = BankTopLine.ReadAnnualBasis(
            [Fact(51_247_000m, 2022), Fact(51_247_000m, 2024), Fact(51_247_000m)],
            [Fact(24_753_000m, 2022), Fact(24_753_000m, 2024), Fact(24_753_000m)],
            [Fact(5_200_000m, 2022), Fact(5_200_000m, 2024), Fact(5_200_000m)]
        );
        var unclassified = Fact(96_000_000m, 2020);
        var refusals = new ChangeRefusals(
            [firstGross, net, latestGross, unclassified],
            ComparableRevenueTotals.None,
            []
        )
        {
            AnnualRevenueBasis = basis,
        };
        refusals.Against(latestGross, 1).Should().Be(ChangeRefusal.BankRevenueBasisChanged);
        refusals.Against(latestGross, 3).Should().BeNull();
        refusals.Against(latestGross, 5).Should().BeNull();
        basis(unclassified).Should().BeNull();
    }

    private static FinancialFact Fact(
        decimal value,
        int year = 2025,
        DocumentType form = null,
        IReadOnlyList<FinancialFact> workedOutFrom = null
    ) =>
        new()
        {
            EquityIssuerId = Issuer,
            DocumentId = Filing,
            AccessionNumber = "0000000001-26-000001",
            Form = form ?? DocumentType.TenK,
            FiledDate = new(2026, 3, 5),
            FiscalYear = year,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            PeriodType = FactPeriodType.Duration,
            PeriodStart = new(year, 1, 1),
            PeriodEnd = new(year, 12, 31),
            Value = value,
            Unit = "USD",
            Source = FinancialFactSource.CompanyFacts,
            WorkedOutFrom = workedOutFrom,
        };
}
