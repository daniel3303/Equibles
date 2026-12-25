using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.Data.Models;
using Equibles.Media.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// The release check end to end on Xponential's release for 2023, a year its next report restates: found by
/// the sweep, looked up in the stored release, and applied by the fact and the statement tool alike.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class ReleaseStatedRevenueLaneTests : ParadeDbMcpTestBase
{
    private static readonly DateOnly ReleaseFiled = new(2024, 2, 29);

    private readonly FinancialConcept _revenue = new()
    {
        Id = Guid.NewGuid(),
        Taxonomy = FactTaxonomy.UsGaap,
        Tag = "Revenues",
        Label = "Revenues",
        Balance = ConceptBalance.Credit,
    };

    private readonly FinancialConcept _sales = new()
    {
        Id = Guid.NewGuid(),
        Taxonomy = FactTaxonomy.UsGaap,
        Tag = "SalesRevenueNet",
        Label = "Net sales",
        Balance = ConceptBalance.Credit,
    };

    public ReleaseStatedRevenueLaneTests(ParadeDbFixture fixture)
        : base(fixture) { }

    // The release prints equipment revenue beside the total, so the figure a tag of equipment revenue
    // leaves stands in the release and is still not the company's revenue.
    [Theory]
    [InlineData(318_660, 228_465, "$90,195,000", true)]
    [InlineData(56_454, 40_086, "$16,368,000", false)]
    public async Task LookUp_TheReleaseStatesTheTotal_ShowsOnlyAQuarterOfThatTotal(
        int year,
        int threeQuarters,
        string quarter,
        bool shown
    )
    {
        var stock = await SeedRestatedYear(year, threeQuarters);
        await SeedRelease(stock, YearEndReleases.XponentialRevenue);
        (await Facts(true).GetFinancialFact("XPOF", "revenue")).Should().NotContain(quarter);

        (await LookUp(stock)).Should().Be(1);

        foreach (var showsUnchecked in new[] { false, true })
        {
            var facts = await Facts(true, showsUnchecked).GetFinancialFact("XPOF", "revenue");
            facts.Contains($"{quarter} (derived, as first filed)").Should().Be(shown);
            facts.Contains("| 2023 | Q4 |").Should().Be(shown);
            (await Statement(true, showsUnchecked)).Contains(quarter).Should().Be(shown);
        }
        (await Facts(false).GetFinancialFact("XPOF", "revenue")).Should().NotContain(quarter);
        (await Statement(false)).Should().NotContain(quarter);
    }

    [Fact]
    public async Task LookUp_NoReleaseStatesTheQuarter_ShowsItOnlyWhereUncheckedQuartersAreShown()
    {
        var stock = await SeedRestatedYear(318_660, 228_465);
        await SeedRelease(stock, "The company announced a quarterly dividend.");
        (await Statement(true, showsUnchecked: true)).Should().NotContain("$90,195,000");

        (await LookUp(stock)).Should().Be(1);

        (await Statement(true, showsUnchecked: true)).Should().Contain("$90,195,000");
        (await Statement(true)).Should().NotContain("$90,195,000");
        (await Stated())
            .Should()
            .BeEquivalentTo(
                new
                {
                    Releases = 1,
                    Quarter = (decimal?)null,
                    DocumentId = (Guid?)null,
                }
            );
    }

    // One tag states the year alike throughout, so the tool works the quarter out without the option too. The
    // other tag's year moved in the 2025 report and moved back in the 2026 one.
    [Theory]
    [InlineData(318_660, 228_465, "$90,195,000", true)]
    [InlineData(56_454, 40_086, "$16,368,000", false)]
    public async Task GetFinancialFact_TheQuarterIsShownAtTheSameFigureAnyway_OnlyAContradictingReleaseTakesItAway(
        int year,
        int threeQuarters,
        string quarter,
        bool staysOnceLookedUp
    )
    {
        var stock = await SeedRestatedYear(year, threeQuarters, _sales);
        AddYear(stock, 2023, year, new(2026, 3, 13));
        AddQuarters(stock, threeQuarters, _sales);
        AddYear(stock, 2023, year, new(2024, 3, 4), _sales);
        AddYear(stock, 2023, year, new(2026, 3, 13), _sales);
        await SeedRelease(stock, YearEndReleases.XponentialRevenue);
        (await Facts(false).GetFinancialFact("XPOF", "revenue"))
            .Should()
            .Contain($"{quarter} (derived)");

        (await Facts(true).GetFinancialFact("XPOF", "revenue"))
            .Should()
            .Contain($"{quarter} (derived, as first filed)");

        (await LookUp(stock)).Should().Be(1);
        (await Facts(true).GetFinancialFact("XPOF", "revenue"))
            .Contains(quarter)
            .Should()
            .Be(staysOnceLookedUp);
    }

    // Omnicell's fiscal 2016: its first revenue tag is restated and its second one, which the statement falls
    // back on, still states the year as first filed.
    [Theory]
    [InlineData(318_660, 228_465, "$90,195,000", true)]
    [InlineData(56_454, 40_086, "$16,368,000", false)]
    public async Task GetFinancialStatement_TheQuarterIsShownAtTheSameFigureAnyway_OnlyAContradictingReleaseTakesItAway(
        int year,
        int threeQuarters,
        string quarter,
        bool staysOnceLookedUp
    )
    {
        var stock = await SeedRestatedYear(year, threeQuarters);
        AddQuarters(stock, threeQuarters, _sales);
        AddYear(stock, 2023, year, new(2024, 3, 4), _sales);
        await SeedRelease(stock, YearEndReleases.XponentialRevenue);
        (await Statement(false)).Should().Contain($"{quarter} | USD | Derived quarter |");

        (await Statement(true)).Should().Contain($"{quarter} | USD | Derived quarter (as first");

        (await LookUp(stock)).Should().Be(1);
        (await Statement(true)).Contains(quarter).Should().Be(staysOnceLookedUp);
    }

    [Fact]
    public async Task GetFinancialStatement_AnotherTagShowsAnotherFigure_TheUncheckedQuarterIsBlank()
    {
        var stock = await SeedRestatedYear(318_660, 228_465);
        AddQuarters(stock, 228_565, _sales);
        AddYear(stock, 2023, 318_660, new(2024, 3, 4), _sales);
        await DbContext.SaveChangesAsync();
        (await Statement(false)).Should().Contain("$90,095,000 | USD | Derived quarter |");

        (await Statement(true)).Should().NotContain("| Revenue |");
    }

    [Fact]
    public async Task LookUp_ReadsAYearAgainOnlyWhenAnotherReleaseIsStored()
    {
        var stock = await SeedRestatedYear(318_660, 228_465);
        (await LookUp(stock)).Should().Be(1);
        (await LookUp(stock)).Should().Be(0);

        var release = await SeedRelease(stock, YearEndReleases.XponentialRevenue);
        (await LookUp(stock)).Should().Be(1);

        (await Stated())
            .Should()
            .BeEquivalentTo(
                new
                {
                    PeriodEnd = new DateOnly(2023, 12, 31),
                    Releases = 1,
                    Quarter = 90_195m,
                    Year = 318_660m,
                    QuarterRounding = 0.5m,
                    DocumentId = release.Id,
                }
            );

        // A second release at another figure: neither is believed.
        await SeedRelease(
            stock,
            YearEndReleases.XponentialRevenue.Replace("90,195", "90,295"),
            ReleaseFiled.AddDays(7)
        );
        (await LookUp(stock)).Should().Be(1);
        (await Stated()).Should().BeEquivalentTo(new { Releases = 2, Quarter = (decimal?)null });
    }

    // The next year's quarterly report moves a quarter under its own fiscal stamp: the series sees that and
    // withholds the fourth, the statement reads one stamp and does not.
    [Fact]
    public async Task LookUp_AYearOnlyTheStatementReadsAsFirstFiled_IsLookedUpToo()
    {
        var stock = await SeedRestatedYear(318_660, 228_465);
        AddFact(
            stock,
            new(2023, 1, 1),
            new(2023, 3, 31),
            70_000m,
            SecFiscalPeriod.Q1,
            new(2024, 5, 3),
            fiscalYear: 2024
        );
        await SeedRelease(stock, YearEndReleases.XponentialRevenue);

        (await LookUp(stock)).Should().Be(1);

        (await Statement(true)).Should().Contain("$90,195,000");
        (await Facts(true).GetFinancialFact("XPOF", "revenue")).Should().NotContain("$90,195,000");
    }

    [Fact]
    public async Task NextIssuers_OffersOnlyCompaniesWhoseReportsStateAYearTwice()
    {
        var restated = await SeedRestatedYear(318_660, 228_465);
        var other = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "SAME",
            Name: "Same Company",
            Cik: "0000000002"
        );
        DbContext.Set<EquityIssuer>().Add(other);
        AddYear(other, 2023, 100_000m, new(2024, 3, 1));
        AddYear(other, 2023, 100_000m, new(2025, 3, 1));
        await DbContext.SaveChangesAsync();

        var (page, found) = await Service().NextIssuers(Guid.Empty, 50, CancellationToken.None);

        page.Should().HaveCount(2);
        found.Should().Equal(restated.Id);
        (await LookUp(other)).Should().Be(0);
        (await DbContext.Set<ReleaseStatedRevenue>().AnyAsync()).Should().BeFalse();
    }

    private Task<ReleaseStatedRevenue> Stated() =>
        DbContext.Set<ReleaseStatedRevenue>().AsNoTracking().SingleAsync();

    private async Task<int> LookUp(EquityIssuer stock)
    {
        DbContext.ChangeTracker.Clear();
        return await Service().LookUp(stock.Id, CancellationToken.None);
    }

    private ReleaseStatedRevenueService Service() =>
        new(
            new EquityIssuerRepository(DbContext),
            new FinancialFactRepository(DbContext),
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new DocumentRepository(DbContext),
            new ReleaseStatedRevenueRepository(DbContext),
            FileManagerTestFactory.Create(new FileRepository(DbContext))
        );

    private FinancialFactsTools Facts(bool optedIn, bool showsUnchecked = false) =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>(),
            asFirstFiledRevenueOptIn: optedIn
                ? new AsFirstFiledRevenueQuarterOptIn(showsUnchecked)
                : null,
            statedRevenueRepository: new ReleaseStatedRevenueRepository(DbContext)
        );

    private Task<string> Statement(bool optedIn, bool showsUnchecked = false) =>
        new FinancialStatementTools(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialStatementTools>(),
            asFirstFiledRevenueOptIn: optedIn
                ? new AsFirstFiledRevenueQuarterOptIn(showsUnchecked)
                : null,
            statedRevenueRepository: new ReleaseStatedRevenueRepository(DbContext)
        ).GetFinancialStatement("XPOF", "income", 2023, "Q4");

    // The 2024 report lowers 2023 by 1M. The quarters, in thousands, are as filed.
    private async Task<EquityIssuer> SeedRestatedYear(
        int year,
        int threeQuarters,
        FinancialConcept restatedUnder = null
    )
    {
        var stock = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "XPOF",
            Name: "Xponential Fitness, Inc.",
            Cik: "0001802156"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        AddQuarters(stock, threeQuarters);
        AddYear(stock, 2023, year, new(2024, 3, 4));
        AddYear(stock, 2023, year - 1_000m, new(2025, 3, 14), restatedUnder);
        AddYear(stock, 2024, year, new(2025, 3, 14), restatedUnder);
        await DbContext.SaveChangesAsync();
        return stock;
    }

    private void AddQuarters(EquityIssuer stock, int threeQuarters, FinancialConcept concept = null)
    {
        var each = threeQuarters / 3;
        AddFact(
            stock,
            new(2023, 1, 1),
            new(2023, 3, 31),
            each,
            SecFiscalPeriod.Q1,
            new(2023, 5, 5),
            concept: concept
        );
        AddFact(
            stock,
            new(2023, 4, 1),
            new(2023, 6, 30),
            each,
            SecFiscalPeriod.Q2,
            new(2023, 8, 4),
            concept: concept
        );
        AddFact(
            stock,
            new(2023, 7, 1),
            new(2023, 9, 30),
            threeQuarters - 2 * each,
            SecFiscalPeriod.Q3,
            new(2023, 11, 3),
            concept: concept
        );
    }

    private void AddYear(
        EquityIssuer stock,
        int year,
        decimal thousands,
        DateOnly filed,
        FinancialConcept concept = null
    ) =>
        AddFact(
            stock,
            new(year, 1, 1),
            new(year, 12, 31),
            thousands,
            SecFiscalPeriod.FullYear,
            filed,
            concept: concept
        );

    private void AddFact(
        EquityIssuer stock,
        DateOnly start,
        DateOnly end,
        decimal thousands,
        SecFiscalPeriod period,
        DateOnly filed,
        int? fiscalYear = null,
        FinancialConcept concept = null
    ) =>
        DbContext
            .Set<FinancialFact>()
            .Add(
                new FinancialFact
                {
                    Id = Guid.NewGuid(),
                    EquityIssuerId = stock.Id,
                    FinancialConcept = concept ?? _revenue,
                    Unit = "USD",
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = start,
                    PeriodEnd = end,
                    Value = thousands * 1_000m,
                    FiscalYear = fiscalYear ?? end.Year,
                    FiscalPeriod = period,
                    Form =
                        period == SecFiscalPeriod.FullYear ? DocumentType.TenK : DocumentType.TenQ,
                    FiledDate = filed,
                    AccessionNumber = $"{stock.Cik}-{filed:yyMMdd}",
                }
            );

    private async Task<Document> SeedRelease(
        EquityIssuer stock,
        string text,
        DateOnly? filed = null
    )
    {
        var content = new FileContent { Bytes = Encoding.UTF8.GetBytes(text) };
        var file = new File
        {
            Name = "filing",
            Extension = "txt",
            ContentType = "text/plain",
            Size = content.Bytes.Length,
            FileContent = content,
        };
        content.FileId = file.Id;
        DbContext.Set<File>().Add(file);
        var document = new Document
        {
            EquityIssuerId = stock.Id,
            Content = file,
            ContentId = file.Id,
            DocumentType = DocumentType.EightK,
            ReportingDate = filed ?? ReleaseFiled,
            ReportingForDate = filed ?? ReleaseFiled,
            Items = "2.02,9.01",
            LineCount = text.Split('\n').Length,
        };
        DbContext.Set<Document>().Add(document);
        await DbContext.SaveChangesAsync();
        return document;
    }
}
