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
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// Accounts receivable filed under a tag outside the alias's chain, on the fact and statement tools against Postgres.
/// The first two filers' rows are from their Q3 2026 balance sheets (USD thousands): Geospace files its line under a
/// combined tag (14,031) and states a part of it (5,750) under AccountsReceivableNet in a note only; Evercore files its
/// line under AccountsReceivableNet (584,453).
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FinancialFactsToolsPresentedReceivablesTests : ParadeDbMcpTestBase
{
    public FinancialFactsToolsPresentedReceivablesTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private const string Alias = "accounts-receivable";
    private const string Net = "AccountsReceivableNet";
    private const string Combined = "AccountsNotesAndLoansReceivableNetCurrent";
    private static readonly DateOnly Date = new(2026, 9, 30);
    private static readonly DateOnly Filed = new(2026, 11, 20);

    private readonly Dictionary<string, FinancialConcept> _concepts = [];

    private FinancialFactsTools FactsSut() =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>()
        );

    private FinancialStatementTools StatementSut() =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialStatementTools>()
        );

    private FinancialConcept Concept(string tag)
    {
        if (_concepts.TryGetValue(tag, out var known))
            return known;
        var concept = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = tag,
            Label = tag,
        };
        DbContext.Set<FinancialConcept>().Add(concept);
        return _concepts[tag] = concept;
    }

    private static ReportedStatementRow Row(
        string tag,
        string label,
        decimal thousands,
        bool total = false
    ) =>
        new()
        {
            Taxonomy = "us-gaap",
            Concept = tag,
            Label = label,
            IsTotal = total,
            Values = [thousands],
        };

    // One filer whose filing tags each fact at the date and presents the rows on its balance sheet.
    private void AddFiler(
        string ticker,
        string accession,
        (string Tag, decimal Thousands)[] facts,
        params ReportedStatementRow[] rows
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: ticker + " Corp"
        );
        DbContext.Set<EquityIssuer>().Add(issuer);
        var content = new FileContent { Bytes = Encoding.UTF8.GetBytes(accession) };
        var file = new File
        {
            Name = accession,
            Extension = "txt",
            ContentType = "text/plain",
            Size = content.Bytes.Length,
            FileContent = content,
        };
        DbContext.Set<File>().Add(file);
        var report = new Document
        {
            Issuer = issuer,
            Content = file,
            DocumentType = DocumentType.TenK,
            AccessionNumber = accession,
            ReportingDate = Filed,
            ReportingForDate = Date,
            LineCount = 1,
        };
        DbContext.Set<Document>().Add(report);
        DbContext
            .Set<ReportedFinancialStatement>()
            .Add(
                new ReportedFinancialStatement
                {
                    EquityIssuerId = issuer.Id,
                    Document = report,
                    AccessionNumber = accession,
                    Kind = ReportedStatementKind.BalanceSheet,
                    RoleUri = "http://example.com/role/BalanceSheet",
                    FiscalYear = 2026,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    PrimaryPeriodEnd = Date,
                    Form = DocumentType.TenK,
                    FiledDate = Filed,
                    Scale = 1_000,
                    Payload = JsonSerializer.Serialize(
                        new ReportedStatementPayload
                        {
                            Columns =
                            [
                                new ReportedStatementColumn
                                {
                                    Label = "Sep. 30, 2026",
                                    PeriodEnd = Date,
                                    Currency = "USD",
                                    Scale = 1_000,
                                    IsInstant = true,
                                },
                            ],
                            Rows = [.. rows],
                        }
                    ),
                }
            );
        foreach (var (tag, thousands) in facts)
            DbContext
                .Set<FinancialFact>()
                .Add(
                    new FinancialFact
                    {
                        Id = Guid.NewGuid(),
                        EquityIssuerId = issuer.Id,
                        FinancialConceptId = Concept(tag).Id,
                        Unit = "USD",
                        PeriodType = FactPeriodType.Instant,
                        PeriodStart = Date,
                        PeriodEnd = Date,
                        Value = thousands * 1_000m,
                        FiscalYear = 2026,
                        FiscalPeriod = SecFiscalPeriod.FullYear,
                        Form = DocumentType.TenK,
                        FiledDate = Filed,
                        AccessionNumber = accession,
                        DimensionsKey = "",
                    }
                );
    }

    private async Task Seed()
    {
        Concept("AccountsReceivableNetCurrent");
        AddFiler(
            "GEOS",
            "0001437749-26-037884",
            [(Combined, 14_031m), (Net, 5_750m), ("AssetsCurrent", 63_821m)],
            Row(Combined, "Trade accounts and financing receivables, net", 14_031m),
            Row("AssetsCurrent", "Total current assets", 63_821m, total: true)
        );
        AddFiler(
            "EVR",
            "0001628280-26-070100",
            [(Net, 584_453m), ("AssetsCurrent", 3_655_468m)],
            Row(Net, "Accounts Receivable (net of allowances of $5,310 and $2,983)", 584_453m),
            Row(
                "OtherReceivablesNetCurrent",
                "Receivable from Employees and Related Parties",
                69_620m
            ),
            Row("AssetsCurrent", "Total Current Assets", 3_655_468m, total: true)
        );
        // Made up: the filing states the chain's tag in a note beside the line it files under the combined one.
        AddFiler(
            "CHN",
            "0000000001-26-000001",
            [("AccountsReceivableNetCurrent", 900m), (Combined, 1_000m), ("AssetsCurrent", 5_000m)],
            Row(Combined, "Accounts and notes receivable, net", 1_000m),
            Row("AssetsCurrent", "Total current assets", 5_000m, total: true)
        );
        await DbContext.SaveChangesAsync();
    }

    [Fact]
    public async Task GetFinancialFact_ACombinedReceivablesLine_ReadsItLabelledAndNeverTheNoteFigure()
    {
        await Seed();
        var combined = AnchoredStandIns.CombinedReceivables;

        var result = await FactsSut().GetFinancialFact("GEOS", Alias);

        result.Should().Contain("14,031,000 " + combined.Marker);
        result.Should().Contain(combined.Marker + ": " + combined.Note);
        result.Should().NotContain("5,750,000");
    }

    [Fact]
    public async Task GetFinancialFact_APlainReceivablesLine_ReadsItUnmarked()
    {
        await Seed();

        var result = await FactsSut().GetFinancialFact("EVR", Alias);

        result.Should().Contain("584,453,000");
        result.Should().NotContain(AnchoredStandIns.CombinedReceivables.Marker);
    }

    [Fact]
    public async Task GetFinancialFact_ADateTheChainStates_KeepsTheChainsFigure()
    {
        await Seed();

        var result = await FactsSut().GetFinancialFact("CHN", Alias);

        result.Should().Contain("900,000");
        result.Should().NotContain("1,000,000");
    }

    [Fact]
    public async Task GetFinancialStatement_BalanceSheet_ShowsTheReceivablesLineWithItsBasis()
    {
        await Seed();

        var combined = await StatementSut()
            .GetFinancialStatement("GEOS", statement: "balance", year: 2026, period: "FY");
        var plain = await StatementSut()
            .GetFinancialStatement("EVR", statement: "balance", year: 2026, period: "FY");

        combined.Should().Contain("14,031,000");
        combined.Should().Contain(AnchoredStandIns.CombinedReceivables.Basis);
        plain.Should().Contain("584,453,000");
        plain.Should().NotContain(AnchoredStandIns.CombinedReceivables.Basis);
    }

    [Fact]
    public async Task CompareFinancialFact_ReceivablesUnderThreeTags_ComparesThem()
    {
        await Seed();

        var result = await FactsSut()
            .CompareFinancialFact(
                ["GEOS", "EVR", "CHN"],
                Alias,
                fiscalYear: 2026,
                fiscalPeriod: "FY"
            );

        result
            .Should()
            .Contain("14,031,000")
            .And.Contain("584,453,000")
            .And.Contain("900,000")
            .And.Contain(AnchoredStandIns.CombinedReceivables.Marker)
            .And.NotContain("5,750,000");
    }
}
