using Equibles.CommonStocks.Data.Models;
using Equibles.Mcp;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Calculations;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Mcp.Captures;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The statement, fact and comparison tools over figures a host calculated: a stored one its
/// <see cref="IFactCalculationReader"/> knows, and those it states with a calculation of their own.
/// </summary>
public sealed class FactCalculationReadersTests : FactCalculationTestBase
{
    private const string WorkedOutFromCalculated =
        "worked out from figures of which at least one is calculated.";

    private const string SubtractedQuarter = "a quarter the filer reports only inside a cumulative";

    private readonly MarkReader _marks = new();

    [Fact]
    public async Task Statement_AStoredCalculatedFigure_ReadsCalculatedAndKeepsItsFiling()
    {
        var issuer = Issuer("ACME");
        var profit = Year(issuer, NetIncome, 55m, Mark);
        Year(issuer, Revenue, 500m);
        var document = Filed(profit);
        await Db.SaveChangesAsync();

        using var captured = McpResultCapture.Begin();
        var answer = await Statements(calculations: _marks)
            .GetFinancialStatement("ACME", "income", 2024, "FY");

        answer
            .Should()
            .Contain(
                "| Net Income | $55,000,000 | USD | Calculated | 2024-01-01 | 2024-12-31 | 10-K | "
                    + $"2025-02-14 | {document.Id} |"
            );
        answer.Should().Contain("| Revenue | $500,000,000 | USD | Reported |");
        answer.Should().Contain($"_Calculated Net Income: {Calculated.Note}_");
        var capture = captured.Get<FinancialStatementCapture>();
        var line = capture.Lines.Single(l => l.Concept == "net-income");
        line.Basis.Should().Be("Calculated");
        line.Fact.Calculation.Should().Be(Calculated);
        line.Fact.DocumentId.Should().Be(document.Id);
        capture.Lines.Single(l => l.Concept == "revenue").Fact.Calculation.Should().BeNull();
        capture.Notes[0].Should().Be(Calculated.CardNote);
    }

    [Fact]
    public async Task Statement_AQuarterWorkedOutFromACalculatedYear_KeepsItsLabelAndSaysSo()
    {
        QuarterlyCompany("ACME", "2024 FullYear");
        await Db.SaveChangesAsync();

        using var captured = McpResultCapture.Begin();
        var answer = await Statements(calculations: _marks)
            .GetFinancialStatement("ACME", "income", 2024, "Q4");

        answer.Should().Contain("| Net Income | $15,400,000 | USD | Derived quarter |");
        answer
            .Should()
            .Contain($"_Net Income: {WorkedOutFromCalculated} {Calculated.Note}_")
            .And.NotContain("Calculated Net Income");
        var capture = captured.Get<FinancialStatementCapture>();
        capture
            .Lines.Single(l => l.Concept == "net-income")
            .Fact.Calculation.Should()
            .BeNull("the quarter itself was subtracted");
        capture.Notes[0].Should().Be(Calculated.CardNote);
    }

    [Theory]
    [InlineData(Mark, Mark, "Calculated from the filing's parts.")]
    [InlineData(
        Mark,
        OtherMark,
        "The host estimates it from the filing's text. Calculated from the filing's parts."
    )]
    public async Task Statement_ASecondHalfOfCalculatedInputs_SaysEachNoteOnce(
        string halfMark,
        string yearMark,
        string cardNote
    )
    {
        HalfYearlyCompany("HALF", halfMark, yearMark);
        await Db.SaveChangesAsync();

        using var captured = McpResultCapture.Begin();
        var answer = await Statements(calculations: _marks)
            .GetFinancialStatement("HALF", "income", 2024, "H2");

        answer.Should().Contain("| Net Income | $55,000,000 | USD | Derived half-year |");
        answer.Split(Calculated.Note).Should().HaveCount(2);
        answer.Split(Estimated.Note).Should().HaveCount(yearMark == OtherMark ? 2 : 1);
        captured.Get<FinancialStatementCapture>().Notes[0].Should().Be(cardNote);
    }

    [Fact]
    public async Task History_ACalculatedYearBesideItsQuarters_MarksEachForWhatItIs()
    {
        QuarterlyCompany("ACME", "2024 FullYear");
        await Db.SaveChangesAsync();

        using var captured = McpResultCapture.Begin();
        var answer = await Facts(calculations: _marks).GetFinancialFact("ACME", "net-income");

        answer
            .Should()
            .Contain(
                "| 2024 | FY | $55,000,000 (calculated) | USD | 10-K | 2025-02-14 | ACME-2025-02-14 |"
            )
            .And.Contain("| 2024 | Q4 | $15,400,000 (derived) | USD |  |")
            .And.Contain("| 2023 | FY | $50,000,000 | USD |")
            .And.Contain(SubtractedQuarter)
            .And.Contain($"_(calculated): {Calculated.Note}_")
            .And.Contain($"_FY2024 Q4: {WorkedOutFromCalculated} {Calculated.Note}_");
        var capture = captured.Get<FinancialFactHistoryCapture>();
        capture
            .Rows.Where(row => row.FiscalYear == 2024)
            .Select(row => (row.Period, row.Derived, Calculated: row.Calculation != null))
            .Should()
            .Equal(
                (SecFiscalPeriod.FullYear, false, true),
                (SecFiscalPeriod.Q4, true, false),
                (SecFiscalPeriod.Q3, true, false),
                (SecFiscalPeriod.Q2, true, false),
                (SecFiscalPeriod.Q1, false, false)
            );
        capture.Notes[0].Should().Be(Calculated.CardNote);
    }

    [Fact]
    public async Task History_AsOriginallyReported_KeepsACalculatedRowMarkedAndQualifiesTheHeading()
    {
        QuarterlyCompany("ACME", "2024 FullYear");
        await Db.SaveChangesAsync();
        var facts = Facts(calculations: _marks);

        var both = await facts.GetFinancialFact("ACME", "net-income", asOriginallyReported: true);
        var reportedOnly = await facts.GetFinancialFact(
            "ACME",
            "net-income",
            toDate: "2023-12-31",
            asOriginallyReported: true
        );

        both.Should().Contain("— as originally reported, except rows marked calculated:");
        both.Should().Contain("| 2024 | FY | $55,000,000 (calculated) |");
        reportedOnly.Should().Contain("— as originally reported:").And.NotContain("alculated");
    }

    // A card keeps two notes and both answers bring more of their own.
    [Fact]
    public async Task Cards_ThatAlreadyHoldTheirMostNotes_LeadWithTheCalculation()
    {
        var issuer = QuarterlyCompany("ACME", "2024 FullYear");
        // Newer than the year, and a six-month total no quarterly statement shows: the statement says it passed it.
        Fact(
            issuer,
            Revenue,
            220m,
            "2025-01-01",
            "2025-06-30",
            SecFiscalPeriod.Q2,
            "2025-08-08",
            DocumentType.TenQ
        );
        // Another line running on for years: the history says its own may have stopped being tagged.
        Fact(
            issuer,
            new FinancialConcept
            {
                Taxonomy = FactTaxonomy.UsGaap,
                Tag = "Assets",
                Label = "Assets",
            },
            900m,
            "2026-12-31",
            "2026-12-31",
            SecFiscalPeriod.FullYear,
            "2027-02-14",
            DocumentType.TenK
        );
        await Db.SaveChangesAsync();

        foreach (var marks in new MarkReader[] { null, _marks })
        {
            using var captured = McpResultCapture.Begin();
            await Statements(calculations: marks).GetFinancialStatement("ACME");
            var statement = captured.Get<FinancialStatementCapture>();
            statement.Period.Should().Be(SecFiscalPeriod.FullYear);
            statement.Notes.Should().HaveCountGreaterThan(1);
            statement.Notes[0].Should().StartWith(marks == null ? "FY2025 Q2" : "Calculated");

            await Facts(calculations: marks).GetFinancialFact("ACME", "net-income", maxResults: 2);
            var history = captured.Get<FinancialFactHistoryCapture>();
            history.Notes.Should().HaveCountGreaterThan(1);
            history.Notes[0].Should().StartWith(marks == null ? "Recent rows" : "Calculated");
        }
    }

    [Fact]
    public async Task Comparison_ACalculatedFigure_IsMarkedAndNamed()
    {
        QuarterlyCompany("ACME", "2024 FullYear");
        HalfYearlyCompany("HALF");
        await Db.SaveChangesAsync();

        using var captured = McpResultCapture.Begin();
        var answer = await Facts(calculations: _marks)
            .CompareFinancialFact(["ACME", "HALF"], "net-income", 2024);

        answer
            .Should()
            .Contain(
                "| ACME | ACME Company | $55,000,000 (calculated) | USD | 2024-12-31 | 10-K | 2025-02-14 |"
            )
            .And.Contain("| HALF | HALF Company | $100,000,000 | USD |")
            .And.Contain($"_(calculated) ACME: {Calculated.Note}_");
        var capture = captured.Get<FinancialFactComparisonCapture>();
        capture
            .Rows.Select(row => row.Fact.Calculation)
            .Should()
            .Equal(Calculated, (FactCalculation)null);
        capture.Notes[0].Should().Be(Calculated.CardNote);
    }

    [Fact]
    public async Task AnnualHost_AYearItCalculated_ReadsCalculatedInEveryTool()
    {
        var issuer = QuarterlyCompany("ACME");
        await Db.SaveChangesAsync();
        var host = new AnnualHost(issuer.Id, Year(2024, 54m) with { Calculation = Estimated });

        (await Facts(host).GetFinancialFact("ACME", "net-income"))
            .Should()
            .Contain("| 2024 | FY | $54,000,000 (calculated) |")
            .And.Contain($"_(calculated): {Estimated.Note}_");
        (await Facts(host).CompareFinancialFact(["ACME"], "net-income", 2024))
            .Should()
            .Contain("$54,000,000 (calculated)");
        (await Statements(host).GetFinancialStatement("ACME", "income", 2024, "FY"))
            .Should()
            .Contain("| Net Income | $54,000,000 | USD | Calculated |");
    }

    // The statement shows the year as its own report states it, the other tools as the later report does.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnnualHost_AYearInItsOwnReport_CarriesItsOwnCalculation(bool ownIsCalculated)
    {
        var issuer = QuarterlyCompany("ACME");
        await Db.SaveChangesAsync();
        var host = new AnnualHost(
            issuer.Id,
            Year(2024, 54m, DocumentType.TenK) with
            {
                Calculation = ownIsCalculated ? null : Calculated,
                InOwnReport = Year(2024, 53m, DocumentType.TenK) with
                {
                    Calculation = ownIsCalculated ? Calculated : null,
                },
            }
        );

        (await Statements(host).GetFinancialStatement("ACME", "income", 2024, "FY"))
            .Should()
            .Contain(
                $"| Net Income | $53,000,000 | USD | {(ownIsCalculated ? "Calculated" : "Reported")} |"
            );
        (await Facts(host).GetFinancialFact("ACME", "net-income", fiscalPeriod: "FY"))
            .Should()
            .Contain($"| 2024 | FY | $54,000,000{(ownIsCalculated ? "" : " (calculated)")} |");
    }

    [Fact]
    public async Task AnnualHost_AReportedYearInPlaceOfACalculatedOne_GainsNoNote()
    {
        var issuer = QuarterlyCompany("ACME", "2024 FullYear");
        await Db.SaveChangesAsync();
        // The same amount for the same dates as the stored figure it replaces.
        var host = new AnnualHost(issuer.Id, Year(2024, 55m, DocumentType.TenK));

        var history = await Facts(host, calculations: _marks)
            .GetFinancialFact("ACME", "net-income", fiscalPeriod: "FY");
        var comparison = await Facts(host, calculations: _marks)
            .CompareFinancialFact(["ACME"], "net-income", 2024);
        var statement = await Statements(host, _marks)
            .GetFinancialStatement("ACME", "income", 2024, "FY");

        foreach (var answer in new[] { history, comparison, statement })
            answer.Should().Contain("$55,000,000").And.NotContain("alculated");
    }

    // A second half is worked out from the year shown, here one a host states and no filing does.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnnualHost_ASecondHalfOfItsYear_IsDescribedOnlyWhereTheYearIs(
        bool yearIsDescribed
    )
    {
        var issuer = HalfYearlyCompany("HALF", halfMark: Mark);
        await Db.SaveChangesAsync();
        var host = new AnnualHost(
            issuer.Id,
            Year(2024, 100m) with
            {
                Calculation = yearIsDescribed ? Estimated : null,
            }
        );

        using var captured = McpResultCapture.Begin();
        var answer = await Facts(host, calculations: _marks)
            .GetFinancialFact("HALF", "net-income", fiscalPeriod: "H2");

        answer.Should().Contain("| 2024 | H2 | $55,000,000 (derived) |");
        captured
            .Get<FinancialFactHistoryCapture>()
            .Notes[0]
            .Should()
            .Be(
                yearIsDescribed
                    ? $"{Estimated.Note} {Calculated.CardNote}"
                    : "A half-year with no form is its fiscal year less the first half."
            );
        if (!yearIsDescribed)
            answer.Should().NotContain("alculated");
    }

    [Fact]
    public async Task NetIncomeHost_ACalculatedYearAndASubtractedQuarter_AreToldApart()
    {
        var issuer = QuarterlyCompany("ACME");
        var year = HostFact(issuer, SecFiscalPeriod.FullYear, 54m, DocumentType.TenK);
        var fourth = HostFact(issuer, SecFiscalPeriod.Q4, 15m, null);
        var document = Filed(year);
        await Db.SaveChangesAsync();
        var facts = Facts(
            netIncome: new NetIncomeHost(
                new NetIncomeReading(
                    [year, fourth],
                    HostConcepts,
                    new HashSet<FinancialFact> { fourth }
                )
                {
                    Calculations = new Dictionary<FinancialFact, FactCalculation>
                    {
                        [year] = Calculated,
                        [fourth] = Calculated,
                    },
                }
            )
        );

        var annual = await facts.GetFinancialFact("ACME", "net-income", fiscalPeriod: "FY");
        var both = await facts.GetFinancialFact("ACME", "net-income");

        annual
            .Should()
            .Contain("$54,000,000 (calculated) | USD | 10-K |")
            .And.Contain($"| {document.Id} |")
            .And.NotContain(SubtractedQuarter);
        both.Should()
            .Contain("| 2024 | Q4 | $15,000,000 (derived) | USD |  |")
            .And.Contain(SubtractedQuarter)
            .And.Contain($"_FY2024 Q4: {WorkedOutFromCalculated} {Calculated.Note}_");
    }

    // The note explains the figure; only the host's own list keeps it out of a comparison.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NetIncomeHost_ACalculatedYear_IsComparedUnlessWithheld(bool withheld)
    {
        var issuer = QuarterlyCompany("ACME");
        await Db.SaveChangesAsync();
        var year = HostFact(issuer, SecFiscalPeriod.FullYear, 54m, DocumentType.TenK);
        var reading = new NetIncomeReading([year], HostConcepts, new HashSet<FinancialFact>())
        {
            Calculations = new Dictionary<FinancialFact, FactCalculation> { [year] = Calculated },
            WithheldFromComparison = new HashSet<FinancialFact>(withheld ? [year] : []),
        };
        var facts = Facts(netIncome: new NetIncomeHost(reading));

        var comparison = await facts.CompareFinancialFact(["ACME"], "net-income", 2024);

        if (withheld)
            comparison.Should().Contain("Skipped: ACME (no data).").And.NotContain("54,000,000");
        else
            comparison.Should().Contain("$54,000,000 (calculated)").And.NotContain("Skipped");
        (await facts.GetFinancialFact("ACME", "net-income"))
            .Should()
            .Contain("$54,000,000 (calculated)", "the history shows a withheld figure either way");
    }

    private FinancialFact Year(
        EquityIssuer issuer,
        FinancialConcept concept,
        decimal millions,
        string frame = null
    ) =>
        Fact(
            issuer,
            concept,
            millions,
            "2024-01-01",
            "2024-12-31",
            SecFiscalPeriod.FullYear,
            "2025-02-14",
            DocumentType.TenK,
            frame
        );
}
