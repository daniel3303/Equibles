using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.NotedFigures;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Mcp.Tools;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Filings that date one flow period a day or more apart: where the host proves it with a key
/// (<see cref="NotedFigure.PeriodGroup"/>), the filing decides which figure is shown and not the later end. Every
/// figure keeps the dates its filing gives it, and without a sound key nothing is joined.
/// </summary>
public sealed class NotedFigurePeriodGroupTests : NotedFigureTestBase
{
    private const string Key = "year-2024";

    // 100 is the first filing's and 99 the later one's, whichever of them ends the year a day early.
    [Theory]
    [InlineData("2024-12-31", "2024-12-30")]
    [InlineData("2024-12-30", "2024-12-31")]
    public async Task NearEnds_TheFilingDecidesInEveryReading(string firstEnd, string laterEnd)
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var noted = new NotedHost(First(firstEnd), Later(laterEnd));

        var statement = await Statement(noted);
        statement.Text.Should().Contain(StatementRow("$99,000,000", laterEnd));
        statement.Text.Should().NotContain("$100,000,000");
        var line = statement.Capture.Lines.Single(l => l.Fact.Noted != null);
        (line.Fact.Value, line.Fact.PeriodEnd).Should().Be((99_000_000m, DateOnly.Parse(laterEnd)));
        statement
            .Capture.Lines.Where(l => l != line)
            .Should()
            .Equal((await Statement(null)).Capture.Lines);

        // Until the later filing is known, nothing ties a figure of the 30th to a statement of the 31st.
        var before = await Statement(noted, asOf: "2025-02-28");
        before.Text.Contains("$100,000,000").Should().Be(firstEnd == "2024-12-31");
        before.Text.Should().NotContain("$99,000,000");

        var latest = await History(noted);
        latest.Text.Should().Contain(HistoryRow(laterEnd, "$99,000,000"));
        var row = latest.Capture.NotedRows.Should().ContainSingle().Subject;
        (row.Value, row.PeriodEnd).Should().Be((99_000_000m, DateOnly.Parse(laterEnd)));
        var original = await History(noted, asOriginallyReported: true);
        original.Text.Should().Contain(HistoryRow(firstEnd, "$100,000,000"));
        original.Capture.NotedRows.Should().ContainSingle();

        // A change, a sum or a quarter is worked out from these.
        var without = await History(null);
        latest.Capture.Rows.Should().Equal(without.Capture.Rows);
        latest.WithoutNoted.Should().Be(without.Text);
        latest.Capture.TotalPeriods.Should().Be(without.Capture.TotalPeriods + 1);
    }

    [Fact]
    public async Task NearEnds_FiledOnOneDay_GoByAccession()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var noted = new NotedHost(
            First("2024-12-31") with
            {
                AccessionNumber = "ACME-25-000001",
            },
            Later("2024-12-30") with
            {
                FiledDate = new DateOnly(2025, 2, 14),
                AccessionNumber = "ACME-25-000002",
            }
        );

        await Shows(noted, "$99,000,000", original: "$100,000,000");
    }

    [Fact]
    public async Task NearEnds_GoByFormAndConceptBeforeTheFilingsDay()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var annual = First("2024-12-30");
        var release = Later("2024-12-31") with { Form = DocumentType.EightK };
        await Shows(new NotedHost(release, annual), "$100,000,000", original: "$100,000,000");
        // The other tag of the line includes minorities, so the preferred one comes first.
        var inclusive = Later("2024-12-31") with
        {
            Concept = Noted(Concept("ProfitLoss")).Concept,
        };
        await Shows(new NotedHost(inclusive, annual), "$100,000,000", original: "$100,000,000");

        var both = new NotedHost(release, annual);
        (await History(both, form: "10-K"))
            .Text.Should()
            .Contain(HistoryRow("2024-12-30", "$100,000,000"));
        (await History(both, form: "8-K"))
            .Capture.NotedRows.Should()
            .ContainSingle()
            .Which.PeriodEnd.Should()
            .Be(new DateOnly(2024, 12, 31));
    }

    // The display omits the stored figure (it is stamped with another year), and it ends on only one of the days the
    // host proves to be one period. The last case is stored under the line's other tag.
    [Theory]
    [InlineData("2024-12-31", "NetIncomeLoss")]
    [InlineData("2024-12-30", "NetIncomeLoss")]
    [InlineData("2024-12-30", "ProfitLoss")]
    public async Task AFactStoredForAnyOfTheDays_ComesBeforeTheWholeGroup(string end, string tag)
    {
        var issuer = YearlyCompany();
        Fact(
            issuer,
            tag == "NetIncomeLoss" ? NetIncome : Concept(tag),
            55m,
            "2024-01-01",
            end,
            SecFiscalPeriod.FullYear,
            "2025-02-14",
            DocumentType.TenK
        ).FiscalYear = 2025;
        await Db.SaveChangesAsync();
        // The last one is a later report's column, which bears no key and the dates of one that does.
        var noted = new NotedHost(
            First("2024-12-30"),
            Later("2024-12-31") with
            {
                Form = DocumentType.EightK,
            },
            Later("2024-12-31") with
            {
                FiscalYear = 2025,
                PeriodGroup = null,
            }
        );

        (await Statement(noted)).Text.Should().Be((await Statement(null)).Text);
        (await History(noted)).Text.Should().Be((await History(null)).Text);
        foreach (var form in new[] { "8-K", "10-K" })
            (await History(noted, form: form))
                .Text.Should()
                .Be((await History(null, form: form)).Text);
    }

    [Fact]
    public async Task ADerivedQuarter_ComesBeforeTheWholeGroup()
    {
        QuarterlyCompany("ACME");
        await Db.SaveChangesAsync();
        var noted = new NotedHost(
            Quarter(77m, "2024-06-30"),
            Quarter(78m, "2024-06-29") with
            {
                FiledDate = new DateOnly(2025, 3, 1),
            }
        );

        (await Statement(noted, period: "Q2"))
            .Text.Should()
            .Be((await Statement(null, period: "Q2")).Text);
        (await History(noted)).Text.Should().Be((await History(null)).Text);
    }

    // A 52-week year can end on 1 January and the next on 30 December, both in 2024.
    [Theory]
    [InlineData("year-2023")]
    [InlineData(null)]
    public async Task AnotherPeriodUnderTheSameLabel_IsNotOfTheGroup(string key)
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var other = Noted(NetIncome, 44m, start: "2023-01-02", end: "2024-01-01") with
        {
            FiledDate = new DateOnly(2025, 6, 1),
            PeriodGroup = key,
        };

        await Shows(
            new NotedHost(other, First("2024-12-31"), Later("2024-12-30")),
            "$99,000,000",
            original: "$100,000,000"
        );
    }

    // Each is read as it is without a key: by the later end.
    [Theory]
    [InlineData("no key", false)]
    [InlineData("a blank key", false)]
    [InlineData("two keys", false)]
    [InlineData("ends eight days apart", true)]
    [InlineData("starts eight days apart", true)]
    [InlineData("another year under the key", true)]
    [InlineData("another label", false)]
    public async Task WithoutSoundEvidence_NothingIsJoined(string evidence, bool warns)
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var first = First("2024-12-31");
        var later = Later("2024-12-30");
        NotedFigure[] figures = evidence switch
        {
            "no key" => [first with { PeriodGroup = null }, later with { PeriodGroup = null }],
            "a blank key" => [first with { PeriodGroup = " " }, later with { PeriodGroup = "" }],
            "two keys" => [first, later with { PeriodGroup = "another" }],
            "ends eight days apart" => [first, Later("2024-12-23")],
            "starts eight days apart" =>
            [
                first,
                later with
                {
                    PeriodStart = new DateOnly(2024, 1, 9),
                },
            ],
            "another year under the key" =>
            [
                first,
                later,
                Noted(NetIncome, 44m, start: "2023-01-02", end: "2024-01-01") with
                {
                    PeriodGroup = Key,
                },
            ],
            _ => [first, later with { FiscalYear = 2025 }],
        };
        var facts = new Warnings<FinancialFactsTools>();

        var statement = await Statement(new NotedHost(figures));
        statement.Text.Should().Contain(StatementRow("$100,000,000", "2024-12-31"));
        statement
            .Text.Should()
            .Be((await Statement(new NotedHost(WithoutKeys(figures)))).Text)
            .And.NotContain("$99,000,000");
        var history = await Facts(noted: new NotedHost(figures), logger: facts)
            .GetFinancialFact("ACME", "net-income");
        history
            .ReplaceLineEndings("\n")
            .Should()
            .Contain(HistoryRow("2024-12-31", "$100,000,000"))
            .And.Be((await History(new NotedHost(WithoutKeys(figures)))).Text);
        facts.Said.Should().HaveCount(warns ? 1 : 0);
        if (warns)
            facts.Said[0].Should().ContainAll("FullYear", "2024").And.NotContain(Note);
    }

    [Fact]
    public async Task EndsSevenDaysApart_AreStillOnePeriod()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();

        await Shows(
            new NotedHost(First("2024-12-31"), Later("2024-12-24")),
            "$99,000,000",
            original: "$100,000,000"
        );
    }

    // A quarter and a year end together, and a key the host uses for both joins neither to the other.
    [Fact]
    public async Task AYearAndAQuarterUnderOneKey_StayApart()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var quarter = Noted(NetIncome, 20m, SecFiscalPeriod.Q4, "2024-10-01") with
        {
            FiledDate = new DateOnly(2025, 6, 1),
            PeriodGroup = Key,
        };

        var noted = new NotedHost(quarter, First("2024-12-31"), Later("2024-12-30"));
        (await Statement(noted)).Text.Should().Contain(StatementRow("$99,000,000", "2024-12-30"));
        (await History(noted))
            .Capture.NotedRows.Select(row => (row.Period, row.Value))
            .Should()
            .BeEquivalentTo([
                (SecFiscalPeriod.Q4, 20_000_000m),
                (SecFiscalPeriod.FullYear, 99_000_000m),
            ]);
    }

    [Fact]
    public async Task BalancesUnderOneKey_KeepTheirOwnDates()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var noted = new NotedHost(
            Noted(Liabilities, 77m, start: "2024-12-31") with
            {
                PeriodGroup = Key,
            },
            Noted(Liabilities, 78m, start: "2024-12-30", end: "2024-12-30") with
            {
                PeriodGroup = Key,
                FiledDate = new DateOnly(2025, 3, 1),
            }
        );

        (await History(noted, "total-liabilities")).Capture.NotedRows.Should().HaveCount(2);
        (await Statement(noted, "balance"))
            .Text.Should()
            .Contain("| Total Liabilities | $77,000,000 |")
            .And.NotContain("$78,000,000");
    }

    // The next report repeats the year under its own label: one row, though the group shows another of the dates.
    [Fact]
    public async Task ALaterReportsColumnOfTheYear_IsNotASecondRow()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var column = Noted(NetIncome, 98m) with
        {
            FiscalYear = 2025,
            FiledDate = new DateOnly(2026, 2, 13),
        };

        var history = await History(
            new NotedHost(column, First("2024-12-31"), Later("2024-12-30"))
        );

        var row = history.Capture.NotedRows.Should().ContainSingle().Subject;
        (row.FiscalYear, row.Value).Should().Be((2024, 99_000_000m));
    }

    // The year is told apart by three reports, each under its own label: one ends it on the 30th, one on the 31st, and
    // the host proves the two days one period under any of the labels.
    [Theory]
    [InlineData(2024)]
    [InlineData(2025)]
    [InlineData(2026)]
    public async Task ReportsJoinedOnlyByAnothersGroup_AreOneRowInAnyOrder(int grouped)
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var alone = new[] { 2024, 2025, 2026 }.Where(year => year != grouped).ToList();
        NotedFigure[] figures =
        [
            Noted(NetIncome, 10m, end: "2024-12-30") with
            {
                FiscalYear = alone[0],
            },
            First("2024-12-30") with
            {
                FiscalYear = grouped,
            },
            Later("2024-12-31") with
            {
                FiscalYear = grouped,
            },
            Noted(NetIncome, 13m) with
            {
                FiscalYear = alone[1],
            },
        ];

        foreach (var original in new[] { false, true })
        {
            var rows = await RowsInAnyOrder(figures, original);
            var expected = grouped == 2024 ? (original ? 100m : 99m) : 10m;
            rows.Should().Equal((2024, expected * 1_000_000m));
        }
    }

    // Each key is sound alone, and both hold the 31st, but the 24th and 7 January are not one period.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GroupsThatOverlapInAChain_JoinNoDistantDays(bool original)
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var far = original ? "2024-12-31" : "2025-01-07";
        var near = original ? "2025-01-07" : "2024-12-31";
        NotedFigure[] figures =
        [
            First(original ? "2024-12-24" : "2024-12-31"),
            Later(original ? "2024-12-31" : "2024-12-24"),
            First(near) with
            {
                FiscalYear = 2025,
                Value = 200m,
            },
            Later(far) with
            {
                FiscalYear = 2025,
                Value = 199m,
            },
            // On the shared day, so it is a second dating of the first year and no third row.
            Noted(NetIncome, 13m) with
            {
                FiscalYear = 2026,
            },
        ];

        (await RowsInAnyOrder(figures, original))
            .Should()
            .BeEquivalentTo([
                (2024, original ? 100_000_000m : 99_000_000m),
                (2025, original ? 200m : 199m),
            ]);
    }

    // The stored figure ends the year a day before the second group begins; the first one holds both days.
    [Fact]
    public async Task AFactStoredForAnOverlappingGroupsDay_ComesBeforeBoth()
    {
        var issuer = YearlyCompany();
        Fact(
            issuer,
            Concept("ProfitLoss"),
            55m,
            "2024-01-01",
            "2024-12-29",
            SecFiscalPeriod.FullYear,
            "2025-02-14",
            DocumentType.TenK
        ).FiscalYear = 2027;
        await Db.SaveChangesAsync();
        NotedFigure[] figures =
        [
            First("2024-12-29"),
            Later("2024-12-30"),
            First("2024-12-30") with
            {
                FiscalYear = 2025,
            },
            Later("2024-12-31") with
            {
                FiscalYear = 2025,
            },
        ];

        foreach (var order in Orders(figures))
            (await Statement(new NotedHost(order))).Text.Should().NotContain(Basis);
        foreach (var original in new[] { false, true })
            (await RowsInAnyOrder(figures, original)).Should().BeEmpty();
    }

    // One filing can state both days, and then nothing but the day itself tells them apart.
    [Fact]
    public async Task OneFilingWithBothEnds_ShowsTheLaterInAnyOrder()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        NotedFigure[] figures =
        [
            First("2024-12-31"),
            First("2024-12-30") with
            {
                Value = 99_000_000m,
            },
        ];

        foreach (var order in Orders(figures))
            await Shows(new NotedHost(order), "$100,000,000", original: "$100,000,000");
    }

    // The other report's group ends on the statement's day by its tax alone, and its own net income ends a day earlier.
    // It says so of its own period, which starts on another day and is no proof of this one.
    [Theory]
    [InlineData(2025, "2024-01-11")]
    [InlineData(2025, "2024-01-02")]
    [InlineData(2025, "2024-01-01")]
    [InlineData(2023, "2024-01-11")]
    public async Task Statement_AnotherLabelsGroup_GivesNoFigureOfANearDay(int label, string start)
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        NotedFigure[] figures =
        [
            Noted(NetIncome, 100m),
            Tax(start, "2024-12-31") with
            {
                FiscalYear = label,
            },
            Later("2024-12-30") with
            {
                FiscalYear = label,
                PeriodStart = DateOnly.Parse(start),
            },
        ];

        foreach (var order in Orders(figures))
            (await Statement(new NotedHost(order)))
                .Text.Should()
                .Contain(StatementRow("$100,000,000", "2024-12-31"))
                .And.Contain("| Income Tax | $9,000,000 |")
                .And.NotContain("$99,000,000");
    }

    // Nor does a figure stored for one of that group's other days take this period's own figure away.
    [Fact]
    public async Task Statement_AFactOnAnotherLabelsNearDay_LeavesTheFigure()
    {
        var issuer = YearlyCompany();
        Fact(
            issuer,
            NetIncome,
            55m,
            "2024-01-11",
            "2024-12-30",
            SecFiscalPeriod.FullYear,
            "2025-02-14",
            DocumentType.TenK
        ).FiscalYear = 2025;
        await Db.SaveChangesAsync();
        var noted = new NotedHost(
            Noted(NetIncome, 100m),
            Tax("2024-01-11", "2024-12-31") with
            {
                FiscalYear = 2025,
            },
            Later("2024-12-30") with
            {
                FiscalYear = 2025,
                PeriodStart = new DateOnly(2024, 1, 11),
            }
        );

        (await Statement(noted))
            .Text.Should()
            .Contain(StatementRow("$100,000,000", "2024-12-31"));
        // The history shows the stored figure for the other label, and this one for its own.
        (await History(noted))
            .Capture.NotedRows.Should()
            .ContainSingle()
            .Which.Value.Should()
            .Be(100_000_000m);
    }

    // A later report's column of exactly the statement's day counts as it does without a key, its near day does not.
    [Fact]
    public async Task Statement_AComparativeOfTheExactDay_IsStillChosenByItsFiling()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var column = Later("2024-12-31") with
        {
            FiscalYear = 2025,
            Value = 98_000_000m,
        };
        var near = Later("2024-12-30") with
        {
            FiscalYear = 2025,
            FiledDate = new DateOnly(2025, 6, 1),
        };

        foreach (var order in Orders([Noted(NetIncome, 100m), column, near]))
            (await Statement(new NotedHost(order)))
                .Text.Should()
                .Contain(StatementRow("$98,000,000", "2024-12-31"));
    }

    // The year's own group proves the stored figure's day to be this period's, so no report's column fills the line.
    [Theory]
    [InlineData("NetIncomeLoss")]
    [InlineData("ProfitLoss")]
    public async Task Statement_AFactOnTheYearsOwnNearDay_ComesBeforeAnyColumn(string tag)
    {
        var issuer = YearlyCompany();
        Fact(
            issuer,
            tag == "NetIncomeLoss" ? NetIncome : Concept(tag),
            55m,
            "2024-01-01",
            "2024-12-30",
            SecFiscalPeriod.FullYear,
            "2025-02-14",
            DocumentType.TenK
        ).FiscalYear = 2027;
        await Db.SaveChangesAsync();
        var column = Noted(NetIncome, 98m, start: "2024-01-09") with
        {
            FiscalYear = 2025,
            FiledDate = new DateOnly(2025, 6, 1),
        };

        foreach (var order in Orders([First("2024-12-30"), Later("2024-12-31"), column]))
            (await Statement(new NotedHost(order))).Text.Should().NotContain(Basis);
    }

    [Fact]
    public async Task Statement_AQuartersGroup_GivesTheYearNothing()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var noted = new NotedHost(
            Tax("2024-10-01", "2024-12-31") with
            {
                FiscalPeriod = SecFiscalPeriod.Q4,
            },
            Later("2024-12-30") with
            {
                FiscalPeriod = SecFiscalPeriod.Q4,
                PeriodStart = new DateOnly(2024, 10, 1),
            }
        );

        (await Statement(noted)).Text.Should().Be((await Statement(null)).Text);
        (await Statement(noted, period: "Q4"))
            .Text.Should()
            .Contain($"| Net Income | $99,000,000 | USD | {Basis} | 2024-10-01 | 2024-12-30 |");
    }

    // One filing states the year from 1 and from 2 January. Which of the two is shown decides whether the next
    // report's year from 9 January is near enough to be the same one, so it cannot be the first one listed.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneFilingWithTwoStarts_GivesTheSameRowsInAnyOrder(bool original)
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        NotedFigure[] figures =
        [
            First("2024-12-30"),
            First("2024-12-30") with
            {
                PeriodStart = new DateOnly(2024, 1, 2),
                Value = 101_000_000m,
            },
            First("2024-12-31") with
            {
                Form = DocumentType.EightK,
                Value = 102_000_000m,
            },
            Later("2024-12-30") with
            {
                FiscalYear = 2025,
                PeriodStart = new DateOnly(2024, 1, 2),
                Form = DocumentType.EightK,
            },
            Later("2024-12-31") with
            {
                FiscalYear = 2025,
                PeriodStart = new DateOnly(2024, 1, 9),
                Value = 98_000_000m,
            },
        ];

        (await RowsInAnyOrder(figures, original))
            .Should()
            .Equal((2024, 100_000_000m), (2025, 98_000_000m));
        foreach (var order in Orders(figures))
            (await Statement(new NotedHost(order))).Text.Should().NotContain("$101,000,000");
    }

    // The same choice, where the filing with two starts bears no key but has the dates of a group.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AColumnWithTwoStarts_JoinsTheGroupInAnyOrder(bool original)
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var column = Noted(NetIncome, 98m) with { FiscalYear = 2025 };
        NotedFigure[] figures =
        [
            First("2024-12-30"),
            Later("2024-12-31"),
            column,
            column with
            {
                PeriodStart = new DateOnly(2024, 1, 9),
                Value = 97_000_000m,
            },
        ];

        (await RowsInAnyOrder(figures, original))
            .Should()
            .Equal((2024, original ? 100_000_000m : 99_000_000m));
    }

    // Nothing the host gives tells which of the two amounts is the filing's, so neither is shown, nor a lesser filing's.
    [Fact]
    public async Task OneFilingWithTwoAmountsForTheSameDates_ShowsNeither()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        NotedFigure[] figures =
        [
            First("2024-12-31"),
            First("2024-12-31") with
            {
                Value = 101_000_000m,
            },
            First("2024-12-30") with
            {
                Form = DocumentType.EightK,
            },
        ];
        var warnings = new Warnings<FinancialFactsTools>();

        foreach (var order in Orders(figures))
        {
            (await Statement(new NotedHost(order))).Text.Should().NotContain(Basis);
            (await History(new NotedHost(order))).Text.Should().NotContain(Marker);
        }
        await Facts(noted: new NotedHost(figures), logger: warnings)
            .GetFinancialFact("ACME", "net-income");
        warnings
            .Said.Should()
            .ContainSingle()
            .Which.Should()
            .ContainAll("NetIncomeLoss", "ACME-2025-02-14")
            .And.NotContain(Note);

        // Listed twice with one amount, it is one figure.
        await Shows(
            new NotedHost(figures[0], figures[0] with { DocumentId = null }, figures[2]),
            "$100,000,000",
            original: "$100,000,000"
        );
        // Without a key the first one listed is shown, as before.
        await Shows(new NotedHost(WithoutKeys(figures)), "$100,000,000", original: "$100,000,000");
    }

    // Only the first filing states the tax, and it ends the year a day before the statement does.
    [Fact]
    public async Task Statement_ALineOnlyTheOtherFilingStates_IsShownWithItsOwnEnd()
    {
        Issuer("ACME");
        await Db.SaveChangesAsync();
        var tax = First("2024-12-30") with
        {
            Concept = Noted(Concept("IncomeTaxExpenseBenefit")).Concept,
            Value = 9_000_000m,
        };
        var income = Later("2024-12-31");

        var statement = await Statement(new NotedHost(tax, income));

        statement
            .Text.Should()
            .Contain(StatementRow("$99,000,000", "2024-12-31"))
            .And.Contain($"| Income Tax | $9,000,000 | USD | {Basis} | 2024-01-01 | 2024-12-30 |");
        (await Statement(new NotedHost(WithoutKeys([tax, income]))))
            .Text.Should()
            .NotContain("| Income Tax |");
    }

    /// <summary>The noted rows of the history, which must be the same however the host lists its figures.</summary>
    private async Task<List<(int FiscalYear, decimal Value)>> RowsInAnyOrder(
        NotedFigure[] figures,
        bool original
    )
    {
        List<(int, decimal)> first = null;
        foreach (var order in Orders(figures))
        {
            var history = await History(new NotedHost(order), asOriginallyReported: original);
            var rows = history
                .Capture.NotedRows.Select(row => (row.FiscalYear, row.Value))
                .Order()
                .ToList();
            first ??= rows;
            rows.Should()
                .Equal(first, "listed as {0}", string.Join(", ", order.Select(f => f.Value)));
        }
        return first;
    }

    private static IEnumerable<NotedFigure[]> Orders(NotedFigure[] figures) =>
        figures.Length < 2
            ? [figures]
            : figures.SelectMany(
                (first, at) =>
                    Orders([.. figures.Where((_, index) => index != at)])
                        .Select(rest => (NotedFigure[])[first, .. rest])
            );

    private NotedFigure First(string end) =>
        Noted(NetIncome, 100m, end: end) with
        {
            PeriodGroup = Key,
        };

    private NotedFigure Later(string end) =>
        Noted(NetIncome, 99m, end: end) with
        {
            FiledDate = new DateOnly(2025, 3, 1),
            AccessionNumber = "ACME-2025-03-01",
            PeriodGroup = Key,
        };

    private static NotedFigure Tax(string start, string end) =>
        Noted(Concept("IncomeTaxExpenseBenefit"), 9m, start: start, end: end) with
        {
            PeriodGroup = Key,
        };

    private NotedFigure Quarter(decimal millions, string end) =>
        Noted(NetIncome, millions, SecFiscalPeriod.Q2, "2024-04-01", end) with
        {
            PeriodGroup = Key,
        };

    private static NotedFigure[] WithoutKeys(NotedFigure[] figures) =>
        [.. figures.Select(figure => figure with { PeriodGroup = null })];

    private static string StatementRow(string value, string end) =>
        $"| Net Income | {value} | USD | {Basis} | 2024-01-01 | {end} |";

    private static string HistoryRow(string end, string value) =>
        $"| 2024-01-01 | {end} | 2024 | FY | {value} {Marker} |";

    private async Task Shows(INotedFigureSource noted, string latest, string original)
    {
        (await Statement(noted))
            .Text.Should()
            .Contain($"| Net Income | {latest} | USD | {Basis} |");
        foreach (var (reading, value) in new[] { (false, latest), (true, original) })
        {
            var history = await History(noted, asOriginallyReported: reading);
            history.Capture.NotedRows.Should().ContainSingle();
            history.Text.Should().Contain($"| {value} {Marker} |");
        }
    }
}
