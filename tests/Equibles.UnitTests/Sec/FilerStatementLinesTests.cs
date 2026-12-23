using Equibles.Integrations.Sec.Models.Responses;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Newtonsoft.Json;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// A digital-asset custodian's quarter ended 2026-09-30 as it filed it: the income statement of
/// its 10-Q and the facts SEC Company Facts served for it on 2026-12-07. Its costs are lines no
/// operating-company template holds, one of them a concept of its own taxonomy.
/// </summary>
public class FilerStatementLinesTests
{
    private const string StakingFeesTag = "btgo:CryptoAssetStakingFeesExpense";
    private static readonly DateOnly QuarterStart = new(2026, 7, 1);
    private static readonly DateOnly QuarterEnd = new(2026, 9, 30);

    private static readonly IReadOnlyList<StatementLine> Template = FinancialStatementConcepts.For(
        FinancialStatementType.IncomeStatement
    );

    [Fact]
    public void Merge_AddsTheFaceRowsTheTemplateLacks_WhereTheFilerStatesThem()
    {
        var merged = FilerStatementLines.Merge(Template, Payload());

        merged
            .Where(FilerStatementLines.IsFilerLine)
            .Select(line => (line.Label, line.Taxonomy, line.Tag))
            .Should()
            .Equal(
                (
                    "Digital assets sales cost",
                    FactTaxonomy.UsGaap,
                    "CryptoAssetRealizedLossOperating"
                ),
                ("Staking fees", FactTaxonomy.Custom, StakingFeesTag),
                ("Stablecoin sponsor fees", FactTaxonomy.UsGaap, "SponsorFees"),
                ("Compensation and benefits", FactTaxonomy.UsGaap, "LaborAndRelatedExpense"),
                (
                    "Depreciation and amortization",
                    FactTaxonomy.UsGaap,
                    "DepreciationAndAmortization"
                ),
                (
                    "Net change in unrealized appreciation (loss) on digital assets",
                    FactTaxonomy.UsGaap,
                    "CryptoAssetUnrealizedGainLossNonoperating"
                ),
                (
                    "Gain (loss) on disposal of digital assets",
                    FactTaxonomy.UsGaap,
                    "CryptoAssetRealizedGainLossNonoperating"
                ),
                (
                    "Net income (loss) attributable to common stockholders, of which:",
                    FactTaxonomy.UsGaap,
                    "NetIncomeLossAvailableToCommonStockholdersBasic"
                )
            );
        merged.Where(line => !FilerStatementLines.IsFilerLine(line)).Should().Equal(Template);
        var labels = merged.Select(line => line.Label).ToList();
        new[]
        {
            "Revenue",
            "Digital assets sales cost",
            "Compensation and benefits",
            "General & Administrative",
            "Depreciation and amortization",
            "Total Operating Expenses",
            "Operating Income",
            "Net change in unrealized appreciation (loss) on digital assets",
            "Gain (loss) on disposal of digital assets",
        }
            .Select(label => labels.IndexOf(label))
            .Should()
            .BeInAscendingOrder()
            .And.NotContain(-1);
    }

    [Fact]
    public void Merge_LeavesTheLinesUnchanged_WhenTheyCoverEveryFaceRow()
    {
        var covered = new ReportedStatementPayload
        {
            Rows =
            [
                Row("Revenues", "Revenues", 100m),
                Row("Net income", "NetIncomeLoss", 10m),
                // A share class's own row is no consolidated line.
                new ReportedStatementRow
                {
                    Label = "Class A profit",
                    Taxonomy = "us-gaap",
                    Concept = "UndistributedEarningsLossAllocatedToParticipatingSecuritiesBasic",
                    PresentationContext = "defref_us-gaap_StatementClassOfStockAxis=A",
                    Values = [4m],
                },
            ],
        };

        FilerStatementLines.Merge(Template, covered).Should().BeSameAs(Template);
    }

    [Fact]
    public void FilerLines_ReadTheFilersFacts_SoItsExpensesAddUpToTheTotalItStates()
    {
        var payload = Payload();
        var merged = FilerStatementLines.Merge(Template, payload);
        var conceptIdByKey = merged
            .SelectMany(line => line.Concepts)
            .Select(concept => (concept.Taxonomy, concept.Tag))
            .Distinct()
            .ToDictionary(key => key, _ => Guid.NewGuid());
        var facts = Facts(conceptIdByKey);
        var templateIds = Template
            .SelectMany(line => line.Concepts)
            .Select(concept => conceptIdByKey[(concept.Taxonomy, concept.Tag)])
            .ToHashSet();

        // The statement's own lines, picked as every statement surface picks them.
        var quarter = StatementQuarterDerivation
            .AppendDerived(
                facts
                    .Where(fact =>
                        fact.FiscalYear == 2026 && templateIds.Contains(fact.FinancialConceptId)
                    )
                    .ToList()
            )
            .Where(fact => fact.FiscalPeriod == SecFiscalPeriod.Q3)
            .ToList();
        var shown = StatementLineFacts.PickCurrentlyReportedByConcept(
            StatementLineFacts.AnchorToLatestPeriodEnd(quarter, SecFiscalPeriod.Q3, []),
            SecFiscalPeriod.Q3
        );
        var filerFacts = FilerStatementLines.PickFacts(
            facts.Where(fact => !templateIds.Contains(fact.FinancialConceptId)),
            shown.Values,
            SecFiscalPeriod.Q3
        );
        var statement = shown.Concat(filerFacts).ToDictionary(pair => pair.Key, pair => pair.Value);

        // Every row the filer states between its "Expenses" header and "Total expenses".
        var expenses = payload
            .Rows.SkipWhile(row => row.Concept != "OperatingExpensesAbstract")
            .Skip(1)
            .TakeWhile(row => row.Concept != "OperatingExpenses")
            .Select(row =>
                StatementLineFacts.PickFact(
                    merged.First(line => line.Concepts.Any(concept => TagOf(row) == concept.Tag)),
                    conceptIdByKey,
                    statement
                )
            )
            .ToList();
        var total = StatementLineFacts.PickFact(
            merged.Single(line => line.Alias == "operating-expenses"),
            conceptIdByKey,
            statement
        );

        expenses.Should().HaveCount(8).And.NotContainNulls();
        expenses
            .Should()
            .OnlyContain(fact => fact.PeriodStart == QuarterStart && fact.PeriodEnd == QuarterEnd);
        total.Value.Should().Be(2_871_100_000m);
        expenses.Sum(fact => fact.Value).Should().Be(total.Value);
    }

    [Fact]
    public void PickFacts_NeverFillsALineFromAnotherSpanOrADimension()
    {
        var conceptId = Guid.NewGuid();
        var shown = new[] { Fact(Guid.NewGuid(), QuarterStart, QuarterEnd, 1m) };

        var picked = FilerStatementLines.PickFacts(
            [
                // The nine months to the same date.
                Fact(conceptId, new DateOnly(2026, 1, 1), QuarterEnd, 9m),
                // The quarter, for one segment.
                Fact(conceptId, QuarterStart, QuarterEnd, 3m, dimensionsKey: "segment"),
            ],
            shown,
            SecFiscalPeriod.Q3
        );

        picked.Should().BeEmpty();
    }

    [Fact]
    public void PickFacts_DropsAMoneyFigureAStatementLineAlreadyShows()
    {
        var repeated = Guid.NewGuid();
        var distinct = Guid.NewGuid();
        var zero = Guid.NewGuid();
        var shown = new[]
        {
            Fact(Guid.NewGuid(), QuarterStart, QuarterEnd, 44_084_000m),
            Fact(Guid.NewGuid(), QuarterStart, QuarterEnd, 0m),
        };

        var picked = FilerStatementLines.PickFacts(
            [
                // Net income attributable to common stockholders, equal to net income.
                Fact(repeated, QuarterStart, QuarterEnd, 44_084_000m),
                Fact(distinct, QuarterStart, QuarterEnd, 64_194_000m),
                // A zero says nothing about being the same figure.
                Fact(zero, QuarterStart, QuarterEnd, 0m),
            ],
            shown,
            SecFiscalPeriod.Q3
        );

        picked.Keys.Should().BeEquivalentTo([distinct, zero]);
    }

    private static string TagOf(ReportedStatementRow row) =>
        row.Taxonomy == "us-gaap" ? row.Concept : $"{row.Taxonomy}:{row.Concept}";

    private static ReportedStatementRow Row(string label, string concept, decimal value) =>
        new()
        {
            Label = label,
            Taxonomy = "us-gaap",
            Concept = concept,
            Values = [value],
        };

    private static ReportedStatementPayload Payload() =>
        JsonConvert.DeserializeObject<ReportedStatementPayload>(
            Fixture("reported-income-statement-bitgo-10q-0001740604-26-000069.json")
        );

    // Company Facts never carries a concept of the filer's own taxonomy, so the staking fees are
    // the figure its 10-Q tags, as the filing's own XBRL states it.
    private static List<FinancialFact> Facts(
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey
    ) =>
        JsonConvert
            .DeserializeObject<CompanyFactsResponse>(
                Fixture("companyfacts-bitgo-first-year-quarters.json")
            )
            .Facts["us-gaap"]
            .Where(concept => conceptIdByKey.ContainsKey((FactTaxonomy.UsGaap, concept.Key)))
            .SelectMany(concept =>
                concept
                    .Value.Units["USD"]
                    .Where(value => value.Start != null)
                    .Select(value =>
                        Fact(
                            conceptIdByKey[(FactTaxonomy.UsGaap, concept.Key)],
                            value.Start.Value,
                            value.End,
                            value.Val,
                            filed: value.Filed
                        )
                    )
            )
            .Append(
                Fact(
                    conceptIdByKey[(FactTaxonomy.Custom, StakingFeesTag)],
                    QuarterStart,
                    QuarterEnd,
                    64_194_000m
                )
            )
            .ToList();

    private static FinancialFact Fact(
        Guid conceptId,
        DateOnly start,
        DateOnly end,
        decimal value,
        string dimensionsKey = "",
        DateOnly? filed = null
    ) =>
        new()
        {
            FinancialConceptId = conceptId,
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = start,
            PeriodEnd = end,
            Value = value,
            FiscalYear = end.Year,
            FiscalPeriod = end.Month switch
            {
                3 => SecFiscalPeriod.Q1,
                6 => SecFiscalPeriod.Q2,
                9 => SecFiscalPeriod.Q3,
                _ => SecFiscalPeriod.FullYear,
            },
            Form = DocumentType.TenQ,
            FiledDate = filed ?? new DateOnly(2026, 11, 9),
            AccessionNumber = "0001740604-26-000069",
            DimensionsKey = dimensionsKey,
        };

    private static string Fixture(string name) =>
        System.IO.File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Sec", "Fixtures", name));
}
