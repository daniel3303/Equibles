using System.Text;
using System.Text.Json;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// The revenue totals a filer's own statements prove (RevenueTotalProof), on real Postgres so the
/// loader's queries are what runs. Figures are Lands' End's for fiscal 2024, in thousands: its Revenues
/// tag holds one part of the net revenue its statements show.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class RevenueTotalFactsTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private const string FirstAnnual = "0000950170-25-046044";
    private const string SecondAnnual = "0001193125-26-126210";
    private static readonly DateOnly Start = new(2024, 2, 3);
    private static readonly DateOnly YearEnd = new(2025, 1, 31);

    [Fact]
    public async Task Load_EveryPeriodOfTheYearIsProven_ProvesEachFiling()
    {
        var issuer = await Seed();

        var totals = await Load(new FinancialFactRepository(DbContext), issuer);

        totals.Claims.Should().HaveCount(7);
        totals
            .Claims.Where(claim => claim.Filing.End == YearEnd)
            .Select(claim => (claim.Filing.AccessionNumber, claim.Total))
            .Should()
            .BeEquivalentTo([(FirstAnnual, 1_362_935_000m), (SecondAnnual, 1_362_935_000m)]);
    }

    // The annual report's costs leave out the cost of sales, so without its statement nothing settles
    // the year, and the quarters inside it keep the tag the year keeps.
    [Fact]
    public async Task Load_TheAnnualStatementIsNotStored_LeavesTheWholeYear()
    {
        var issuer = await Seed(withStatements: false);

        var totals = await Load(new FinancialFactRepository(DbContext), issuer);

        totals.Claims.Should().BeEmpty();
    }

    [Fact]
    public async Task Load_KnownOnADay_ReadsOnlyTheFilingsKnownThen()
    {
        var issuer = await Seed();
        var repository = new FinancialFactRepository(DbContext).KnownOn(new DateOnly(2025, 4, 1));

        var totals = await Load(repository, issuer);

        totals
            .Claims.Should()
            .ContainSingle()
            .Which.Filing.AccessionNumber.Should()
            .Be(FirstAnnual);
    }

    [Fact]
    public async Task GetFinancialFact_ProvenYear_ShowsTheTotalAndItsFourthQuarter()
    {
        await Seed();

        var latest = await Sut().GetFinancialFact("LE", "revenue");
        var original = await Sut().GetFinancialFact("LE", "revenue", asOriginallyReported: true);
        var compared = await Sut().CompareFinancialFact("LE", "revenue", 2024);

        latest.Should().Contain("1,362,935").And.NotContain("1,154,442");
        // The year less the nine months, both on the total.
        latest.Should().Contain("441,663");
        original.Should().Contain("1,362,935").And.NotContain("1,154,442");
        compared.Should().Contain("1,362,935").And.NotContain("1,154,442");
    }

    [Fact]
    public async Task GetFinancialStatement_ProvenYear_ShowsTheTotal()
    {
        await Seed();
        var sut = new FinancialStatementTools(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialStatementTools>()
        );

        var year = await sut.GetFinancialStatement("LE", year: 2024, period: "FY");
        var fourth = await sut.GetFinancialStatement("LE", year: 2024, period: "Q4");

        year.Should().Contain("1,362,935").And.NotContain("1,154,442");
        fourth.Should().Contain("441,663").And.NotContain("381,853");
    }

    // The year keeps today's tag whole, its fourth quarter included.
    [Fact]
    public async Task GetFinancialFact_HeldYear_KeepsTheYearAndItsFourthQuarter()
    {
        await Seed(withStatements: false);

        var latest = await Sut().GetFinancialFact("LE", "revenue");

        latest.Should().Contain("1,154,442").And.Contain("381,853");
    }

    private Task<RevenueTotals> Load(FinancialFactRepository repository, EquityIssuer issuer) =>
        RevenueTotalFacts.Load(repository, new FinancialConceptRepository(DbContext), [issuer.Id]);

    private FinancialFactsTools Sut() =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>(),
            new DocumentRepository(DbContext)
        );

    private async Task<EquityIssuer> Seed(bool withStatements = true)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "LE",
            Name: "Lands' End, Inc."
        );
        DbContext.Add(issuer);
        var concepts = new[]
        {
            "Revenues",
            "RevenueFromContractWithCustomerExcludingAssessedTax",
            "GrossProfit",
            "CostOfGoodsAndServicesSold",
            "CostsAndExpenses",
            "OperatingIncomeLoss",
        }
            .Select(tag => new FinancialConcept
            {
                Taxonomy = FactTaxonomy.UsGaap,
                Tag = tag,
                Label = tag,
            })
            .ToList();
        DbContext.AddRange(concepts);

        DateOnly may = new(2024, 5, 3);
        DateOnly august = new(2024, 8, 2);
        DateOnly november = new(2024, 11, 1);
        // Each quarterly report states the total alone; a year later the comparative adds the part.
        var first = ("0000950170-24-069354", new DateOnly(2024, 6, 5), SecFiscalPeriod.Q1);
        var second = ("0000950170-24-104054", new DateOnly(2024, 9, 5), SecFiscalPeriod.Q2);
        var third = ("0000950170-24-133682", new DateOnly(2024, 12, 5), SecFiscalPeriod.Q3);
        var firstComparative = (
            "0000950170-25-082338",
            new DateOnly(2025, 6, 5),
            SecFiscalPeriod.Q1
        );
        var secondComparative = (
            "0000950170-25-113837",
            new DateOnly(2025, 9, 9),
            SecFiscalPeriod.Q2
        );
        var thirdComparative = (
            "0001193125-25-312757",
            new DateOnly(2025, 12, 9),
            SecFiscalPeriod.Q3
        );
        Period(first, Start, may, null, 285_471);
        Period(second, Start, august, null, 602_644);
        Period(second, new(2024, 5, 4), august, null, 317_173);
        Period(third, Start, november, null, 921_272);
        Period(third, new(2024, 8, 3), november, null, 318_628);
        Period(firstComparative, Start, may, 228_727, 285_471, 138_980, 146_491, null, 2_233);
        Period(secondComparative, Start, august, 499_089, 602_644, 290_865, 311_779, null, 4_719);
        Period(
            secondComparative,
            new(2024, 5, 4),
            august,
            270_361,
            317_173,
            151_885,
            165_288,
            null,
            2_486
        );
        Period(thirdComparative, Start, november, 772_589, 921_272, 452_010, 469_262, null, 14_006);
        Period(
            thirdComparative,
            new(2024, 8, 3),
            november,
            273_501,
            318_628,
            161_145,
            157_483,
            null,
            9_287
        );
        foreach (
            var (accession, filed) in new[]
            {
                (FirstAnnual, new DateOnly(2025, 3, 27)),
                (SecondAnnual, new DateOnly(2026, 3, 26)),
            }
        )
        {
            Period(
                (accession, filed, SecFiscalPeriod.FullYear),
                Start,
                YearEnd,
                1_154_442,
                1_362_935,
                653_345,
                709_590,
                602_388,
                50_957
            );
            if (withStatements)
                AddStatement(issuer, accession, filed);
        }
        await DbContext.SaveChangesAsync();
        return issuer;

        // In the order of the concepts above, a figure the filing does not state left out.
        void Period(
            (string Accession, DateOnly Filed, SecFiscalPeriod Period) filing,
            DateOnly start,
            DateOnly end,
            params decimal?[] thousands
        ) =>
            DbContext.AddRange(
                thousands
                    .Zip(concepts)
                    .Where(figure => figure.First != null)
                    .Select(figure => new FinancialFact
                    {
                        EquityIssuerId = issuer.Id,
                        FinancialConcept = figure.Second,
                        Unit = "USD",
                        PeriodType = FactPeriodType.Duration,
                        PeriodStart = start,
                        PeriodEnd = end,
                        Value = figure.First.Value * 1_000,
                        FiscalYear = 2024,
                        FiscalPeriod = filing.Period,
                        Form =
                            filing.Period == SecFiscalPeriod.FullYear
                                ? DocumentType.TenK
                                : DocumentType.TenQ,
                        FiledDate = filing.Filed,
                        AccessionNumber = filing.Accession,
                        DimensionsKey = "",
                    })
            );
    }

    // The annual report's only revenue line, "Net revenue".
    private void AddStatement(EquityIssuer issuer, string accession, DateOnly filed)
    {
        var content = new FileContent { Bytes = Encoding.UTF8.GetBytes("10-K") };
        DbContext.Add(
            new ReportedFinancialStatement
            {
                EquityIssuerId = issuer.Id,
                Document = new Document
                {
                    Issuer = issuer,
                    Content = new File
                    {
                        Name = accession,
                        Extension = "txt",
                        ContentType = "text/plain",
                        Size = content.Bytes.Length,
                        FileContent = content,
                    },
                    DocumentType = DocumentType.TenK,
                    AccessionNumber = accession,
                    ReportingDate = filed,
                    ReportingForDate = YearEnd,
                    LineCount = 1,
                },
                AccessionNumber = accession,
                Kind = ReportedStatementKind.Income,
                RoleUri = "http://www.landsend.com/role/income",
                FiscalYear = 2024,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                PrimaryPeriodEnd = YearEnd,
                Form = DocumentType.TenK,
                FiledDate = filed,
                Scale = 1_000,
                Payload = JsonSerializer.Serialize(
                    new ReportedStatementPayload
                    {
                        Columns =
                        [
                            new()
                            {
                                Label = "Jan. 31, 2025",
                                PeriodEnd = YearEnd,
                                Duration = "12 Months Ended",
                                Currency = "USD",
                                Scale = 1_000,
                            },
                        ],
                        Rows =
                        [
                            new()
                            {
                                Label = "Net revenue",
                                Taxonomy = "us-gaap",
                                Concept = "RevenueFromContractWithCustomerExcludingAssessedTax",
                                Values = [1_362_935],
                            },
                        ],
                    }
                ),
            }
        );
    }
}
