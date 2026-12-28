using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data.Models;
using Equibles.Mcp;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.BusinessLogic.NotedFigures;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Mcp.Captures;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The statement, fact and comparison tools for a host that holds figures outside its facts: shown, marked, where
/// nothing else fills the period, and read by nothing that is worked out.
/// </summary>
public sealed class NotedFigureToolsTests : NotedFigureTestBase
{
    private const string StatementNote = $"\n_{Basis} Net Income: {Note}_\n";

    [Fact]
    public async Task Statement_ALineNoFactFills_ShowsTheNotedFigureWithItsFilingAndNote()
    {
        YearlyCompany();
        var filing = Filed(
            Db.ChangeTracker.Entries<FinancialFact>()
                .Select(entry => entry.Entity)
                .Single(fact =>
                    ReferenceEquals(fact.FinancialConcept, Revenue) && fact.FiscalYear == 2024
                )
        );
        await Db.SaveChangesAsync();
        var figure = Noted(NetIncome) with { DocumentId = filing.Id };

        var without = await Statement(null);
        var with = await Statement(new NotedHost(figure));

        without.Text.Should().NotContain("Net Income");
        with.Text.Should()
            .Contain(
                $"| Net Income | $77,000,000 | USD | {Basis} | 2024-01-01 | 2024-12-31 | 10-K | 2025-02-14 | {filing.Id} |"
            )
            .And.Contain(StatementNote);
        with.Text.Split(Note).Should().HaveCount(2, "one note serves every line it is about");
        with.WithoutNoted.Should().Be(without.Text, "nothing else on the statement may move");
        with.Capture.Notes.Should().Equal([CardNote, .. without.Capture.Notes]);
        var line = with.Capture.Lines.Single(l => l.Fact.Noted != null);
        (line.Concept, line.Basis, line.Fact.Value, line.Fact.DocumentId)
            .Should()
            .Be(("net-income", Basis, 77_000_000m, filing.Id));
        line.Fact.Noted.Should().BeSameAs(figure);
        with.Capture.Lines.Where(l => l != line).Should().Equal(without.Capture.Lines);
    }

    [Fact]
    public async Task History_APeriodNoFactFills_ShowsTheNotedFigureApartFromTheSeries()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();

        var without = await History(null);
        var with = await History(new NotedHost(Noted(NetIncome)));

        with.Text.Should()
            .Contain(
                $"| 2024-01-01 | 2024-12-31 | 2024 | FY | $77,000,000 {Marker} | USD | 10-K | 2025-02-14 | ACME-2025-02-14 |"
            )
            .And.Contain($"\n_{Marker} FY2024: {Note}_\n");
        with.WithoutNoted.Should().Be(without.Text);
        with.Capture.Rows.Should()
            .Equal(without.Capture.Rows, "a change or a sum is worked out from these");
        var row = with.Capture.NotedRows.Should().ContainSingle().Subject;
        (row.FiscalYear, row.Period, row.Value, row.Noted?.Marker, row.YearChangeRefusal)
            .Should()
            .Be((2024, SecFiscalPeriod.FullYear, 77_000_000m, Marker, null));
        with.Capture.TotalPeriods.Should().Be(without.Capture.TotalPeriods + 1);
        with.Capture.Notes.Should().Equal([CardNote, .. without.Capture.Notes]);
        without.Capture.NotedRows.Should().BeEmpty();
    }

    [Theory]
    [InlineData("a stored fact")]
    [InlineData("a derived quarter")]
    [InlineData("a derived second half")]
    [InlineData("a figure the host states")]
    public async Task APeriodSomethingElseFills_DoesNotShowTheNotedFigure(string filledBy)
    {
        var (issuer, period, start, end) = (
            Issuer("OTHER"),
            SecFiscalPeriod.FullYear,
            "01-01",
            "12-31"
        );
        IAnnualFinancialFactsReader annual = null;
        switch (filledBy)
        {
            case "a derived quarter":
                QuarterlyCompany("ACME");
                (period, start, end) = (SecFiscalPeriod.Q2, "04-01", "06-30");
                break;
            case "a derived second half":
                HalfYearlyCompany("ACME");
                (period, start) = (SecFiscalPeriod.H2, "07-01");
                break;
            case "a stored fact":
                YearOf(YearlyCompany(), NetIncome, 2024, 55m);
                break;
            default:
                issuer = YearlyCompany();
                annual = new AnnualHost(issuer.Id, Year(2024, 55m, DocumentType.TenK));
                break;
        }
        await Db.SaveChangesAsync();
        var noted = new NotedHost(Noted(NetIncome, 77m, period, "2024-" + start, "2024-" + end));

        var answers = new List<(string Text, IReadOnlyList<string> Notes)>();
        foreach (var source in new[] { null, noted })
        {
            using var captured = McpResultCapture.Begin();
            var statement = await Statements(annual, noted: source)
                .GetFinancialStatement(
                    "ACME",
                    "income",
                    2024,
                    period == SecFiscalPeriod.FullYear ? "FY" : period.ToString()
                );
            statement.Should().Contain("| Net Income |").And.NotContain("77,000,000");
            answers.Add((statement, captured.Get<FinancialStatementCapture>().Notes));
            var history = await Facts(annual, noted: source).GetFinancialFact("ACME", "net-income");
            answers.Add((history, captured.Get<FinancialFactHistoryCapture>().Notes));
        }

        noted.Asked.Should().Be(2);
        answers[2].Text.Should().Be(answers[0].Text);
        answers[2].Notes.Should().Equal(answers[0].Notes);
        answers[3].Text.Should().Be(answers[1].Text);
        answers[3].Notes.Should().Equal(answers[1].Notes);
    }

    // The fourth quarter needs the year and the second half needs it too: a noted year leaves both unworked, and a
    // noted running total never stands for a filed one.
    [Theory]
    [InlineData(true, "Q4")]
    [InlineData(false, "H2")]
    public async Task APeriodThatNeedsTheNotedYear_IsNotWorkedOutFromIt(
        bool quarterly,
        string derived
    )
    {
        if (quarterly)
            QuarterlyCompany("ACME");
        else
            HalfYearlyCompany("ACME");
        Drop(NetIncome, SecFiscalPeriod.FullYear);
        await Db.SaveChangesAsync();
        var noted = new NotedHost(Noted(NetIncome));

        var history = await History(noted);
        var before = await History(null);
        history.Text.Should().Contain($"$77,000,000 {Marker}");
        history.WithoutNoted.Should().Be(before.Text);
        history.Capture.Rows.Should().Equal(before.Capture.Rows);
        history
            .Capture.Rows.Should()
            .NotContain(row => row.FiscalYear == 2024 && row.Period.ToString() == derived);

        var statement = await Statement(noted, period: derived);
        statement.Text.Should().Be((await Statement(null, period: derived)).Text);
        statement.Text.Should().Contain("| Revenue |").And.NotContain("| Net Income |");
    }

    [Fact]
    public async Task ATotalOfParts_IsNotSummedWithANotedPart()
    {
        // A bank states no revenue: the tools add its two income lines, of which one is only noted here.
        var bank = Issuer("ACME");
        var interest = Concept("InterestIncomeExpenseNet");
        var other = Concept("NoninterestIncome");
        YearOf(bank, interest, 2023, 90m);
        YearOf(bank, other, 2023, 40m);
        YearOf(bank, other, 2024, 40m);
        await Db.SaveChangesAsync();
        var noted = new NotedHost(Noted(interest));

        var statement = await Statement(noted);
        statement.Text.Should().Contain("| Net Interest Income | $77,000,000 |");
        statement.Text.Should().NotContain("| Revenue |");
        statement.WithoutNoted.Should().Be((await Statement(null)).Text);
    }

    [Fact]
    public async Task History_AsOriginallyReported_SelectsTheFactsItSelectsWithoutTheNotedOnes()
    {
        var issuer = YearlyCompany();
        // The year as a later report restates it: originally reported, the first one stands.
        Fact(
            issuer,
            NetIncome,
            48m,
            "2023-01-01",
            "2023-12-31",
            SecFiscalPeriod.FullYear,
            "2025-02-14",
            DocumentType.TenK
        );
        await Db.SaveChangesAsync();
        // Filed before every fact, about a year they fill, and twice about the year they do not.
        var noted = new NotedHost(
            Noted(NetIncome, 1m, start: "2023-01-01", end: "2023-12-31") with
            {
                FiledDate = new DateOnly(2024, 1, 5),
            },
            Noted(NetIncome, 70m),
            Noted(NetIncome, 71m) with
            {
                FiledDate = new DateOnly(2026, 2, 13),
                AccessionNumber = "ACME-2026-02-13",
            }
        );

        var original = await History(noted, asOriginallyReported: true);
        var latest = await History(noted);

        original
            .Text.Should()
            .Contain("| 2023 | FY | $50,000,000 | USD |")
            .And.Contain($"$70,000,000 {Marker}")
            .And.NotContain("$71,000,000")
            .And.Contain("— earliest available filings:");
        original.WithoutNoted.Should().Be((await History(null, asOriginallyReported: true)).Text);
        latest
            .Text.Should()
            .Contain("| 2023 | FY | $48,000,000 | USD |")
            .And.Contain($"$71,000,000 {Marker}")
            .And.NotContain("$70,000,000");
        latest.WithoutNoted.Should().Be((await History(null)).Text);
    }

    [Theory]
    [InlineData("fiscal")]
    [InlineData("calendar")]
    public async Task Comparison_NeverAsksTheSource(string basis)
    {
        YearlyCompany();
        QuarterlyCompany("PEER");
        await Db.SaveChangesAsync();
        var noted = new NotedHost(Noted(NetIncome));

        var answers = new List<(string Text, FinancialFactComparisonCapture Capture)>();
        foreach (var source in new[] { null, noted })
        {
            using var captured = McpResultCapture.Begin();
            answers.Add(
                (
                    await Facts(noted: source)
                        .CompareFinancialFact(["ACME", "PEER"], "net-income", 2024, basis: basis),
                    captured.Get<FinancialFactComparisonCapture>()
                )
            );
        }

        noted.Asked.Should().Be(0);
        answers[1].Text.Should().Be(answers[0].Text).And.Contain("ACME (no data)");
        answers[1].Capture.Rows.Should().Equal(answers[0].Capture.Rows);
        answers[1].Capture.Notes.Should().Equal(answers[0].Capture.Notes);
    }

    // A card keeps two notes, and each answer here already brings more than that.
    [Fact]
    public async Task Cards_ThatAlreadyHoldTheirMostNotes_LeadWithTheNotedFigure()
    {
        var issuer = YearlyCompany();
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
        Balance(issuer, Assets, 2027, 900m);
        Fact(
            issuer,
            Concept("IncomeTaxExpenseBenefit"),
            9m,
            "2024-01-01",
            "2024-12-31",
            SecFiscalPeriod.FullYear,
            "2025-02-14",
            DocumentType.TenK,
            Mark
        );
        await Db.SaveChangesAsync();
        var noted = new NotedHost(Noted(NetIncome));

        using var captured = McpResultCapture.Begin();
        await Statements(calculations: new MarkReader(), noted: noted)
            .GetFinancialStatement("ACME");
        var statement = captured.Get<FinancialStatementCapture>();
        statement.FiscalYear.Should().Be(2024);
        statement.Notes.Should().HaveCountGreaterThan(3);
        statement.Notes[0].Should().Be(CardNote);
        statement.Notes[1].Should().Be(Calculated.CardNote);
        statement.Notes[2].Should().StartWith("FY2025 Q2");

        var history = await History(noted, maxResults: 2);
        history.Capture.Notes.Should().HaveCountGreaterThan(2);
        history.Capture.Notes[0].Should().Be(CardNote);
        history.Capture.Notes[1].Should().StartWith("Recent rows");
    }

    [Theory]
    [InlineData("cashflow", "Operating Cash Flow")]
    [InlineData("balance", "Total Liabilities")]
    public async Task Statement_CashFlowAndBalanceSheet_ShowTheNotedFigure(
        string statement,
        string label
    )
    {
        YearlyCompany();
        // One of the statement's lines it shares with the income statement, which alone is no cash flow statement.
        YearOf(Db.ChangeTracker.Entries<EquityIssuer>().Single().Entity, NetIncome, 2024, 55m);
        await Db.SaveChangesAsync();
        var figure =
            statement == "balance"
                ? Noted(Liabilities, start: "2024-12-31")
                : Noted(OperatingCashFlow);

        var before = await Statement(null, statement);
        var with = await Statement(new NotedHost(figure), statement);

        before.Text.Should().NotContain($"| {label} |");
        with.Text.Should().Contain($"| {label} | $77,000,000 | USD | {Basis} |");
        if (statement == "balance")
            with.WithoutNoted.Should().Be(before.Text);
        else
        {
            before.Text.Should().StartWith("No cash flow figures are held for ACME");
            with.Text.Should().Contain("| Net Income | $55,000,000 | USD | Reported |");
        }
    }

    // A period that only the host's figures state would otherwise be passed over in silence for an older one.
    [Fact]
    public async Task APeriodWithNoFact_IsStillOffered()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var noted = new NotedHost(
            Noted(NetIncome, 77m, start: "2025-01-01", end: "2025-12-31") with
            {
                FiledDate = new DateOnly(2026, 2, 13),
            }
        );

        var statement = await Statement(noted, year: null, period: null);
        statement.Capture.FiscalYear.Should().Be(2025);
        statement.Capture.Lines.Should().ContainSingle().Which.Fact.Noted.Should().NotBeNull();
        (await Statement(null, year: null, period: null)).Capture.FiscalYear.Should().Be(2024);

        // What the host states for that year fills its line, though no fact dates the statement.
        using var captured = McpResultCapture.Begin();
        var issuer = Db.ChangeTracker.Entries<EquityIssuer>().Single().Entity;
        await Statements(
                new AnnualHost(issuer.Id, Year(2025, 55m, DocumentType.TenK)),
                noted: noted
            )
            .GetFinancialStatement("ACME", "income", 2025, "FY");
        captured
            .Get<FinancialStatementCapture>()
            .Lines.Select(line => (line.Basis, line.Fact.Value))
            .Should()
            .Equal(("Reported", 55_000_000m));
    }

    [Fact]
    public async Task AnIssuerWithNoFactAtAll_ShowsItsNotedFigures()
    {
        Issuer("ACME");
        await Db.SaveChangesAsync();
        var noted = new NotedHost(Noted(NetIncome));

        (await Statement(noted)).Text.Should().Contain($"| $77,000,000 | USD | {Basis} |");
        var history = await History(noted);
        history.Text.Should().Contain($"$77,000,000 {Marker}");
        history.Capture.Rows.Should().BeEmpty();
        // Filters that cut the only figure say it is there, not that the company tags no such line.
        (await History(noted, fiscalPeriod: "Q1"))
            .Text.Should()
            .Contain("Rows on record for 'net-income' have period ends from 2024-12-31");
        (await History(null)).Text.Should().Contain("No 'net-income' data has been ingested");
    }

    [Fact]
    public async Task Statement_AsOfAPastDay_ShowsOnlyWhatWasFiledByThen()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var noted = new NotedHost(
            Noted(NetIncome, 77m, start: "2023-01-01", end: "2023-12-31") with
            {
                FiledDate = new DateOnly(2024, 6, 1),
                Concept = new(
                    Concept("IncomeTaxExpenseBenefit").Taxonomy,
                    "IncomeTaxExpenseBenefit"
                ),
            }
        );

        (await Statement(noted, year: 2023, asOf: "2024-05-31"))
            .Text.Should()
            .Be((await Statement(null, year: 2023, asOf: "2024-05-31")).Text);
        (await Statement(noted, year: 2023, asOf: "2024-06-01")).Text.Should().Contain(Basis);
    }

    // A running total, a figure of another day and one under a concept nobody asked for have no cell to fill.
    [Theory]
    [InlineData("2024-01-01", "2024-06-30", SecFiscalPeriod.Q2, "NetIncomeLoss")]
    [InlineData("2024-01-01", "2024-12-30", SecFiscalPeriod.Q4, "NetIncomeLoss")]
    [InlineData("2024-01-01", "2024-12-31", SecFiscalPeriod.FullYear, "SomethingElse")]
    public async Task AFigureThatMeasuresNoShownPeriod_IsLeftOut(
        string start,
        string end,
        SecFiscalPeriod period,
        string tag
    )
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var noted = new NotedHost(Noted(Concept(tag), 77m, period, start, end));

        (await Statement(noted)).Text.Should().Be((await Statement(null)).Text);
        (await History(noted)).Text.Should().Be((await History(null)).Text);
    }

    [Fact]
    public async Task History_FiltersAndLimit_CountTheNotedRows()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var noted = new NotedHost(Noted(NetIncome));

        var cut = await History(noted, maxResults: 1);
        cut.Capture.Rows.Should().BeEmpty();
        cut.Capture.NotedRows.Should().ContainSingle();
        cut.Capture.TotalPeriods.Should().Be(3);
        (await History(noted, toDate: "2023-12-31")).Text.Should().NotContain(Marker);
        (await History(noted, form: "10-Q")).Text.Should().NotContain(Marker);
        (await History(noted, form: "10-K")).Text.Should().Contain(Marker);
    }

    [Fact]
    public async Task History_ABalanceAtAHalfYearsEnd_ShowsTheNotedOne()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var noted = new NotedHost(Noted(Liabilities, start: "2024-12-31"));

        var history = await History(noted, "total-liabilities", fiscalPeriod: "H2");
        history.Text.Should().Contain($"| 2024 | H2 | $77,000,000 {Marker} |");
        history.Capture.Rows.Should().HaveCount(2);
        history.Capture.NotedRows.Should().ContainSingle();
    }

    // The host can have the split in its figure already, so only a basis date it states is restated from.
    [Theory]
    [InlineData("EarningsPerShareDiluted", "eps-diluted", "USD/shares", 2.5, null, "$2.50")]
    [InlineData("EarningsPerShareDiluted", "eps-diluted", "USD/shares", 5, "2025-02-14", "$2.50")]
    [InlineData("EarningsPerShareDiluted", "eps-diluted", "USD/shares", 2.5, "2025-07-01", "$2.50")]
    [InlineData(
        "WeightedAverageNumberOfDilutedSharesOutstanding",
        "weighted-average-shares-diluted",
        "shares",
        100,
        "2025-02-14",
        "200"
    )]
    public async Task ASplit_MovesANotedFigureOnlyFromTheBasisTheHostStates(
        string tag,
        string alias,
        string unit,
        double value,
        string basis,
        string shown
    )
    {
        var issuer = YearlyCompany();
        Db.Add(
            new StockSplit
            {
                EquityIssuerId = issuer.Id,
                EquityListingId = UsEquityDirectory.MainLine(issuer).Id,
                PriceSeriesTicker = "ACME",
                EffectiveDate = new DateOnly(2025, 6, 2),
                Numerator = 2,
                Denominator = 1,
                Source = StockSplitSource.ChartFeed,
            }
        );
        await Db.SaveChangesAsync();
        var noted = new NotedHost(
            Noted(Concept(tag)) with
            {
                Value = (decimal)value,
                Unit = unit,
                ShareBasisDate = basis == null ? null : DateOnly.Parse(basis),
            }
        );

        (await Statement(noted)).Text.Should().Contain($"| {shown} | {unit} | {Basis} |");
        (await History(noted, alias)).Text.Should().Contain($"| {shown} {Marker} |");
    }

    // The issuer's operating costs continue its total costs, so that line shows them and their own stays empty.
    [Fact]
    public async Task Statement_ALineShownAsAnother_DoesNotTakeANotedFigureForItsFact()
    {
        var issuer = YearlyCompany();
        var total = Concept("CostsAndExpenses");
        var operating = Concept("OperatingCostsAndExpenses");
        foreach (var year in new[] { 2022, 2023 })
        {
            YearOf(issuer, total, year, 450m);
            YearOf(issuer, operating, year, 450m);
        }
        YearOf(issuer, operating, 2024, 460m);
        await Db.SaveChangesAsync();
        var noted = new NotedHost(Noted(operating));

        var statement = await Statement(noted);
        statement.Text.Should().Contain("| Total Costs & Expenses | $460,000,000 |");
        statement.Text.Should().Be((await Statement(null)).Text);
    }

    // The reader answers for stored facts, and this is none.
    [Fact]
    public async Task ACalculationReader_IsNotAskedAboutANotedFigure()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var marks = new MarkReader();
        var noted = new NotedHost(Noted(NetIncome));

        await Statements(calculations: marks, noted: noted)
            .GetFinancialStatement("ACME", "income", 2024, "FY");
        await Facts(calculations: marks, noted: noted).GetFinancialFact("ACME", "net-income");

        marks.Asked.Should().NotBeEmpty();
        marks.Asked.Should().NotContain(fact => fact.Value == 77_000_000m);
    }

    [Fact]
    public async Task TwoNotes_EachNameTheirRows()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var tax = Concept("IncomeTaxExpenseBenefit");
        var noted = new NotedHost(
            Noted(NetIncome),
            Noted(tax),
            Noted(Concept("InterestExpense")) with
            {
                Note = "The page is hard to read.",
                CardNote = null,
            }
        );

        var statement = await Statement(noted);

        statement
            .Text.Should()
            .Contain($"\n_{Basis} Income Tax, Net Income: {Note}_\n")
            .And.Contain($"\n_{Basis} Interest Expense: The page is hard to read._\n");
        statement.Capture.Notes[0].Should().Be($"The page is hard to read. {CardNote}");
    }

    // The table prints the shared note once, but a card's reader sees only the short ones.
    [Fact]
    public async Task Cards_TwoFiguresUnderOneNote_KeepBothShortNotes()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var noted = new NotedHost(
            Noted(NetIncome) with
            {
                CardNote = "Net income is not settled.",
            },
            Noted(Concept("IncomeTaxExpenseBenefit")) with
            {
                CardNote = "Tax is not settled.",
            }
        );

        var statement = await Statement(noted);
        statement.Text.Split(Note).Should().HaveCount(2);
        statement.Capture.Notes[0].Should().Be("Tax is not settled. Net income is not settled.");
    }

    // No flow and no fourth-quarter balance is stored, only the year's own, which ends on the same day.
    [Theory]
    [InlineData("Q4", SecFiscalPeriod.Q4)]
    [InlineData("H2", SecFiscalPeriod.H2)]
    public async Task Statement_ABalanceStoredUnderAnotherPeriod_ComesBeforeTheNotedOne(
        string asked,
        SecFiscalPeriod period
    )
    {
        var issuer = Issuer("ACME");
        Balance(issuer, Assets, 2024, 100m);
        await Db.SaveChangesAsync();
        var noted = new NotedHost(
            Noted(Assets, 77m, period, start: "2024-12-31"),
            Noted(Liabilities, 33m, period, start: "2024-12-31")
        );

        var statement = await Statement(noted, "balance", period: asked);
        statement
            .Text.Should()
            .Contain("| Total Assets | $100,000,000 | USD | Reported |")
            .And.Contain($"| Total Liabilities | $33,000,000 | USD | {Basis} |")
            .And.NotContain("$77,000,000");
        (await History(noted, "total-assets")).Text.Should().NotContain(Marker);
    }

    // A flow stored under a label of another year is not on the statement either, and a figure not confirmed must not
    // stand where a stored one is.
    [Fact]
    public async Task AFlowStoredUnderAnotherLabel_ComesBeforeTheNotedOne()
    {
        var issuer = YearlyCompany();
        YearOf(issuer, NetIncome, 2024, 55m).FiscalYear = 2025;
        await Db.SaveChangesAsync();
        var noted = new NotedHost(Noted(NetIncome));

        (await Statement(noted)).Text.Should().Be((await Statement(null)).Text);
        (await History(noted)).Text.Should().Be((await History(null)).Text);
        // The filter leaves the stored figure out; it is on record all the same.
        (
            await History(
                new NotedHost(Noted(NetIncome) with { Form = DocumentType.TenQ }),
                form: "10-Q"
            )
        )
            .Text.Should()
            .NotContain(Marker);
    }

    [Theory]
    [InlineData("H1", "2024-06-30", SecFiscalPeriod.H1)]
    [InlineData("H1", "2024-06-30", SecFiscalPeriod.Q2)]
    [InlineData("H2", "2024-12-31", SecFiscalPeriod.H2)]
    [InlineData("H2", "2024-12-31", SecFiscalPeriod.FullYear)]
    public async Task History_ANotedBalanceLabelledByHalfYear_AnswersForThatHalf(
        string asked,
        string day,
        SecFiscalPeriod label
    )
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var noted = new NotedHost(Noted(Liabilities, 77m, label, day, day));

        (await History(noted, "total-liabilities", fiscalPeriod: asked))
            .Text.Should()
            .Contain($"| 2024 | {asked} | $77,000,000 {Marker} |");
    }

    [Fact]
    public async Task TwoEndsOfOneFiscalYear_AreOneRowInBothTools()
    {
        YearlyCompany();
        Drop(Revenue, SecFiscalPeriod.FullYear);
        await Db.SaveChangesAsync();
        // The earlier end is the later filing's: the end is settled before the filing is.
        var noted = new NotedHost(
            Noted(Revenue, 100m),
            Noted(Revenue, 99m, end: "2024-12-28") with
            {
                FiledDate = new DateOnly(2025, 3, 1),
                AccessionNumber = "ACME-2025-03-01",
            }
        );

        var history = await History(noted, "revenue");
        history.Capture.NotedRows.Should().ContainSingle().Which.Value.Should().Be(100_000_000m);
        (await Statement(noted))
            .Text.Should()
            .Contain($"| Revenue | $100,000,000 | USD | {Basis} |")
            .And.NotContain("$99,000,000");
    }

    [Fact]
    public async Task TwoBalancesOfOneFiscalYear_KeepTheirOwnDates()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var noted = new NotedHost(
            Noted(Liabilities, 77m, start: "2024-12-31"),
            Noted(Liabilities, 78m, start: "2024-12-28", end: "2024-12-28")
        );

        (await History(noted, "total-liabilities")).Capture.NotedRows.Should().HaveCount(2);
    }

    [Fact]
    public async Task TheFilingAFigureIsTakenFrom_IsChosenAsAStoredFactsIs()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var original = Noted(NetIncome, 100m) with { AccessionNumber = "ACME-25-000001" };
        // Filed the same day, after it.
        var amendment = Noted(NetIncome, 101m) with
        {
            Form = DocumentType.TenKa,
            AccessionNumber = "ACME-25-000002",
        };
        var proxy = Noted(NetIncome, 99m) with
        {
            Form = DocumentType.Def14A,
            FiledDate = new DateOnly(2025, 4, 1),
            AccessionNumber = "ACME-25-000009",
        };

        var beside = new NotedHost(proxy, original);
        (await Statement(beside)).Text.Should().Contain("| Net Income | $100,000,000 |");
        (await History(beside)).Text.Should().Contain($"$100,000,000 {Marker}");
        var amended = new NotedHost(original, amendment);
        (await History(amended)).Text.Should().Contain($"$101,000,000 {Marker}");
        (await History(amended, asOriginallyReported: true))
            .Text.Should()
            .Contain($"$100,000,000 {Marker}");
    }

    // A figure the host chose to show must not go missing without a word.
    [Theory]
    [InlineData("2024-01-01", "2024-06-30", SecFiscalPeriod.Q2, true)]
    [InlineData("2024-07-01", "2024-12-31", SecFiscalPeriod.H2, false)]
    [InlineData("2024-04-01", "2024-06-30", SecFiscalPeriod.H1, true)]
    public async Task AFigureItsLabelDoesNotFit_IsLeftOutWithAWarning(
        string start,
        string end,
        SecFiscalPeriod label,
        bool warns
    )
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var noted = new NotedHost(Noted(NetIncome, 77m, label, start, end));
        var facts = new Warnings<FinancialFactsTools>();
        var statements = new Warnings<FinancialStatementTools>();

        var history = await Facts(noted: noted, logger: facts)
            .GetFinancialFact("ACME", "net-income");
        await Statements(noted: noted, logger: statements)
            .GetFinancialStatement("ACME", "income", 2024, "FY");

        history.Contains(Marker).Should().Be(!warns);
        foreach (var said in new[] { facts.Said, statements.Said })
        {
            said.Should().HaveCount(warns ? 1 : 0);
            if (warns)
                said[0]
                    .Should()
                    .ContainAll("NetIncomeLoss", label.ToString(), "2024", "ACME-2025-02-14")
                    .And.NotContain(Note);
        }
    }

    [Fact]
    public void NotedFigure_WithoutItsNote_CannotBeMade()
    {
        var blank = () => Noted(NetIncome) with { Note = " " };
        blank.Should().Throw<ArgumentException>();
        var plain = Noted(NetIncome) with { Basis = "", Marker = " " };
        (plain.Basis, plain.Marker)
            .Should()
            .Be((NotedFigure.DefaultBasis, NotedFigure.DefaultMarker));
    }

    private void Drop(FinancialConcept concept, SecFiscalPeriod period)
    {
        foreach (
            var entry in Db
                .ChangeTracker.Entries<FinancialFact>()
                .Where(entry =>
                    ReferenceEquals(entry.Entity.FinancialConcept, concept)
                    && entry.Entity.FiscalYear == 2024
                    && entry.Entity.FiscalPeriod == period
                )
                .ToList()
        )
            entry.State = EntityState.Detached;
    }

    private sealed class Warnings<T> : ILogger<T>
    {
        public List<string> Said { get; } = [];

        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception exception,
            Func<TState, Exception, string> formatter
        )
        {
            if (logLevel == LogLevel.Warning)
                Said.Add(formatter(state, exception));
        }
    }
}
