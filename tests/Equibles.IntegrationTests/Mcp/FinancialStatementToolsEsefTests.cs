using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Congress.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.Finra.Repositories;
using Equibles.Holdings.Repositories;
using Equibles.InsiderTrading.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp;
using Equibles.Prices.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Captures;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Equibles.Web.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Mcp;

[Collection(ParadeDbCollection.Name)]
public class FinancialStatementToolsEsefTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    [Theory]
    [InlineData("edp", "Profit before income tax and CESE", 1966803000L)]
    [InlineData("galp", "Profit or Loss before taxes and other contributions", 2033000000L)]
    public async Task GetFinancialStatement_PresentsTheFilersOwnSubtotal(
        string company,
        string label,
        long value
    )
    {
        var document = await Seed(company);
        // Calculations alone leave just five profit or loss lines plus the template's
        // comprehensive income. Their role also contains items outside profit or loss.
        var before = await Statement();
        before.Where(line => line.Concept != "comprehensive-income").Should().HaveCount(5);
        before.Should().NotContain(line => line.Label == label);
        // The combined total never reads as sales alone, also before its package is read.
        before
            .Should()
            .ContainSingle(line =>
                line.Label == (company == "galp" ? "Revenue and other operating income" : "Revenue")
                && line.Concept == "revenue"
            );
        before.Should().Contain(line => line.Label == "Finance costs");

        await ReadPresentation(document, company);
        var lines = await Statement();
        lines
            .Should()
            .ContainSingle(line => line.Label == label && line.Fact.Value == value)
            .Which.Concept.Should()
            .BeNull();
        lines.Should().NotContain(line => line.Concept == "pretax-income");
        lines.Should().OnlyContain(line => line.Fact.DocumentId == document.Id);
        lines.Should().HaveCount(company == "edp" ? 25 : 24);
        lines.Should().ContainSingle(line => line.Label == "Net Income");
        lines
            .Should()
            .ContainSingle(line => line.Label == "EPS (Basic)" && line.Fact.Unit == "EUR/shares");
        lines
            .Should()
            .OnlyContain(line =>
                line.Fact.PeriodStart == new DateOnly(2025, 1, 1)
                && line.Fact.PeriodEnd == new DateOnly(2025, 12, 31)
                && line.Basis == "Reported"
            );
        lines
            .Where(line => line.Concept == null)
            .Should()
            .OnlyContain(line => line.Fact.Unit == "EUR");
        lines
            .Should()
            .NotContain(line =>
                line.Label.Contains("translation", StringComparison.OrdinalIgnoreCase)
                || line.Label.Contains(
                    "other comprehensive income",
                    StringComparison.OrdinalIgnoreCase
                )
            );

        if (company == "galp")
        {
            lines
                .Select(line => line.Label)
                .Should()
                .ContainInOrder(
                    "Revenue from sale of goods",
                    "Revenue from rendering of services",
                    "Other income",
                    "Finance income",
                    "Revenue and other operating income",
                    "Cost of sales and variation in production",
                    "Expenses, by nature",
                    label,
                    "Windfall tax",
                    "Profit (loss) for the year",
                    "Net Income"
                );
            lines
                .Should()
                .NotContain(line => line.Label == "Revenue" || line.Fact.Value == 19507000000m);
            lines
                .Single(line => line.Label == "Revenue and other operating income")
                .Fact.Value.Should()
                .Be(20238000000m);
            lines.Single(line => line.Label == "Finance income").Fact.Value.Should().Be(121000000m);
            lines
                .Single(line => line.Label == "Revenue from sale of goods")
                .Fact.Value.Should()
                .Be(18978000000m);
            lines
                .Single(line => line.Label == "Revenue from rendering of services")
                .Fact.Value.Should()
                .Be(529000000m);
            lines
                .Single(line =>
                    line.Label == "Provisions and impairment losses on other receivables"
                )
                .Fact.Value.Should()
                .Be(-36000000m);
            lines.Single(line => line.Label == "Windfall tax").Fact.Value.Should().Be(0);
        }
        else
        {
            lines
                .Select(line => line.Label)
                .Should()
                .ContainInOrder(
                    "Revenue",
                    "Cost of energy sales and other",
                    "Net of revenue and cost of energy sales and other",
                    "Services expense",
                    "Finance income",
                    "Finance costs",
                    label,
                    "Income Tax",
                    "Profit (loss) for the year"
                );
            lines
                .Single(line => line.Label == "Cost of energy sales and other")
                .Fact.Value.Should()
                .Be(8667300000m);
            lines.Should().ContainSingle(line => line.Fact.Value == -2071416000m);
        }

        // The same lines on the web page, whose reader shares the loader.
        (await WebLabels(document.Issuer))
            .Should()
            .Equal(lines.Select(line => line.Label));

        // No partial as-reported statement or additional fact reaches other readers.
        (await DbContext.Set<ReportedFinancialStatement>().AnyAsync())
            .Should()
            .BeFalse();
        (await DbContext.Set<FinancialFact>().CountAsync())
            .Should()
            .Be(company == "galp" ? 33 : 25);
    }

    [Fact]
    public async Task GetFinancialStatement_PresentationNeverFillsFromAnotherBasisOrReplacesAShortStatement()
    {
        var document = await Seed("edp");
        await ReadPresentation(document, "edp");
        var facts = await DbContext
            .Set<FinancialFact>()
            .Include(fact => fact.FinancialConcept)
            .ToListAsync();
        facts.Single(f => f.FinancialConcept.Tag == "OtherIncome").DimensionsKey = "segment";
        facts.Single(f => f.FinancialConcept.Tag == "ServicesExpense").Unit = "USD";
        facts.Single(f => f.FinancialConcept.Tag == "FinanceIncome").PeriodStart = new DateOnly(
            2025,
            7,
            1
        );
        facts.Single(f => f.FinancialConcept.Tag == "EmployeeBenefitsExpense").FiscalPeriod =
            SecFiscalPeriod.Q4;
        await DbContext.SaveChangesAsync();

        var lines = await Statement();
        lines.Should().Contain(line => line.Label == "Cost of energy sales and other");
        lines
            .Should()
            .NotContain(line =>
                line.Label == "Other income"
                || line.Label == "Services expense"
                || line.Label == "Finance income"
                || line.Label == "Employee benefits expense"
            );
        DbContext.Add(
            new ReportedFinancialStatement
            {
                DocumentId = document.Id,
                EquityIssuerId = document.EquityIssuerId,
                RoleUri = "urn:income",
                AccessionNumber = document.AccessionNumber,
                Kind = ReportedStatementKind.Income,
                Form = document.DocumentType,
                FiledDate = document.ReportingDate,
                PrimaryPeriodEnd = document.ReportingForDate,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                FiscalYear = 2025,
                Payload =
                    """{"Rows":[{"Label":"Revenue","Taxonomy":"ifrs-full","Concept":"Revenue","Values":[15606993000]}]}""",
            }
        );
        await DbContext.SaveChangesAsync();
        (await Statement())
            .Should()
            .NotContain(line => line.Label == "Cost of energy sales and other");
        (await Tool().GetFinancialStatement("XLIS:TEST", "income", 2025, "FY", "2026-04-08"))
            .Should()
            .NotContain("Cost of energy sales and other");
    }

    // A caller matches the lines it passed in by reference and reads every other line through the returned facts.
    [Theory]
    [InlineData("edp", "income-tax", 569057000L)]
    [InlineData("galp", "revenue", 20238000000L)]
    public async Task ForStatement_EveryReturnedLine_ReachesItsFact(
        string company,
        string alias,
        long value
    )
    {
        var document = await Seed(company);
        await ReadPresentation(document, company);
        var concepts = await DbContext
            .Set<FinancialConcept>()
            .ToDictionaryAsync(concept => (concept.Taxonomy, concept.Tag), concept => concept.Id);
        var facts = await DbContext
            .Set<FinancialFact>()
            .ToDictionaryAsync(fact => fact.FinancialConceptId);
        var lines = FinancialStatementConcepts.For(FinancialStatementType.IncomeStatement);
        var picked = lines
            .Select(line => (Line: line, Fact: StatementLineFacts.PickFact(line, concepts, facts)))
            .Where(line => line.Fact != null)
            .ToDictionary(line => line.Line, line => line.Fact);

        var statement = await FilerStatementLineFacts.ForStatement(
            new FinancialFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new ReportedFinancialStatementRepository(DbContext),
            document.EquityIssuerId,
            FinancialStatementType.IncomeStatement,
            SecFiscalPeriod.FullYear,
            lines,
            picked.Values.ToList()
        );

        FinancialFact Reached(StatementLine line) =>
            picked.GetValueOrDefault(line)
            ?? StatementLineFacts.PickFact(line, statement.ConceptIdByKey, statement.Facts);
        Reached(statement.Lines.Single(line => line.Alias == alias)).Value.Should().Be(value);
        statement
            .Lines.Where(line => Reached(line) != null)
            .Select(line => line.Alias)
            .Should()
            .Contain(picked.Keys.Select(line => line.Alias))
            .And.OnlyHaveUniqueItems()
            .And.HaveCount(company == "edp" ? 25 : 24);
        statement
            .Lines.Where(FilerStatementLines.IsFilerLine)
            .Select(Reached)
            .Should()
            .NotContainNulls();
    }

    // The next annual report restates the year in its comparative column, and a second copy of the same report arrives
    // from another source. Either becomes the source of the figures, and the lines stay the ones the year's report has.
    [Theory]
    [InlineData("edp", 2026, 25)]
    [InlineData("galp", 2026, 24)]
    [InlineData("edp", 2025, 25)]
    [InlineData("galp", 2025, 24)]
    public async Task GetFinancialStatement_LaterReportStatesTheYear_KeepsItsLinesWithTheLatestFigures(
        string company,
        int laterYear,
        int count
    )
    {
        var document = await Seed(company);
        await ReadPresentation(document, company);
        var original = await Statement();
        // Only the concepts the template reads and one of the filer's own reappear, one of them restated.
        var repeated = company == "edp" ? "ServicesExpense" : "OtherIncome";
        await Repeat(
            document,
            laterYear,
            tag => tag == repeated || !tag.Contains(':') && tag.Contains("ProfitLoss"),
            tag => tag == repeated ? 1234000000m : null
        );

        var lines = await Statement();

        lines.Select(line => line.Label).Should().Equal(original.Select(line => line.Label));
        lines.Should().HaveCount(count);
        lines.Should().ContainSingle(line => line.Fact.Value == 1234000000m);
        lines
            .Single(line => line.Label == "Net Income")
            .Fact.DocumentId.Should()
            .NotBe(document.Id);
        // A line only the original states keeps the original's figure.
        lines
            .Should()
            .Contain(line => line.Concept == null && line.Fact.DocumentId == document.Id);
        // Known before the later report, the year reads as its own report states it.
        (await Tool().GetFinancialStatement("XLIS:TEST", "income", 2025, "FY", "2026-04-10"))
            .Should()
            .NotContain("1,234,000,000");
    }

    // Without minority interests the consolidated profit and the owners' profit are one figure.
    [Fact]
    public async Task GetFinancialStatement_ProfitEqualToNetIncome_IsShownOnce()
    {
        var document = await Seed("galp");
        var facts = await DbContext
            .Set<FinancialFact>()
            .Include(fact => fact.FinancialConcept)
            .ToListAsync();
        facts.Single(fact => fact.FinancialConcept.Tag == "ProfitLoss").Value = facts
            .Single(fact => fact.FinancialConcept.Tag == "ProfitLossAttributableToOwnersOfParent")
            .Value;
        await DbContext.SaveChangesAsync();
        await ReadPresentation(document, "galp");

        var lines = await Statement();

        lines
            .Should()
            .ContainSingle(line => line.Fact.Value == 1120000000m)
            .Which.Label.Should()
            .Be("Net Income");
    }

    // The filer's own pretax line and a pretax figure tagged in a note are one amount, so the template line takes the
    // place the filing gives it.
    [Fact]
    public async Task GetFinancialStatement_TemplateLineRepeatsAFiledSubtotal_StandsWhereItIsPresented()
    {
        var document = await Seed("edp");
        var subtotal = await DbContext
            .Set<FinancialFact>()
            .SingleAsync(fact => fact.FinancialConcept.Tag == "edp:ProfitBeforeIncomeTaxAndCESE");
        AddBeside(subtotal, "ProfitLossBeforeTax", subtotal.Value);
        await DbContext.SaveChangesAsync();
        await ReadPresentation(document, "edp");

        var labels = (await Statement()).Select(line => line.Label).ToList();

        labels.Should().NotContain("Profit before income tax and CESE");
        labels.Should().ContainInConsecutiveOrder("Finance costs", "Pretax Income", "Income Tax");
    }

    // A filer can state revenue in a note and present only the wider total on the statement. The template line reads
    // the revenue, so the presented total needs a line of its own.
    [Fact]
    public async Task GetFinancialStatement_RevenueStatedBesideThePresentedTotal_ShowsBothUnderTheirOwnNames()
    {
        var document = await Seed("galp");
        var combined = await DbContext
            .Set<FinancialFact>()
            .SingleAsync(fact => fact.FinancialConcept.Tag == "RevenueAndOperatingIncome");
        AddBeside(combined, "Revenue", 19000000000m);
        await DbContext.SaveChangesAsync();
        await ReadPresentation(document, "galp");

        var lines = await Statement();

        lines.Single(line => line.Label == "Revenue").Fact.Value.Should().Be(19000000000m);
        lines
            .Single(line => line.Label == "Revenue and other operating income")
            .Fact.Value.Should()
            .Be(20238000000m);
    }

    [Fact]
    public async Task Store_LaterReadProvesNoPresentation_RemovesTheEarlierOne()
    {
        var document = await Seed("galp");
        await ReadPresentation(document, "galp");
        var read = await DbContext.Set<EsefTaxonomyRead>().SingleAsync();
        read.IncomePresentation.Should().NotBeNull();

        await AnchorService().Store(read, new EsefExtensionTaxonomy(), CancellationToken.None);
        await DbContext.SaveChangesAsync();

        (await DbContext.Set<EsefTaxonomyRead>().AnyAsync(row => row.IncomePresentation == null))
            .Should()
            .BeTrue();
        (await DbContext.Set<FinancialConceptCalculation>().AnyAsync()).Should().BeTrue();
    }

    private async Task<IReadOnlyList<string>> WebLabels(EquityIssuer issuer)
    {
        var tab = await new StockTabService(
            new InstitutionalHoldingRepository(DbContext),
            new InstitutionalHolderRepository(DbContext),
            new DailyShortVolumeRepository(DbContext),
            new ShortInterestRepository(DbContext),
            new FailToDeliverRepository(DbContext),
            new DocumentRepository(DbContext),
            new InsiderTransactionRepository(DbContext),
            new Form144FilingRepository(DbContext),
            new FormDFilingRepository(DbContext),
            new NCenFilingRepository(DbContext),
            new NportFilingRepository(DbContext),
            new CongressionalTradeRepository(DbContext),
            new EquityDailyStockPriceRepository(DbContext),
            new FinancialFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            reportedStatementRepository: new ReportedFinancialStatementRepository(DbContext)
        ).LoadFinancialsTab(
            issuer,
            FinancialStatementType.IncomeStatement,
            2025,
            SecFiscalPeriod.FullYear
        );
        return tab.Lines.Where(line => line.HasValue).Select(line => line.Label).ToList();
    }

    private async Task<IReadOnlyList<FinancialStatementCaptureLine>> Statement()
    {
        using var scope = McpResultCapture.Begin();
        var result = await Tool().GetFinancialStatement("XLIS:TEST", "income", 2025, "FY");
        var capture = scope.Get<FinancialStatementCapture>();
        capture.Should().NotBeNull(result);
        foreach (var line in capture.Lines)
        {
            result.Should().Contain(line.Label);
        }
        return capture.Lines;
    }

    private async Task ReadPresentation(Document document, string company)
    {
        using var zip = ZipFile.OpenRead(Asset($"{company}-fy2025-taxonomy.zip"));
        var files = zip.Entries.ToDictionary(
            entry => entry.FullName,
            entry =>
            {
                using var stream = entry.Open();
                using var bytes = new MemoryStream();
                stream.CopyTo(bytes);
                return bytes.ToArray();
            }
        );
        var read = new EsefTaxonomyRead { DocumentId = document.Id, Version = 2 };
        DbContext.Add(read);
        await AnchorService()
            .Store(read, EsefExtensionTaxonomyParser.Parse(files), CancellationToken.None);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
    }

    private EsefTaxonomyAnchorService AnchorService() =>
        new(
            new DocumentRepository(DbContext),
            new FinancialFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new FinancialConceptAnchorRepository(DbContext),
            new FinancialConceptCalculationRepository(DbContext),
            new EsefTaxonomyReadRepository(DbContext),
            null,
            TimeProvider.System,
            NullLogger<EsefTaxonomyAnchorService>()
        );

    private FinancialStatementTools Tool() =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialStatementTools>(),
            documentRepository: new DocumentRepository(DbContext),
            reportedStatementRepository: new ReportedFinancialStatementRepository(DbContext),
            financialConceptCalculationRepository: new FinancialConceptCalculationRepository(
                DbContext
            )
        );

    // Another IFRS figure of the same report and period.
    private void AddBeside(FinancialFact fact, string tag, decimal value) =>
        DbContext.Add(
            new FinancialFact
            {
                EquityIssuerId = fact.EquityIssuerId,
                DocumentId = fact.DocumentId,
                FinancialConcept = new FinancialConcept
                {
                    Taxonomy = FactTaxonomy.IfrsFull,
                    Tag = tag,
                },
                Unit = fact.Unit,
                PeriodType = fact.PeriodType,
                PeriodStart = fact.PeriodStart,
                PeriodEnd = fact.PeriodEnd,
                FiscalYear = fact.FiscalYear,
                FiscalPeriod = fact.FiscalPeriod,
                Value = value,
                Form = fact.Form,
                FiledDate = fact.FiledDate,
                AccessionNumber = fact.AccessionNumber,
                Source = fact.Source,
            }
        );

    // Files the year's facts again under a later document, as a comparative column or as another copy.
    private async Task Repeat(
        Document original,
        int year,
        Func<string, bool> includes,
        Func<string, decimal?> restated
    )
    {
        var later = new Document
        {
            EquityIssuerId = original.EquityIssuerId,
            ContentId = original.ContentId,
            DocumentType = original.DocumentType,
            ReportingDate = original.ReportingDate.AddMonths(11),
            ReportingForDate = new DateOnly(year, 12, 31),
            AccessionNumber = $"later-{year}",
            SourceUrl = "https://example.test/later",
            XbrlType = original.XbrlType,
            LineCount = 1,
        };
        DbContext.Add(later);
        var facts = await DbContext
            .Set<FinancialFact>()
            .Include(fact => fact.FinancialConcept)
            .ToListAsync();
        foreach (var fact in facts.Where(fact => includes(fact.FinancialConcept.Tag)))
        {
            DbContext.Add(
                new FinancialFact
                {
                    EquityIssuerId = fact.EquityIssuerId,
                    FinancialConceptId = fact.FinancialConceptId,
                    Document = later,
                    Unit = fact.Unit,
                    PeriodType = fact.PeriodType,
                    PeriodStart = fact.PeriodStart,
                    PeriodEnd = fact.PeriodEnd,
                    FiscalYear = fact.FiscalYear,
                    FiscalPeriod = fact.FiscalPeriod,
                    Value = restated(fact.FinancialConcept.Tag) ?? fact.Value,
                    Decimals = fact.Decimals,
                    Form = later.DocumentType,
                    FiledDate = later.ReportingDate,
                    AccessionNumber = later.AccessionNumber,
                    Source = fact.Source,
                }
            );
        }
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
    }

    private static string Asset(string name) =>
        Path.Combine(AppContext.BaseDirectory, "TestAssets", "Esef", name);

    private async Task<Document> Seed(string company)
    {
        var report = JsonSerializer.Deserialize<Report>(
            await System.IO.File.ReadAllTextAsync(Asset($"{company}-fy2025.json")),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                Converters = { new JsonStringEnumConverter() },
            }
        );
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "TEST",
            Name: company,
            LegalEntityIdentifier: new Uri(report.Source).Segments[1].TrimEnd('/'),
            MarketCountryCode: "PT",
            MarketIdentifierCode: "XLIS",
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "EUR",
            QuoteUnitMultiplier: 1m,
            Isin: "PT0000000001",
            FiscalYearEndMonth: 12,
            FiscalYearEndDay: 31
        );
        issuer.Presentation.Listing.IdentitySourceUrl = "https://example.test/euronext";
        var document = new Document
        {
            Issuer = issuer,
            Content = new File
            {
                Name = "report",
                Extension = "txt",
                ContentType = "text/plain",
                Size = 1,
                FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = [0x20] },
            },
            DocumentType = DocumentType.EsefAnnualReport,
            ReportingDate = new DateOnly(2026, 4, 9),
            ReportingForDate = report.End,
            AccessionNumber = $"esef-{company}-2025",
            SourceUrl = report.Source,
            XbrlType = XbrlType.JsonXbrl,
            LineCount = 1,
        };
        var concepts = report.Facts.ToDictionary(
            row => row.Tag,
            row => new FinancialConcept
            {
                Tag = row.Tag,
                Taxonomy = row.Taxonomy,
                Label = row.Label,
            }
        );
        foreach (var row in report.Facts)
        {
            DbContext.Add(
                new FinancialFact
                {
                    Issuer = issuer,
                    FinancialConcept = concepts[row.Tag],
                    Document = document,
                    Unit = row.Unit,
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = report.Start,
                    PeriodEnd = report.End,
                    FiscalYear = report.End.Year,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    Value = row.Value,
                    Decimals = row.Decimals,
                    Form = document.DocumentType,
                    FiledDate = document.ReportingDate,
                    AccessionNumber = document.AccessionNumber,
                    Source = FinancialFactSource.FilingXbrl,
                }
            );
        }
        foreach (var arc in report.Calculations)
        {
            DbContext.Add(
                new FinancialConceptCalculation
                {
                    Document = document,
                    Role = arc.Role,
                    ParentConcept = concepts[arc.Parent],
                    ChildConcept = concepts[arc.Child],
                    Weight = arc.Weight,
                }
            );
        }
        await DbContext.SaveChangesAsync();
        return document;
    }

    private sealed record Report(
        string Source,
        DateOnly Start,
        DateOnly End,
        Row[] Facts,
        Arc[] Calculations
    );

    private sealed record Row(
        string Tag,
        FactTaxonomy Taxonomy,
        string Label,
        decimal Value,
        string Unit,
        int Decimals
    );

    private sealed record Arc(string Role, string Parent, string Child, decimal Weight);
}
