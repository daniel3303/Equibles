using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data.Models;
using Equibles.Mcp;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.NotedFigures;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Mcp.Captures;

namespace Equibles.UnitTests.Sec;

public class NotedFigureReleasePrecedenceTests : NotedFigureTestBase
{
    private const string Preliminary = "Preliminary, from the earnings release";

    [Fact]
    public async Task History_ReleaseCoversTheAliasAndSpan_LeavesTheWindowAndCaptureToFiledFacts()
    {
        var stock = Issuer("ACME");
        YearOf(stock, NetIncome, 2023, 50m);
        Release(stock, Concept("ProfitLoss", FactTaxonomy.IfrsFull));
        await Db.SaveChangesAsync();

        var answer = await ReadHistory(new NotedHost(Noted(NetIncome)), maxResults: 1);

        Assert.Contains(Preliminary, answer.Text);
        Assert.Contains("$88,000,000", answer.Text);
        Assert.Multiple(
            () => Assert.Contains("$50,000,000", answer.Text),
            () => Assert.DoesNotContain("$77,000,000", answer.Text),
            () => Assert.Empty(answer.Capture.NotedRows)
        );
        Assert.DoesNotContain(Note, answer.Text);
        Assert.Equal(1, answer.Capture.TotalPeriods);
        Assert.Equal(50_000_000m, Assert.Single(answer.Capture.Rows).Value);
        Assert.DoesNotContain(CardNote, answer.Capture.Notes);
    }

    [Fact]
    public async Task Statement_ShiftedDatesOfTheSameGroup_LeavesTheDefaultAndCaptureToFiledFacts()
    {
        var stock = Issuer("ACME");
        YearOf(stock, Revenue, 2023, 50m);
        Release(stock, Concept("ProfitLoss", FactTaxonomy.IfrsFull));
        await Db.SaveChangesAsync();
        var later = Noted(NetIncome) with { PeriodGroup = "year" };
        var earlier = Noted(NetIncome, 76m, end: "2024-12-28") with { PeriodGroup = "year" };
        var notes = new NotedHost(earlier, later);

        var answer = await ReadStatement(notes);

        Assert.Contains(Preliminary, answer.Text);
        Assert.Contains("$88,000,000", answer.Text);
        Assert.Multiple(
            () => Assert.Contains("$50,000,000", answer.Text),
            () => Assert.DoesNotContain("$77,000,000", answer.Text),
            () => Assert.DoesNotContain("$76,000,000", answer.Text),
            () => Assert.Equal(2023, answer.Capture.FiscalYear)
        );
        Assert.DoesNotContain(Note, answer.Text);
        Assert.Equal("Revenue", Assert.Single(answer.Capture.Lines).Label);
        Assert.DoesNotContain(CardNote, answer.Capture.Notes);
    }

    [Fact]
    public async Task Tools_ReleaseCoversTheWinningEnd_DoesNotPromoteTheEarlierNote()
    {
        var stock = Issuer("ACME");
        YearOf(stock, NetIncome, 2023, 50m);
        var notes = new NotedHost(
            Noted(NetIncome, 100m),
            Noted(NetIncome, 99m, end: "2024-12-28") with
            {
                FiledDate = new DateOnly(2025, 3, 1),
                AccessionNumber = "ACME-2025-03-01",
            }
        );
        await Db.SaveChangesAsync();

        Assert.Equal(
            100_000_000m,
            Assert.Single((await ReadHistory(notes)).Capture.NotedRows).Value
        );
        Assert.Contains("$100,000,000", (await ReadStatement(notes)).Text);

        Release(stock, NetIncome);
        await Db.SaveChangesAsync();
        var history = await ReadHistory(notes, maxResults: 1);
        var statement = await ReadStatement(notes);

        Assert.Contains("$88,000,000", history.Text);
        Assert.Contains("$88,000,000", statement.Text);
        Assert.Multiple(
            () => Assert.DoesNotContain("$99,000,000", history.Text),
            () => Assert.Contains("$50,000,000", history.Text),
            () => Assert.Empty(history.Capture.NotedRows),
            () => Assert.Equal(1, history.Capture.TotalPeriods),
            () => Assert.Equal(50_000_000m, Assert.Single(history.Capture.Rows).Value),
            () => Assert.DoesNotContain("$99,000,000", statement.Text),
            () => Assert.Equal(2023, statement.Capture.FiscalYear),
            () => Assert.Equal(50_000_000m, Assert.Single(statement.Capture.Lines).Fact.Value)
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tools_ReleaseCoversTheGroupedStart_DoesNotPromoteAnotherStart(bool original)
    {
        var stock = Issuer("ACME");
        YearOf(stock, NetIncome, 2023, 50m);
        var later = Noted(NetIncome, 99m) with
        {
            PeriodGroup = "year",
            FiledDate = new DateOnly(2025, 3, 1),
            AccessionNumber = "ACME-2025-03-01",
        };
        var first = Noted(NetIncome, 100m, end: "2024-12-30") with { PeriodGroup = "year" };
        var column = Noted(NetIncome, 98m) with { FiscalYear = 2025 };
        var otherStart = column with
        {
            PeriodStart = new DateOnly(2024, 1, 9),
            Value = 97_000_000m,
        };
        var notes = new NotedHost(first, later, column, otherStart);
        await Db.SaveChangesAsync();

        var before = await ReadHistory(notes, original: original);
        Assert.Equal(
            original ? 100_000_000m : 99_000_000m,
            Assert.Single(before.Capture.NotedRows).Value
        );
        Assert.DoesNotContain("$97,000,000", (await ReadStatement(notes)).Text);

        Release(stock, NetIncome);
        await Db.SaveChangesAsync();
        var history = await ReadHistory(notes, original: original);
        var statement = await ReadStatement(notes);

        Assert.Contains("$88,000,000", history.Text);
        Assert.Contains("$88,000,000", statement.Text);
        Assert.Multiple(
            () => Assert.DoesNotContain("$97,000,000", history.Text),
            () => Assert.Empty(history.Capture.NotedRows),
            () => Assert.Equal(1, history.Capture.TotalPeriods),
            () => Assert.DoesNotContain("$97,000,000", statement.Text),
            () => Assert.Equal(2023, statement.Capture.FiscalYear)
        );
    }

    [Fact]
    public async Task Tools_ReleaseMatchesTheLongestDiscreteQuarter_OnlyShowsTheRelease()
    {
        var stock = Issuer("ACME");
        Release(stock, NetIncome, end: "2024-04-29", period: SecFiscalPeriod.Q1);
        await Db.SaveChangesAsync();
        var notes = new NotedHost(Noted(NetIncome, period: SecFiscalPeriod.Q1, end: "2024-04-29"));
        var history = await ReadHistory(notes, period: "Q1");
        var statement = await ReadStatement(notes, period: "Q1");

        Assert.Multiple(
            () => Assert.Contains("| Q1 | $88,000,000", history.Text),
            () => Assert.DoesNotContain("$77,000,000", history.Text),
            () => Assert.Null(history.Capture),
            () => Assert.Contains("| Q1 | $88,000,000", statement.Text),
            () => Assert.DoesNotContain("$77,000,000", statement.Text),
            () => Assert.Null(statement.Capture)
        );
    }

    [Fact]
    public async Task Tools_ReleaseCoversAnEarlierEnd_KeepsTheLaterNotedPeriod()
    {
        var stock = Issuer("ACME");
        Release(stock, NetIncome, end: "2024-12-28");
        await Db.SaveChangesAsync();
        var notes = new NotedHost(Noted(NetIncome), Noted(NetIncome, 99m, end: "2024-12-28"));

        var history = await ReadHistory(notes);
        var statement = await ReadStatement(notes);

        Assert.Contains("$88,000,000", history.Text);
        Assert.Contains("$88,000,000", statement.Text);
        Assert.Equal(77_000_000m, Assert.Single(history.Capture.NotedRows).Value);
        Assert.Equal(1, history.Capture.TotalPeriods);
        Assert.Equal(2024, statement.Capture.FiscalYear);
        Assert.Equal(77_000_000m, Assert.Single(statement.Capture.Lines).Fact.Value);
    }

    [Fact]
    public async Task Tools_ReleaseCoversOneLabel_KeepsTheDistinctSpanEndingOnTheSameDay()
    {
        var stock = Issuer("ACME");
        Release(stock, NetIncome);
        await Db.SaveChangesAsync();
        var distinct = Noted(NetIncome, 97m, start: "2024-01-11") with { FiscalYear = 2025 };
        var notes = new NotedHost(Noted(NetIncome), distinct);

        var history = await ReadHistory(notes);
        var statement = await ReadStatement(notes);

        Assert.Contains("$88,000,000", history.Text);
        Assert.Contains("$88,000,000", statement.Text);
        Assert.Equal(97_000_000m, Assert.Single(history.Capture.NotedRows).Value);
        Assert.Equal(2025, statement.Capture.FiscalYear);
        Assert.Equal(distinct.PeriodStart, Assert.Single(statement.Capture.Lines).Fact.PeriodStart);
    }

    [Fact]
    public async Task Statement_ReleaseCoversTheNoteAtAFiledAnchor_DoesNotPromoteItsAlternative()
    {
        var stock = Issuer("ACME");
        Fact(
            stock,
            Revenue,
            50m,
            "2024-01-01",
            "2024-12-28",
            SecFiscalPeriod.FullYear,
            "2025-02-20",
            DocumentType.TwentyF
        );
        var notes = new NotedHost(
            Noted(NetIncome),
            Noted(NetIncome, 99m, end: "2024-12-28"),
            Noted(NetIncome, 98m, start: "2024-01-09", end: "2024-12-28")
        );
        await Db.SaveChangesAsync();
        Assert.Contains("$99,000,000", (await ReadStatement(notes)).Text);

        Release(stock, NetIncome, end: "2024-12-28", filed: "2025-02-25");
        await Db.SaveChangesAsync();
        var statement = await ReadStatement(notes);

        Assert.Contains("$88,000,000", statement.Text);
        Assert.DoesNotContain("$98,000,000", statement.Text);
        Assert.Equal(2024, statement.Capture.FiscalYear);
        Assert.Equal("Revenue", Assert.Single(statement.Capture.Lines).Label);
    }

    [Fact]
    public async Task History_ReleaseOutsideTheFormOrBounds_LeavesTheNotedFigureEligible()
    {
        var stock = Issuer("ACME");
        Release(stock, NetIncome);
        await Db.SaveChangesAsync();
        var later = Noted(NetIncome) with { PeriodGroup = "year" };
        var earlier = Noted(NetIncome, 76m, end: "2024-12-28") with
        {
            PeriodGroup = "year",
            FiledDate = new DateOnly(2025, 2, 15),
        };
        var notes = new NotedHost(earlier, later);

        var form = await ReadHistory(new NotedHost(later), form: "10-K");
        Assert.DoesNotContain(Preliminary, form.Text);
        Assert.Equal(77_000_000m, Assert.Single(form.Capture.NotedRows).Value);
        Assert.Equal(1, form.Capture.TotalPeriods);

        var exactReleaseEnd = await ReadHistory(notes, from: "2024-12-31", to: "2024-12-31");
        Assert.Contains(Preliminary, exactReleaseEnd.Text);
        Assert.Contains("| 2024-12-31 | 2024 | FY | $88,000,000", exactReleaseEnd.Text);
        Assert.Null(exactReleaseEnd.Capture);

        var dates = await ReadHistory(notes, from: "2024-12-28", to: "2024-12-28");
        Assert.DoesNotContain(Preliminary, dates.Text);
        Assert.Equal(76_000_000m, Assert.Single(dates.Capture.NotedRows).Value);
        Assert.Equal(1, dates.Capture.TotalPeriods);
    }

    [Fact]
    public async Task History_OriginallyReported_UsesTheSameRenderedReleaseAndKeepsFiledPriority()
    {
        var stock = Issuer("ACME");
        YearOf(stock, NetIncome, 2023, 50m);
        Fact(
            stock,
            NetIncome,
            51m,
            "2023-01-01",
            "2023-12-31",
            SecFiscalPeriod.FullYear,
            "2024-03-01",
            DocumentType.TenKa
        );
        Release(stock, NetIncome);
        Release(stock, NetIncome, filed: "2025-02-05", millions: 89m);
        await Db.SaveChangesAsync();

        var answer = await ReadHistory(new NotedHost(Noted(NetIncome)), original: true);

        Assert.Contains("earliest available filings", answer.Text);
        Assert.Contains(Preliminary, answer.Text);
        Assert.Contains("$89,000,000", answer.Text);
        Assert.DoesNotContain("$88,000,000", answer.Text);
        Assert.DoesNotContain("$77,000,000", answer.Text);
        Assert.Empty(answer.Capture.NotedRows);
        Assert.Equal(50_000_000m, Assert.Single(answer.Capture.Rows).Value);
    }

    [Fact]
    public async Task Statement_AsOfARelease_OnlyRemovesTheLineThatReleaseActuallyStates()
    {
        var stock = Issuer("ACME");
        YearOf(stock, Revenue, 2023, 50m);
        Release(stock, NetIncome, filed: "2025-02-15");
        Release(stock, NetIncome, filed: "2025-02-21", millions: 89m);
        var tax = Concept("IncomeTaxExpenseBenefit");
        await Db.SaveChangesAsync();
        var notes = new NotedHost(Noted(NetIncome), Noted(tax, 12m));

        var before = await ReadStatement(notes, year: 2024, period: "FY", asOf: "2025-02-14");
        Assert.Contains("$77,000,000", before.Text);
        Assert.DoesNotContain(Preliminary, before.Text);
        Assert.Equal(
            new[] { "Income Tax", "Net Income" },
            before.Capture.Lines.Select(line => line.Label)
        );

        var on = await ReadStatement(notes, year: 2024, period: "FY", asOf: "2025-02-15");
        Assert.Contains("$88,000,000", on.Text);
        Assert.DoesNotContain("$89,000,000", on.Text);
        Assert.DoesNotContain("$77,000,000", on.Text);
        Assert.Contains("$12,000,000", on.Text);
        Assert.Contains(Note, on.Text);
        Assert.Equal("Income Tax", Assert.Single(on.Capture.Lines).Label);
        Assert.Contains(CardNote, on.Capture.Notes);
    }

    [Fact]
    public async Task Statement_OnlyTheRenderedRelease_RemainsAnAnswerWithoutNotedPeriods()
    {
        var stock = Issuer("ACME");
        YearOf(stock, Revenue, 2023, 50m);
        Release(stock, NetIncome);
        await Db.SaveChangesAsync();
        var note = new NotedHost(Noted(NetIncome));

        var answer = await ReadStatement(note, year: 2024, period: "FY");
        var withoutHost = await ReadStatement(null, year: 2024, period: "FY");
        Assert.Equal(withoutHost.Text, answer.Text);
        Assert.Contains("Latest available: FY2023 FY", answer.Text);
        Assert.Contains("$88,000,000", answer.Text);
        Assert.Null(answer.Capture);

        var earlier = await ReadStatement(note, year: 2022, period: "FY");
        Assert.Contains("Latest available: FY2024 FY", earlier.Text);
        Assert.DoesNotContain(Preliminary, earlier.Text);
        Assert.Null(earlier.Capture);
    }

    [Theory]
    [InlineData("2024-01-01", "2024-06-30", "2024-04-01", "2024-06-30", SecFiscalPeriod.Q2, "Q2")]
    [InlineData("2024-04-01", "2024-06-30", "2024-01-01", "2024-06-30", SecFiscalPeriod.H1, "H1")]
    [InlineData("2024-01-01", "2024-12-31", "2024-10-01", "2024-12-31", SecFiscalPeriod.Q4, "Q4")]
    [InlineData(
        "2024-01-01",
        "2024-12-31",
        "2024-01-11",
        "2024-12-31",
        SecFiscalPeriod.FullYear,
        "FY"
    )]
    [InlineData(
        "2024-01-01",
        "2024-12-31",
        "2024-01-01",
        "2024-12-28",
        SecFiscalPeriod.FullYear,
        "FY"
    )]
    public async Task Tools_DifferentSpans_DoNotCompete(
        string releaseStart,
        string releaseEnd,
        string noteStart,
        string noteEnd,
        SecFiscalPeriod notePeriod,
        string period
    )
    {
        var stock = Issuer("ACME");
        var releasePeriod = releaseEnd.EndsWith("06-30")
            ? SecFiscalPeriod.Q2
            : SecFiscalPeriod.FullYear;
        Release(stock, NetIncome, start: releaseStart, end: releaseEnd, period: releasePeriod);
        await Db.SaveChangesAsync();
        var notes = new NotedHost(
            Noted(NetIncome, period: notePeriod, start: noteStart, end: noteEnd)
        );

        var history = await ReadHistory(notes);
        Assert.Contains("$88,000,000", history.Text);
        Assert.Contains("$77,000,000", history.Text);
        Assert.Equal(77_000_000m, Assert.Single(history.Capture.NotedRows).Value);

        var statement = await ReadStatement(notes, period: period);
        Assert.Contains("$77,000,000", statement.Text);
        Assert.Equal(77_000_000m, Assert.Single(statement.Capture.Lines).Fact.Value);
    }

    [Fact]
    public async Task Tools_SixMonthRelease_OnlyTakesTheHalfYearSlotWhenRendered()
    {
        var stock = Issuer("ACME");
        Release(stock, NetIncome, end: "2024-06-30", period: SecFiscalPeriod.Q2);
        await Db.SaveChangesAsync();
        var notes = new NotedHost(Noted(NetIncome, period: SecFiscalPeriod.H1, end: "2024-06-30"));

        var history = await ReadHistory(notes);
        Assert.Contains("| Q2 YTD | $88,000,000", history.Text);
        Assert.DoesNotContain("$77,000,000", history.Text);
        Assert.Null(history.Capture);

        var filtered = await ReadHistory(notes, period: "H1");
        Assert.DoesNotContain(Preliminary, filtered.Text);
        Assert.Equal(77_000_000m, Assert.Single(filtered.Capture.NotedRows).Value);

        var statement = await ReadStatement(notes, year: 2024, period: "H1");
        Assert.DoesNotContain(Preliminary, statement.Text);
        Assert.Equal(77_000_000m, Assert.Single(statement.Capture.Lines).Fact.Value);
    }

    [Theory]
    [InlineData(SecFiscalPeriod.FullYear, "FY")]
    [InlineData(SecFiscalPeriod.Q4, "Q4")]
    public async Task Tools_YearEndReleaseBalance_ReplacesTheSameInstant(
        SecFiscalPeriod notePeriod,
        string period
    )
    {
        var stock = Issuer("ACME");
        Balance(stock, Assets, 2023, 50m);
        Release(stock, Assets, start: "2024-12-31");
        await Db.SaveChangesAsync();
        var notes = new NotedHost(Noted(Assets, period: notePeriod, start: "2024-12-31"));

        var history = await ReadHistory(notes, concept: "total-assets", period: period);
        Assert.Contains("$88,000,000", history.Text);
        Assert.DoesNotContain("$77,000,000", history.Text);
        Assert.True(history.Capture == null || history.Capture.NotedRows.Count == 0);

        var statement = await ReadStatement(
            notes,
            statement: "balance",
            year: 2024,
            period: period
        );
        Assert.Contains("$88,000,000", statement.Text);
        Assert.DoesNotContain("$77,000,000", statement.Text);
        Assert.Null(statement.Capture);
    }

    [Fact]
    public async Task History_RenderedRelease_DoesNotAdvanceTheFiledCoverageWarningOrHistoryCount()
    {
        var stock = Issuer("ACME");
        YearOf(stock, NetIncome, 2023, 50m);
        Fact(
            stock,
            Revenue,
            500m,
            "2025-01-01",
            "2025-12-31",
            SecFiscalPeriod.FullYear,
            "2026-03-30",
            DocumentType.TwentyF
        );
        Release(stock, NetIncome);
        await Db.SaveChangesAsync();

        var answer = await ReadHistory(new NotedHost(Noted(NetIncome)));

        Assert.Contains("Coverage warning: this alias ends 2023-12-31", answer.Text);
        Assert.Contains("other structured facts for ACME reach 2025-12-31", answer.Text);
        Assert.Contains("$88,000,000", answer.Text);
        Assert.Equal(1, answer.Capture.TotalPeriods);
        Assert.Empty(answer.Capture.NotedRows);
    }

    [Fact]
    public async Task Tools_PointerAndAnotherMetricsRelease_LeaveTheNotedLineOnRecord()
    {
        var stock = Issuer("ACME");
        YearOf(stock, Revenue, 2023, 50m);
        Release(stock, Revenue);
        var document = new Document
        {
            EquityIssuerId = stock.Id,
            DocumentType = DocumentType.EightK,
            ReportingDate = new DateOnly(2025, 2, 1),
            Items = "2.02",
            AccessionNumber = "ACME-2025-02-01",
        };
        Db.Add(document);
        await Db.SaveChangesAsync();
        var notes = new NotedHost(Noted(NetIncome), Noted(OperatingCashFlow, 22m));

        var history = await ReadHistory(notes);
        Assert.Contains($"document ID {document.Id}", history.Text);
        Assert.DoesNotContain(Preliminary, history.Text);
        Assert.Equal(77_000_000m, Assert.Single(history.Capture.NotedRows).Value);

        var statement = await ReadStatement(notes, statement: "cashflow", year: 2024, period: "FY");
        Assert.Contains($"document ID {document.Id}", statement.Text);
        Assert.DoesNotContain(Preliminary, statement.Text);
        Assert.Contains("$22,000,000", statement.Text);
        Assert.Contains(
            statement.Capture.Lines,
            line => line.Label == "Operating Cash Flow" && line.Fact.Noted?.Value == 22_000_000m
        );
    }

    [Fact]
    public async Task Statement_ShiftedReleaseFitsTheIssuersOwnNamedYear()
    {
        var stock = Issuer("ACME");
        stock.FiscalYearLabelOffset = -1;
        Release(stock, NetIncome, start: "2024-02-03", end: "2025-02-01", filed: "2025-03-05");
        await Db.SaveChangesAsync();
        var earlier = Noted(
            NetIncome,
            period: SecFiscalPeriod.FullYear,
            start: "2024-02-01",
            end: "2025-01-30"
        ) with
        {
            PeriodGroup = "year",
        };
        var later = earlier with
        {
            PeriodStart = new DateOnly(2024, 2, 4),
            PeriodEnd = new DateOnly(2025, 2, 2),
        };
        var notes = new NotedHost(earlier, later);

        var answer = await ReadStatement(notes, year: 2024, period: "FY");

        Assert.Contains("| 2025-02-01 | 2024 | FY | $88,000,000", answer.Text);
        Assert.DoesNotContain("$77,000,000", answer.Text);
        Assert.Null(answer.Capture);
    }

    [Fact]
    public async Task Statement_ReleaseOnAnOldShareBasis_OnlyDisplacesTheNoteBeforeTheSplit()
    {
        var stock = Issuer("ACME");
        var eps = Concept("EarningsPerShareDiluted");
        var release = Release(stock, eps);
        release.Unit = "USD/shares";
        release.Value = 5m;
        Db.Add(
            new StockSplit
            {
                EquityIssuerId = stock.Id,
                EquityListingId = stock.Presentation.EquityListingId,
                PriceSeriesTicker = "ACME",
                EffectiveDate = new DateOnly(2025, 2, 17),
                Numerator = 2,
                Denominator = 1,
            }
        );
        await Db.SaveChangesAsync();
        var notes = new NotedHost(
            Noted(eps) with
            {
                Unit = "USD/shares",
                Value = 4m,
                ShareBasisDate = new DateOnly(2025, 2, 14),
            }
        );

        var before = await ReadStatement(notes, year: 2024, period: "FY", asOf: "2025-02-16");
        Assert.Contains(Preliminary, before.Text);
        Assert.Null(before.Capture);

        var after = await ReadStatement(notes, year: 2024, period: "FY", asOf: "2025-02-17");
        Assert.DoesNotContain(Preliminary, after.Text);
        Assert.Equal(2m, Assert.Single(after.Capture.Lines).Fact.Value);
    }

    [Fact]
    public async Task Tools_ReleasedAnnualTotal_CannotSupplyADerivedQuarterOrComparison()
    {
        var stock = Issuer("ACME");
        Fact(
            stock,
            NetIncome,
            10m,
            "2024-01-01",
            "2024-03-31",
            SecFiscalPeriod.Q1,
            "2024-05-01",
            DocumentType.TenQ
        );
        Fact(
            stock,
            NetIncome,
            22m,
            "2024-01-01",
            "2024-06-30",
            SecFiscalPeriod.Q2,
            "2024-08-01",
            DocumentType.TenQ
        );
        Fact(
            stock,
            NetIncome,
            36m,
            "2024-01-01",
            "2024-09-30",
            SecFiscalPeriod.Q3,
            "2024-11-01",
            DocumentType.TenQ
        );
        Release(stock, NetIncome);
        YearOf(Issuer("PEER"), NetIncome, 2024, 40m);
        await Db.SaveChangesAsync();
        var notes = new NotedHost(Noted(NetIncome));

        var history = await ReadHistory(notes);
        Assert.Equal(
            new[] { SecFiscalPeriod.Q3, SecFiscalPeriod.Q2, SecFiscalPeriod.Q1 },
            history.Capture.Rows.Select(row => row.Period)
        );
        Assert.Equal(3, history.Capture.TotalPeriods);
        Assert.Empty(history.Capture.NotedRows);
        Assert.Contains("$88,000,000", history.Text);

        var statement = await ReadStatement(notes, year: 2024, period: "Q4");
        Assert.Null(statement.Capture);
        Assert.DoesNotContain(Preliminary, statement.Text);

        using var capture = McpResultCapture.Begin();
        var comparison = await Facts(noted: notes, readsReleases: true)
            .CompareFinancialFact(["ACME", "PEER"], "net-income", 2024);
        Assert.Contains("ACME (no data)", comparison);
        Assert.Equal(
            "PEER",
            Assert.Single(capture.Get<FinancialFactComparisonCapture>().Rows).Ticker
        );
        Assert.Equal(2, notes.Asked);
    }

    [Fact]
    public async Task CashFlow_ReleaseUsesAnEquivalentDepreciationAndAmortizationTag()
    {
        var stock = Issuer("ACME");
        var depreciation = Concept("DepreciationDepletionAndAmortization");
        var releaseTag = Concept("DepreciationAndAmortization");
        Release(stock, releaseTag);
        await Db.SaveChangesAsync();
        var notes = new NotedHost(Noted(depreciation), Noted(OperatingCashFlow, 22m));

        var history = await ReadHistory(notes, concept: "d&a");
        Assert.Contains("$88,000,000", history.Text);
        Assert.DoesNotContain("$77,000,000", history.Text);
        Assert.Null(history.Capture);

        var statement = await ReadStatement(notes, statement: "cashflow", year: 2024, period: "FY");
        Assert.Contains("$88,000,000", statement.Text);
        Assert.DoesNotContain("$77,000,000", statement.Text);
        Assert.Equal("Operating Cash Flow", Assert.Single(statement.Capture.Lines).Label);
    }

    [Fact]
    public async Task Statement_SharedEpsTag_StillFillsTheBasicLineTheReleaseOmits()
    {
        var stock = Issuer("ACME");
        var combined = Concept("EarningsPerShareBasicAndDiluted");
        var release = Release(stock, Concept("EarningsPerShareDiluted"));
        release.Unit = "USD/shares";
        release.Value = 5m;
        await Db.SaveChangesAsync();
        var notes = new NotedHost(Noted(combined) with { Unit = "USD/shares", Value = 4m });

        var answer = await ReadStatement(notes, year: 2024, period: "FY");

        Assert.Contains(Preliminary, answer.Text);
        Assert.Equal("EPS (Basic)", Assert.Single(answer.Capture.Lines).Label);
        Assert.Equal(4m, answer.Capture.Lines[0].Fact.Value);
    }

    private async Task<Answer<FinancialFactHistoryCapture>> ReadHistory(
        INotedFigureSource notes,
        int maxResults = 40,
        string concept = "net-income",
        string form = null,
        string from = null,
        string to = null,
        bool original = false,
        string period = null
    )
    {
        using var capture = McpResultCapture.Begin();
        var text = await Facts(noted: notes, readsReleases: true)
            .GetFinancialFact("ACME", concept, form, from, to, maxResults, original, period);
        return new(text.ReplaceLineEndings("\n"), capture.Get<FinancialFactHistoryCapture>());
    }

    private async Task<Answer<FinancialStatementCapture>> ReadStatement(
        INotedFigureSource notes,
        string statement = "income",
        int? year = null,
        string period = null,
        string asOf = null
    )
    {
        using var capture = McpResultCapture.Begin();
        var text = await Statements(noted: notes, readsReleases: true)
            .GetFinancialStatement("ACME", statement, year, period, asOf);
        return new(text.ReplaceLineEndings("\n"), capture.Get<FinancialStatementCapture>());
    }

    private ReleaseStatementFigure Release(
        EquityIssuer issuer,
        FinancialConcept concept,
        string start = "2024-01-01",
        string end = "2024-12-31",
        SecFiscalPeriod period = SecFiscalPeriod.FullYear,
        string filed = "2025-02-01",
        decimal millions = 88m
    )
    {
        var figure = new ReleaseStatementFigure
        {
            ReleaseStatementReadId = Guid.NewGuid(),
            DocumentId = Guid.NewGuid(),
            EquityIssuerId = issuer.Id,
            FinancialConcept = concept,
            PeriodStart = DateOnly.Parse(start),
            PeriodEnd = DateOnly.Parse(end),
            FiscalYear = DateOnly.Parse(end).Year,
            FiscalPeriod = period,
            FiledDate = DateOnly.Parse(filed),
            Unit = "USD",
            Value = millions * 1_000_000m,
            SourceLine = 10,
            SourceLabel = concept.Label,
        };
        Db.Add(figure);
        return figure;
    }
}
