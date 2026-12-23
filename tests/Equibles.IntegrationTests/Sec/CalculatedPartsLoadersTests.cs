using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// The sums ESEF calculation arcs prove, read through the loaders against Postgres. EMGS's FY2025 income statement
/// block holds 2.355M, 2.388M and 1.782M of depreciation and amortisation with no line anchored under the add-backs
/// (6.525M, in thousands of dollars); Legrand's four lines under the add-back that includes impairment already sum to
/// 409.1M, so its tied block must not add a second figure; Elior's 30 September 2025 balance sheet states its short-term
/// debt on one line of 478M, BIC's line of current borrowings sits over the current lease liabilities. Block parents
/// and the lines beside the parts are made up to tie out.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class CalculatedPartsLoadersTests : ParadeDbMcpTestBase
{
    public CalculatedPartsLoadersTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private readonly Dictionary<string, FinancialConcept> _concepts = [];

    private FinancialConcept Concept(string tag, FactTaxonomy taxonomy = FactTaxonomy.IfrsFull)
    {
        if (_concepts.TryGetValue(tag, out var known))
            return known;
        var concept = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = taxonomy,
            Tag = tag,
            Label = tag,
        };
        DbContext.Set<FinancialConcept>().Add(concept);
        _concepts[tag] = concept;
        return concept;
    }

    private FinancialConcept Own(string tag) => Concept(tag, FactTaxonomy.Custom);

    private EquityIssuer Issuer(string ticker, string name, string lei)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: name,
            LegalEntityIdentifier: lei
        );
        DbContext.Set<EquityIssuer>().Add(issuer);
        return issuer;
    }

    private Document Report(EquityIssuer issuer, string accession, DateOnly forDate) =>
        DbContext
            .Add(
                new Document
                {
                    Issuer = issuer,
                    Content = new File
                    {
                        Name = "primary-doc",
                        Extension = "txt",
                        ContentType = "text/plain",
                        Size = 1,
                        FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = [0x20] },
                    },
                    DocumentType = DocumentType.EsefAnnualReport,
                    ReportingDate = forDate.AddMonths(4),
                    ReportingForDate = forDate,
                    AccessionNumber = accession,
                }
            )
            .Entity;

    private void Add(
        Document report,
        FinancialConcept concept,
        decimal value,
        string unit,
        bool balance
    )
    {
        var end = report.ReportingForDate;
        DbContext
            .Set<FinancialFact>()
            .Add(
                new FinancialFact
                {
                    Id = Guid.NewGuid(),
                    EquityIssuerId = report.Issuer.Id,
                    FinancialConceptId = concept.Id,
                    Document = report,
                    Unit = unit,
                    PeriodType = balance ? FactPeriodType.Instant : FactPeriodType.Duration,
                    PeriodStart = balance ? end : new DateOnly(end.Year, 1, 1),
                    PeriodEnd = end,
                    Value = value,
                    FiscalYear = end.Year,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    Form = DocumentType.EsefAnnualReport,
                    FiledDate = report.ReportingDate,
                    AccessionNumber = report.AccessionNumber,
                    DimensionsKey = "",
                }
            );
    }

    private void Anchor(Document report, FinancialConcept own, string ifrsTag, bool ifrsIsWider) =>
        DbContext.Add(
            new FinancialConceptAnchor
            {
                Document = report,
                FinancialConceptId = own.Id,
                IfrsConceptId = Concept(ifrsTag).Id,
                IfrsIsWider = ifrsIsWider,
            }
        );

    private void Block(Document report, string parent, params FinancialConcept[] children)
    {
        foreach (var child in children)
        {
            DbContext
                .Set<FinancialConceptCalculation>()
                .Add(
                    new FinancialConceptCalculation
                    {
                        Document = report,
                        Role = "http://example.com/role/Statement",
                        ParentConceptId = Concept(parent).Id,
                        ChildConceptId = child.Id,
                        Weight = 1m,
                    }
                );
        }
    }

    private Task<List<FinancialFact>> LoadDepreciation(params EquityIssuer[] issuers) =>
        DepreciationTotalFacts.LoadReportedSums(
            new FinancialFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new FinancialConceptAnchorRepository(DbContext),
            [.. issuers.Select(issuer => issuer.Id)],
            CancellationToken.None,
            new FinancialConceptCalculationRepository(DbContext)
        );

    private async Task<List<FinancialFact>> LoadDebt(params EquityIssuer[] issuers) =>
        (
            await AnchoredStandInFacts.Load(
                AnchoredStandIns.ShortTermDebt,
                new FinancialFactRepository(DbContext),
                new FinancialConceptRepository(DbContext),
                new FinancialConceptAnchorRepository(DbContext),
                [.. issuers.Select(issuer => issuer.Id)],
                CancellationToken.None,
                financialConceptCalculationRepository: new FinancialConceptCalculationRepository(
                    DbContext
                )
            )
        ).StandIns;

    [Fact]
    public async Task LoadReportedSums_EmgsIncomeStatementBlock_ReadsThePlainSumFromTheArcs()
    {
        // The alias's own line is ingested for other filers, never stated by this one.
        Concept("DepreciationAndAmortisationExpense");
        var emgs = Issuer("EMGS", "Electromagnetic Geoservices", "549300S2KYBXBBBF1I93");
        var report = Report(emgs, "549300S2KYBXBBBF1I93-20251231-NO", new DateOnly(2025, 12, 31));
        var rightOfUse = Concept("DepreciationRightofuseAssets");
        var multiClient = Own("emgs:MulticlientAmortisationExpenses");
        var other = Own("emgs:OtherDepreciationAndAmortisation");
        var charter = Own("emgs:CharterHireFuelAndCrewExpenses");
        var employees = Concept("EmployeeBenefitsExpense");
        var parent = Concept("OperatingExpense");
        Anchor(report, multiClient, "AmortisationExpense", ifrsIsWider: true);
        Anchor(report, other, "DepreciationAndAmortisationExpense", ifrsIsWider: true);
        Anchor(report, charter, "OperatingExpense", ifrsIsWider: true);
        Anchor(report, charter, "FuelExpense", ifrsIsWider: false);
        Block(report, "OperatingExpense", charter, employees, rightOfUse, multiClient, other);
        foreach (
            var (concept, thousands) in new[]
            {
                (rightOfUse, 2_355m),
                (multiClient, 2_388m),
                (other, 1_782m),
                (charter, 16_110m),
                (employees, 3_592m),
                (parent, 26_227m),
            }
        )
        {
            Add(report, concept, thousands * 1_000m, "USD", balance: false);
        }
        await DbContext.SaveChangesAsync();

        var sums = await LoadDepreciation(emgs);

        var sum = sums.Should().ContainSingle().Subject;
        sum.Value.Should().Be(6_525_000m);
        sum.FinancialConceptId.Should().Be(DepreciationTotal.ConceptId);
        sum.EquityIssuerId.Should().Be(emgs.Id);
    }

    // The anchored lines already give 409.1M, so the tied block adds no second figure for the year.
    [Fact]
    public async Task LoadReportedSums_LegrandLinesAlreadySummedFromTheirAnchors_AddsNoSecondFigure()
    {
        Concept("DepreciationAndAmortisationExpense");
        var withImpairment = Concept(ReportedDepreciationParts.WithImpairmentTag);
        var legrand = Issuer("LR", "Legrand", "969500XXRPGD7HCAFA90");
        var report = Report(
            legrand,
            "969500XXRPGD7HCAFA90-20251231-FR",
            new DateOnly(2025, 12, 31)
        );
        var lines = new[]
        {
            (Own("legrand:AdjustmentsForDepreciationAndAmortisationOfTangibleAssets"), 146.6m),
            (Own("legrand:AdjustmentsForDepreciationAndAmortisationOfIntangibleAssets"), 145.3m),
            (
                Own(
                    "legrand:AdjustmentsForDepreciationAndAmortisationOfCapitalizedDevelopmentCosts"
                ),
                23.7m
            ),
            (Own("legrand:AdjustmentsForDepreciationAndAmortisationOfRightOfUseAssets"), 93.5m),
        };
        var profit = Concept("ProfitLoss");
        var parent = Concept("CashFlowsFromUsedInOperatingActivities");
        foreach (var (line, millions) in lines)
        {
            Anchor(report, line, withImpairment.Tag, ifrsIsWider: true);
            Add(report, line, millions * 1_000_000m, "EUR", balance: false);
        }
        Block(
            report,
            "CashFlowsFromUsedInOperatingActivities",
            [.. lines.Select(l => l.Item1), profit]
        );
        Add(report, profit, 1_252.3m * 1_000_000m, "EUR", balance: false);
        Add(report, parent, 1_661.4m * 1_000_000m, "EUR", balance: false);
        await DbContext.SaveChangesAsync();

        var sums = await LoadDepreciation(legrand);

        var sum = sums.Should().ContainSingle().Subject;
        sum.Value.Should().Be(409_100_000m);
        sum.FinancialConceptId.Should().Be(DepreciationTotal.ImpairmentInclusiveSumConceptId);
    }

    [Fact]
    public async Task LoadReportedSums_IssuerWithoutCalculationArcs_ReadsNothingExtra()
    {
        var issuer = Issuer("NONE", "No Arcs", "969500XXXXXXXXXXXX01");
        var report = Report(issuer, "969500XXXXXXXXXXXX01-20251231-FR", new DateOnly(2025, 12, 31));
        Add(report, Concept("DepreciationRightofuseAssets"), 5m, "EUR", balance: false);
        await DbContext.SaveChangesAsync();

        (await LoadDepreciation(issuer)).Should().BeEmpty();
    }

    [Fact]
    public async Task Load_EliorCurrentLiabilitiesBlock_ReadsTheSingleDebtLineAndBicReadsNone()
    {
        var elior = Issuer("ELIOR", "Elior", "969500EEEEEEEEEEEE01");
        var eliorReport = Report(
            elior,
            "969500EEEEEEEEEEEE01-20250930-FR",
            new DateOnly(2025, 9, 30)
        );
        var debt = Own("elior:DettesFinancieresACourtTerme");
        var trade = Concept("TradeAndOtherCurrentPayablesToTradeSuppliers");
        var leases = Concept("CurrentLeaseLiabilities");
        var otherLiabilities = Concept("OtherCurrentLiabilities");
        var currentLiabilities = Concept("CurrentLiabilities");
        Anchor(eliorReport, debt, "CurrentFinancialLiabilities", ifrsIsWider: true);
        Anchor(eliorReport, debt, "BankOverdraftsClassifiedAsCashEquivalents", ifrsIsWider: false);
        Anchor(
            eliorReport,
            debt,
            "CurrentBorrowingsAndCurrentPortionOfNoncurrentBorrowings",
            ifrsIsWider: false
        );
        Block(eliorReport, "CurrentLiabilities", trade, debt, leases, otherLiabilities);
        foreach (
            var (concept, millions) in new[]
            {
                (trade, 639m),
                (debt, 478m),
                (leases, 53m),
                (otherLiabilities, 893m),
                (currentLiabilities, 2_063m),
            }
        )
        {
            Add(eliorReport, concept, millions * 1_000_000m, "EUR", balance: true);
        }

        var bic = Issuer("BIC", "BIC", "969500BBBBBBBBBBBB01");
        var bicReport = Report(bic, "969500BBBBBBBBBBBB01-20251231-FR", new DateOnly(2025, 12, 31));
        var bicDebt = Own("bic:CurrentBorrowingsAndFinancialDebts");
        Anchor(bicReport, bicDebt, "CurrentFinancialLiabilities", ifrsIsWider: true);
        Anchor(bicReport, bicDebt, "CurrentLeaseLiabilities", ifrsIsWider: false);
        Block(bicReport, "CurrentLiabilities", trade, bicDebt, otherLiabilities);
        foreach (
            var (concept, millions) in new[]
            {
                (trade, 153m),
                (bicDebt, 163m),
                (otherLiabilities, 282m),
                (currentLiabilities, 598m),
            }
        )
        {
            Add(bicReport, concept, millions * 1_000_000m, "EUR", balance: true);
        }
        await DbContext.SaveChangesAsync();

        var sums = await LoadDebt(elior, bic);

        var sum = sums.Should().ContainSingle().Subject;
        sum.Value.Should().Be(478_000_000m);
        sum.EquityIssuerId.Should().Be(elior.Id);
        AnchoredStandIns.ShortTermDebt.IsStandIn(sum).Should().BeTrue();
    }

    // Made up: Elior also anchors bank loans under other current financial liabilities, outside its block.
    [Fact]
    public async Task Load_EliorLineNamedForDebtUnderAWiderLiabilityOutsideTheBlock_ReadsNone()
    {
        var elior = Issuer("ELIOR", "Elior", "969500EEEEEEEEEEEE01");
        var report = Report(elior, "969500EEEEEEEEEEEE01-20250930-FR", new DateOnly(2025, 9, 30));
        var debt = Own("elior:DettesFinancieresACourtTerme");
        var bankLoans = Own("elior:EmpruntsBancaires");
        var trade = Concept("TradeAndOtherCurrentPayablesToTradeSuppliers");
        var currentLiabilities = Concept("CurrentLiabilities");
        Anchor(report, debt, "CurrentFinancialLiabilities", ifrsIsWider: true);
        Anchor(
            report,
            debt,
            "CurrentBorrowingsAndCurrentPortionOfNoncurrentBorrowings",
            ifrsIsWider: false
        );
        Anchor(report, bankLoans, "OtherCurrentFinancialLiabilities", ifrsIsWider: true);
        Block(report, "CurrentLiabilities", trade, debt);
        foreach (
            var (concept, millions) in new[]
            {
                (trade, 639m),
                (debt, 478m),
                (bankLoans, 30m),
                (currentLiabilities, 1_117m),
            }
        )
        {
            Add(report, concept, millions * 1_000_000m, "EUR", balance: true);
        }
        await DbContext.SaveChangesAsync();

        (await LoadDebt(elior)).Should().BeEmpty();
    }
}
