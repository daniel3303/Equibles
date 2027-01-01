using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Mcp;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;
using Equibles.Sec.FinancialFacts.BusinessLogic.NotedFigures;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Captures;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The two readers over a company whose 2024 report restates fiscal 2023 from 100M to 90M, revenue and
/// cost alike, and leaves its quarters of 20M, 25M and 25M as filed.
/// </summary>
public sealed class AsFirstFiledRevenueReadersTests : IDisposable
{
    private const string Marked = "$30,000,000 (derived, as first filed)";

    private readonly EquiblesFinancialDbContext _db = NewDb();
    private readonly FinancialConcept _revenue = Concept("Revenues");
    private readonly FinancialConcept _cost = Concept("CostOfRevenue");

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Series_ARestatedYear_ShowsTheQuarterFirstFiledOnlyWhenOptedIn()
    {
        await SeedRestatedYear();
        // Its report states 2024's fourth quarter, for 2024 recasts the year before and so has no remainder.
        Fact(
            await _db.Set<EquityIssuer>().SingleAsync(),
            _revenue,
            40m,
            "2024-10-01",
            "2024-12-31",
            SecFiscalPeriod.Q4,
            "2025-02-14",
            DocumentType.TenK
        );
        await _db.SaveChangesAsync();

        var today = await Facts(optedIn: false).GetFinancialFact("MOVE", "revenue");
        using var captured = McpResultCapture.Begin();
        var asked = await Facts(optedIn: true).GetFinancialFact("MOVE", "revenue");

        today.Should().NotContain("as first filed").And.NotContain("| 2023 | Q4 |");
        asked.Should().Contain($"| 2023-10-01 | 2023-12-31 | 2023 | Q4 | {Marked} | USD |");
        asked.Should().Contain("| 2023-01-01 | 2023-12-31 | 2023 | FY | $90,000,000 |");
        asked.Should().Contain("need not add up to a restated year");
        // The report stating 2024's quarter puts 2023 at 90M, not at the 100M its quarter comes from.
        captured
            .Get<FinancialFactHistoryCapture>()
            .Rows.Where(row => row.Period == SecFiscalPeriod.Q4)
            .Select(row => (row.FiscalYear, row.AsFirstFiled, row.YearChangeRefusal))
            .Should()
            .Equal(
                (2024, false, ChangeRefusal.FourthQuarterAsFirstFiled),
                (2023, true, (ChangeRefusal?)null)
            );
    }

    [Fact]
    public async Task Series_ConfirmedNineMonths_MarksTheCalculationAndKeepsOriginalReadsFiledOnly()
    {
        var issuer = Issuer("CONFIRM");
        SeedQuarters(issuer, _cost, 2023, share: 0.9m);
        Year(issuer, _cost, 100m, 2023, "2024-02-14");
        SeedQuarters(issuer, _cost, 2023, filedYear: 2024);
        foreach (var filed in new[] { "2023-11-07", "2024-11-12" })
            Fact(
                issuer,
                _cost,
                70m,
                "2023-01-01",
                "2023-09-30",
                SecFiscalPeriod.Q3,
                filed,
                DocumentType.TenQ
            );
        await _db.SaveChangesAsync();

        var tool = Facts(optedIn: true);
        var original = await tool.GetFinancialFact(
            "CONFIRM",
            "cost-of-revenue",
            asOriginallyReported: true
        );
        original.Should().Contain("| 2023 | Q3 |").And.NotContain("| 2023 | Q4 |");

        using var captured = McpResultCapture.Begin();
        await tool.GetFinancialFact("CONFIRM", "cost-of-revenue");
        var fourth = captured
            .Get<FinancialFactHistoryCapture>()
            .Rows.Single(row => row.Period == SecFiscalPeriod.Q4);
        fourth.Value.Should().Be(30_000_000m);
        fourth.Derived.Should().BeTrue();
        fourth.AsFirstFiled.Should().BeFalse();
        fourth.Filed.Should().Be(new DateOnly(2024, 11, 12));
    }

    // Filed figures only, and every other line, read as they did.
    [Theory]
    [InlineData("revenue", true, null)]
    [InlineData("revenue", false, "10-K")]
    [InlineData("cost-of-revenue", false, null)]
    public async Task Series_AnotherReadingOrLine_IsTheSameEitherWay(
        string concept,
        bool original,
        string form
    )
    {
        await SeedRestatedYear();

        var asked = await Facts(optedIn: true)
            .GetFinancialFact("MOVE", concept, form: form, asOriginallyReported: original);

        asked.Should().Contain("| 2023-01-01 | 2023-12-31 | 2023 | FY |");
        asked
            .Should()
            .Be(
                await Facts(optedIn: false)
                    .GetFinancialFact("MOVE", concept, form: form, asOriginallyReported: original)
            );
    }

    // A company with half-years only: a second half is the shown year less the first, and a
    // restated year still has none.
    [Fact]
    public async Task Series_AHalfYearlyCompany_KeepsItsSecondHalf()
    {
        var issuer = Issuer("HALF");
        foreach (var (year, filed) in new[] { (2023, 2023), (2023, 2024), (2024, 2024) })
        {
            Fact(
                issuer,
                _revenue,
                45m,
                $"{year}-01-01",
                $"{year}-06-30",
                SecFiscalPeriod.Q2,
                $"{filed}-08-10",
                DocumentType.SixK
            );
        }
        Year(issuer, _revenue, 100m, 2023, "2024-03-20", DocumentType.TwentyF);
        Year(issuer, _revenue, 90m, 2023, "2025-03-20", DocumentType.TwentyF);
        Year(issuer, _revenue, 110m, 2024, "2025-03-20", DocumentType.TwentyF);
        await _db.SaveChangesAsync();

        var asked = await Facts(optedIn: true).GetFinancialFact("HALF", "revenue");

        asked.Should().Contain("| 2024 | H2 | $65,000,000 (derived) |");
        asked.Should().NotContain("| 2023 | H2 |");
        asked.Should().Be(await Facts(optedIn: false).GetFinancialFact("HALF", "revenue"));
    }

    [Fact]
    public async Task Statement_ARestatedYear_SaysTheBasisOfTheRevenueLineAlone()
    {
        await SeedRestatedYear();

        var today = await Statements(optedIn: false)
            .GetFinancialStatement("MOVE", "income", 2023, "Q4");
        using var captured = McpResultCapture.Begin();
        var asked = await Statements(optedIn: true)
            .GetFinancialStatement("MOVE", "income", 2023, "Q4");

        today.Should().NotContain("$30,000,000");
        asked.Should().Contain("$30,000,000").And.Contain("Derived quarter (as first filed)");
        asked.Should().Contain("need not add up to the restated year");
        captured
            .Get<FinancialStatementCapture>()
            .Lines.Should()
            .ContainSingle()
            .Which.Basis.Should()
            .Be("Derived quarter (as first filed)");
    }

    // Without a year the newest fourth quarter that renders is the answer. A newer year with nothing but its revenue
    // as first filed is not one, so the answer stays the year given without the option.
    [Fact]
    public async Task Statement_NoYearAsked_AnswersWithTheYearShownWithoutTheOption()
    {
        await SeedRestatedYear();
        var issuer = await _db.Set<EquityIssuer>().SingleAsync();
        foreach (var concept in new[] { _revenue, _cost, Concept("NetIncomeLoss") })
        {
            SeedQuarters(issuer, concept, 2022);
            Year(issuer, concept, 95m, 2022, "2023-02-14");
        }
        await _db.SaveChangesAsync();

        var today = await Statements(optedIn: false)
            .GetFinancialStatement("MOVE", "income", period: "Q4");

        today.Should().Contain("FY2022 Q4").And.Contain("$25,000,000");
        (await Statements(optedIn: true).GetFinancialStatement("MOVE", "income", period: "Q4"))
            .Should()
            .Be(today);
    }

    // Another line of the same year makes a statement without the option, and the quarter is added to it.
    [Fact]
    public async Task Statement_NoYearAskedAndAnotherLineRenders_AddsTheQuarter()
    {
        await SeedRestatedYear();
        Fact(
            await _db.Set<EquityIssuer>().SingleAsync(),
            Concept("NetIncomeLoss"),
            5m,
            "2023-10-01",
            "2023-12-31",
            SecFiscalPeriod.Q4,
            "2024-02-14",
            DocumentType.TenK
        );
        await _db.SaveChangesAsync();

        (await Statements(optedIn: true).GetFinancialStatement("MOVE", "income", period: "Q4"))
            .Should()
            .Contain("FY2023 Q4")
            .And.Contain("$30,000,000")
            .And.Contain("$5,000,000");
    }

    // What an earlier rule read of the releases passes no quarter until the year is read again.
    [Fact]
    public async Task BothReaders_AYearLookedUpByAnEarlierVersion_CountsAsNotLookedUp()
    {
        await SeedRestatedYear();
        foreach (var row in await _db.Set<ReleaseStatedRevenue>().ToListAsync())
            row.Version = ReleaseStatedRevenue.CurrentVersion - 1;
        await _db.SaveChangesAsync();

        (await RevenueLine("MOVE", optedIn: true)).Should().BeNull();
        (await Facts(optedIn: true).GetFinancialFact("MOVE", "revenue"))
            .Should()
            .NotContain("as first filed");
    }

    // The next year's figure alone, under the next stamp, shows the only report to be a later one's.
    [Fact]
    public async Task Statement_TheYearsOwnReportIsNotOnRecord_WithholdsTheLine()
    {
        var issuer = Issuer("LATE");
        SeedQuarters(issuer, _revenue, 2023);
        Year(issuer, _revenue, 100m, 2023, "2025-02-14");
        Year(issuer, _revenue, 110m, 2024, "2025-02-14");
        Year(issuer, _revenue, 90m, 2023, "2026-02-14");
        await _db.SaveChangesAsync();

        (await Statements(optedIn: true).GetFinancialStatement("LATE", "income", 2023, "Q4"))
            .Should()
            .NotContain("as first filed");
    }

    // The total's own report is not on record, so it has no quarter as first filed. Without the option another tag
    // of the same year takes the line, also one that states it only since the restatement: with it the line stays that
    // tag's, and no quarter as first filed. A tag that covers a part of the year fills it neither way.
    [Theory]
    [InlineData(40, "2026-02-14", false, null)]
    [InlineData(90, "2026-02-14", false, 20.0)]
    [InlineData(90.1, "2026-02-14", false, 20.1)]
    [InlineData(90, "2025-02-14", false, 20.0)]
    [InlineData(90, "2026-02-14", true, 20.0)]
    public async Task Statement_TheTotalIsWithheld_KeepsTheTagShownWithoutTheOption(
        double otherYear,
        string otherFiled,
        bool quartersRepeated,
        double? today
    )
    {
        var issuer = Issuer("PART");
        SeedQuarters(issuer, _revenue, 2023);
        Year(issuer, _revenue, 100m, 2023, "2025-02-14");
        Year(issuer, _revenue, 110m, 2024, "2025-02-14");
        Year(issuer, _revenue, 90m, 2023, "2026-02-14");
        Year(issuer, _revenue, 90m, 2023, "2027-02-14");
        var other = Concept("RealEstateRevenueNet");
        SeedQuarters(issuer, other, 2023, share: otherYear == 40 ? 0.5m : 1m);
        Year(issuer, other, (decimal)otherYear, 2023, otherFiled);
        if (quartersRepeated)
            SeedQuarters(issuer, other, 2023, filedYear: 2026);
        await _db.SaveChangesAsync();

        foreach (var optedIn in new[] { false, true })
        {
            var line = await RevenueLine("PART", optedIn);
            (line?.Value, line?.AsFirstFiled)
                .Should()
                .Be(((decimal?)today * 1_000_000m, today == null ? null : false));
        }
    }

    // The line is empty without the option. The total's own report is not on record, and the second tag, whose year
    // was restated too, covers a part of it: its quarter as first filed must not fill the line as the total's.
    [Theory]
    [InlineData(0.5, false)]
    [InlineData(1, true)]
    public async Task Statement_TheTotalIsWithheld_OnlyATagOfTheSameYearIsAddedAsFirstFiled(
        double share,
        bool added
    )
    {
        var issuer = Issuer("ADDS");
        SeedQuarters(issuer, _revenue, 2023);
        Year(issuer, _revenue, 100m, 2023, "2025-02-14");
        Year(issuer, _revenue, 110m, 2024, "2025-02-14");
        Year(issuer, _revenue, 90m, 2023, "2026-02-14");
        var other = Concept("RealEstateRevenueNet");
        SeedQuarters(issuer, other, 2023, (decimal)share);
        Year(issuer, other, 100m * (decimal)share, 2023, "2024-02-14");
        Year(issuer, other, 90m * (decimal)share, 2023, "2026-02-14");
        await _db.SaveChangesAsync();

        (await RevenueLine("ADDS", optedIn: false)).Should().BeNull();
        ((await RevenueLine("ADDS", optedIn: true))?.AsFirstFiled == true).Should().Be(added);
    }

    // The total's own report has the year ten times too large, so its quarter is refused. The second tag has
    // the same quarters and states the year only in the report that corrects it, which is what both readers show
    // without the option, so they show it with the option too.
    [Fact]
    public async Task BothReaders_ARefusedQuarter_KeepsTheOneShownWithoutTheOption()
    {
        var issuer = Issuer("BACK");
        SeedQuarters(issuer, _revenue, 2023);
        Year(issuer, _revenue, 900m, 2023, "2024-02-14");
        Year(issuer, _revenue, 90m, 2023, "2025-02-14");
        var other = Concept("RealEstateRevenueNet");
        SeedQuarters(issuer, other, 2023);
        Year(issuer, other, 90m, 2023, "2025-02-14");
        await _db.SaveChangesAsync();

        (await RevenueLine("BACK", optedIn: false)).Value.Should().Be(20_000_000m);
        (await RevenueLine("BACK", optedIn: true))
            .Should()
            .Match<FinancialFactCaptureRow>(row => row.Value == 20_000_000m && !row.AsFirstFiled);
        var today = await Facts(optedIn: false).GetFinancialFact("BACK", "revenue");
        today.Should().Contain("| 2023 | Q4 | $20,000,000 (derived) |");
        (await Facts(optedIn: true).GetFinancialFact("BACK", "revenue")).Should().Be(today);
    }

    // The 2023 report puts 2022 at 70M under a tag new to it; the 2022 report had 80M under the old one.
    [Theory]
    [InlineData(70, false)]
    [InlineData(80, true)]
    public async Task BothReaders_TheOriginalStatesTheYearBeforeUnderANewTag_CompareItWithTheOldOne(
        int restated,
        bool shown
    )
    {
        var issuer = Issuer("TAGS");
        SeedQuarters(issuer, _revenue, 2023);
        Year(issuer, Concept("SalesRevenueNet"), 80m, 2022, "2023-02-14");
        Year(issuer, _revenue, restated, 2022, "2024-02-14");
        Year(issuer, _revenue, 100m, 2023, "2024-02-14");
        Year(issuer, _revenue, 90m, 2023, "2025-02-14");
        await _db.SaveChangesAsync();

        ((await RevenueLine("TAGS", optedIn: true))?.AsFirstFiled == true).Should().Be(shown);
        (await Facts(optedIn: true).GetFinancialFact("TAGS", "revenue"))
            .Contains(Marked)
            .Should()
            .Be(shown);
    }

    // A bank without a revenue tag: both readers take the sum of its two parts as one line.
    [Fact]
    public async Task ABanksSummedTopLine_IsReadAsFirstFiledInBothReaders()
    {
        var issuer = Issuer("BANK");
        _db.Add(_revenue);
        foreach (var tag in new[] { "InterestIncomeExpenseNet", "NoninterestIncome" })
        {
            var part = Concept(tag);
            SeedQuarters(issuer, part, 2023, share: 0.5m);
            Year(issuer, part, 50m, 2023, "2024-02-14");
            Year(issuer, part, 45m, 2023, "2025-02-14");
        }
        Fact(
            issuer,
            Concept("NetIncomeLoss"),
            5m,
            "2023-10-01",
            "2023-12-31",
            SecFiscalPeriod.Q4,
            "2024-02-14",
            DocumentType.TenK
        );
        await _db.SaveChangesAsync();

        (await Facts(optedIn: true).GetFinancialFact("BANK", "revenue")).Should().Contain(Marked);
        (await Facts(optedIn: false).GetFinancialFact("BANK", "revenue"))
            .Should()
            .NotContain("| 2023 | Q4 |");
        (await RevenueLine("BANK", optedIn: false)).Should().BeNull();
        (await RevenueLine("BANK", optedIn: true))
            .Should()
            .Match<FinancialFactCaptureRow>(row => row.Value == 30_000_000m && row.AsFirstFiled);
    }

    // Its Revenues tag covers a tenth of the sum. The statement has no other line of the quarter, so it is read from
    // the first-filed figures alone, and the tag's is no figure shown without the option.
    [Fact]
    public async Task ABankWhoseRevenueTagIsAPart_ReadsItsSumAsFirstFiledInBothReaders()
    {
        var issuer = Issuer("SLICE");
        foreach (
            var (concept, share) in new[]
            {
                (Concept("InterestIncomeExpenseNet"), 0.5m),
                (Concept("NoninterestIncome"), 0.5m),
                (_revenue, 0.1m),
            }
        )
        {
            SeedQuarters(issuer, concept, 2023, share);
            Year(issuer, concept, 100m * share, 2023, "2024-02-14");
            Year(issuer, concept, 90m * share, 2023, "2025-02-14");
        }
        await _db.SaveChangesAsync();

        (await RevenueLine("SLICE", optedIn: false)).Should().BeNull();
        (await RevenueLine("SLICE", optedIn: true))
            .Should()
            .Match<FinancialFactCaptureRow>(row => row.Value == 30_000_000m && row.AsFirstFiled);
        (await Facts(optedIn: true).GetFinancialFact("SLICE", "revenue")).Should().Contain(Marked);
    }

    // Its Revenues tag covers half of the total its 2023 report proves. Where the later report proves the restated
    // total too, that one takes the first one's place, so no quarter comes from a figure the readers do not show.
    // Where it proves nothing, the series keeps the year at the proven total and works the quarter out from it, and
    // the statement compares the figures its quarter comes from, never the restated year it does not come from.
    [Theory]
    [InlineData(true, false, 15)]
    [InlineData(true, true, null)]
    [InlineData(false, true, 30)]
    public async Task BothReaders_ProvenTotalsBesideTheOption_ReadNoQuarterFromAPart(
        bool laterReportProves,
        bool provenTotals,
        int? expected
    )
    {
        var issuer = Issuer("PROVEN");
        var total = Concept("RevenueFromContractWithCustomerExcludingAssessedTax");
        foreach (
            var (concept, share) in new[]
            {
                (_revenue, 0.5m),
                (total, 1m),
                (Concept("GrossProfit"), 0.4m),
                (Concept("CostOfGoodsAndServicesSold"), 0.6m),
            }
        )
        {
            SeedQuarters(issuer, concept, 2023, share);
            Year(issuer, concept, 100m * share, 2023, "2024-02-14");
            if (laterReportProves || concept == total)
                Year(issuer, concept, 90m * share, 2023, "2025-02-14");
        }
        await _db.SaveChangesAsync();

        (await RevenueLine("PROVEN", optedIn: false, provenTotals)).Should().BeNull();
        var line = await RevenueLine("PROVEN", optedIn: true, provenTotals);
        (line?.Value, line?.AsFirstFiled)
            .Should()
            .Be((expected * 1_000_000m, expected == null ? null : true));
        var facts = await Facts(optedIn: true, provenTotals).GetFinancialFact("PROVEN", "revenue");
        if (expected == null)
            facts.Should().NotContain("| 2023 | Q4 |");
        else
            facts.Should().Contain($"| 2023 | Q4 | ${expected},000,000 (derived");
    }

    // Another line restated later: the note must not call the revenue line a latest restatement.
    [Fact]
    public async Task Statement_LinesOfTwoFilings_ExceptsTheFirstFiledLineFromTheRestatementNote()
    {
        await SeedRestatedYear();
        Fact(
            await _db.Set<EquityIssuer>().SingleAsync(),
            Concept("NetIncomeLoss"),
            5m,
            "2023-10-01",
            "2023-12-31",
            SecFiscalPeriod.Q4,
            "2025-02-14",
            DocumentType.TenK
        );
        await _db.SaveChangesAsync();

        (await Statements(optedIn: true).GetFinancialStatement("MOVE", "income", 2023, "Q4"))
            .Should()
            .Contain(
                "latest restatement per line, except revenue as first filed; source filings span"
            );
    }

    // The year's own report states 90 under a second tag beside the 100 it corrects later.
    [Fact]
    public async Task Statement_TheReportStatesTheShownYearUnderAnotherTag_KeepsItsQuarter()
    {
        var issuer = Issuer("SLIP");
        SeedQuarters(issuer, _revenue, 2023);
        Year(issuer, _revenue, 100m, 2023, "2024-02-14");
        Year(issuer, _revenue, 90m, 2023, "2025-02-14");
        var other = Concept("RealEstateRevenueNet");
        SeedQuarters(issuer, other, 2023);
        Year(issuer, other, 90m, 2023, "2024-02-14");
        await _db.SaveChangesAsync();

        (await RevenueLine("SLIP", optedIn: true))
            .Should()
            .Match<FinancialFactCaptureRow>(row => row.Value == 20_000_000m && !row.AsFirstFiled);
    }

    // The filing states the quarter's interest and other income, whose sum is a stated quarter.
    [Fact]
    public async Task Statement_ThePartsStateTheQuarter_KeepsTheirSum()
    {
        await SeedRestatedYear();
        var issuer = await _db.Set<EquityIssuer>().SingleAsync();
        foreach (var tag in new[] { "InterestIncomeExpenseNet", "NoninterestIncome" })
        {
            Fact(
                issuer,
                Concept(tag),
                14m,
                "2023-10-01",
                "2023-12-31",
                SecFiscalPeriod.Q4,
                "2024-02-14",
                DocumentType.TenK
            );
        }
        await _db.SaveChangesAsync();

        (await RevenueLine("MOVE", optedIn: true))
            .Should()
            .Match<FinancialFactCaptureRow>(row => row.Value == 28_000_000m && !row.AsFirstFiled);
    }

    // The report states the fourth quarter's interest income and its amendment the other income, so no one filing
    // gives their sum: the statement reads the quarter the series works out as first filed. A Revenues tag that
    // states the sum itself stays, though the bank's later fee slice keeps it out of the series.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Statement_TwoFilingsStateTheParts_OnlyATaggedTotalIsAStatedQuarter(
        bool tagsTheSum
    )
    {
        var issuer = Issuer("TWICE");
        _db.Add(_revenue);
        var parts = new[] { Concept("InterestIncomeExpenseNet"), Concept("NoninterestIncome") };
        foreach (
            var (part, filed, form) in parts.Zip(
                ["2024-02-14", "2024-03-20"],
                [DocumentType.TenK, DocumentType.TenKa]
            )
        )
        {
            SeedQuarters(issuer, part, 2023, share: 0.5m);
            Year(issuer, part, 50m, 2023, "2024-02-14");
            Year(issuer, part, 45m, 2023, "2025-02-14");
            Year(issuer, part, 60m, 2024, "2025-02-14");
            Fact(issuer, part, 14m, "2023-10-01", "2023-12-31", SecFiscalPeriod.Q4, filed, form);
        }
        if (tagsTheSum)
        {
            Fact(
                issuer,
                _revenue,
                28m,
                "2023-10-01",
                "2023-12-31",
                SecFiscalPeriod.Q4,
                "2024-03-20",
                DocumentType.TenKa
            );
            Year(issuer, _revenue, 30m, 2024, "2025-02-14");
        }
        await _db.SaveChangesAsync();

        (await Facts(optedIn: true).GetFinancialFact("TWICE", "revenue")).Should().Contain(Marked);
        var baseline = await RevenueLine("TWICE", optedIn: false);
        (baseline?.Value).Should().Be(tagsTheSum ? 28_000_000m : null);
        var line = await RevenueLine("TWICE", optedIn: true);
        line.Value.Should().Be(tagsTheSum ? 28_000_000m : 30_000_000m);
        line.AsFirstFiled.Should().Be(!tagsTheSum);
    }

    // Without the option the line is the sum of the two parts' worked-out quarters. The revenue tag's quarter as
    // first filed is another figure, so it does not take the line.
    [Fact]
    public async Task Statement_ThePartsAreWorkedOutToo_KeepsTheirSum()
    {
        await SeedRestatedYear();
        var issuer = await _db.Set<EquityIssuer>().SingleAsync();
        foreach (var tag in new[] { "InterestIncomeExpenseNet", "NoninterestIncome" })
        {
            var part = Concept(tag);
            SeedQuarters(issuer, part, 2023, share: 0.4m);
            Year(issuer, part, 42m, 2023, "2024-02-14");
        }
        await _db.SaveChangesAsync();

        foreach (var optedIn in new[] { false, true })
            (await RevenueLine("MOVE", optedIn))
                .Should()
                .Match<FinancialFactCaptureRow>(row =>
                    row.Value == 28_000_000m && !row.AsFirstFiled
                );
    }

    // The preferred tag's year is restated from 100M to 90M, so its quarter as first filed is 30M. Without the option
    // the line is the other tag's: its year stands and later filings confirm its nine months of 70M. That row keeps
    // its figure, its tag and the confirming filing's day whatever the release states, also at the same amount.
    [Theory]
    [InlineData(100, null)]
    [InlineData(100, 30)]
    [InlineData(100, 44)]
    [InlineData(101, null)]
    [InlineData(101, 30)]
    public async Task Statement_LaterFilingsConfirmTheQuarterShown_KeepsItAndItsDate(
        int confirmedYear,
        int? releaseQuarter
    )
    {
        var issuer = Issuer("CONF");
        SeedQuarters(issuer, _revenue, 2023);
        Year(issuer, _revenue, 100m, 2023, "2024-02-14");
        Year(issuer, _revenue, 90m, 2023, "2025-02-14");
        var other = Concept("RealEstateRevenueNet");
        SeedQuarters(issuer, other, 2023, share: 0.9m);
        SeedQuarters(issuer, other, 2023, filedYear: 2024);
        foreach (var filed in new[] { "2023-11-07", "2024-11-12" })
            Fact(
                issuer,
                other,
                70m,
                "2023-01-01",
                "2023-09-30",
                SecFiscalPeriod.Q3,
                filed,
                DocumentType.TenQ
            );
        Year(issuer, other, confirmedYear, 2023, "2024-02-14");
        if (releaseQuarter is { } quarter)
        {
            var release = _db
                .ChangeTracker.Entries<ReleaseStatedRevenue>()
                .Select(entry => entry.Entity)
                .Single(row => row.PeriodEnd == new DateOnly(2023, 12, 31));
            (release.Unit, release.Quarter, release.Year) = ("USD", quarter, 100m);
        }
        await _db.SaveChangesAsync();

        var today = await RevenueLine("CONF", optedIn: false);
        today
            .Should()
            .Match<FinancialFactCaptureRow>(row =>
                row.Value == (confirmedYear - 70) * 1_000_000m
                && row.Filed == new DateOnly(2024, 11, 12)
                && !row.AsFirstFiled
            );
        (await RevenueLine("CONF", optedIn: true)).Should().BeEquivalentTo(today);
        (await Statements(optedIn: true).GetFinancialStatement("CONF", "income", 2023, "Q4"))
            .Should()
            .Be(
                await Statements(optedIn: false).GetFinancialStatement("CONF", "income", 2023, "Q4")
            );
    }

    // The fourth quarter's report tags a fee and one of the bank's two lines, so nothing on record supports a total.
    // Asking for quarters as first filed neither fills the line nor hides why it is empty.
    [Fact]
    public async Task Statement_OnlyAFeeIsTaggedForTheQuarter_SaysSoWithTheOptionToo()
    {
        await SeedRecorded(
            """
            0000000001-22-000009 10-K 2022-02-24 2021-10-01 2021-12-31 2021 Q4 NII=127554 FEE=9758 AFTER=137810 COST=92624
            """
        );

        var today = await Statements(optedIn: false)
            .GetFinancialStatement("RECORDED", "income", 2021, "Q4");

        today
            .Should()
            .Contain("Revenue is left out although the filing tags some")
            .And.NotContain("| Revenue |");
        (await Statements(optedIn: true).GetFinancialStatement("RECORDED", "income", 2021, "Q4"))
            .Should()
            .Be(today);
    }

    // Two reports state the quarter's two lines, one each. Such a sum is the series' alone, and beside a year on another
    // basis the series shows none, so neither reading of the statement may pick it from the period's own lines.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Statement_ASumOnlyTwoReportsProve_ShowsOnlyWhereTheSeriesDoes(bool otherBasis)
    {
        var quarter = RecordedBankQuarters
            .SplitQuarter.Replace("2011-04-01 2011-06-30 2011 Q2", "2011-10-01 2011-12-31 2011 Q4")
            .Replace("10-Q 2011-08-08", "10-Q 2012-02-08");
        await SeedRecorded(
            otherBasis
                ? "0000000001-12-000001 10-K 2012-03-12 2011-01-01 2011-12-31 2011 FY REV=90000\n"
                    + quarter
                : quarter
        );

        foreach (var optedIn in new[] { false, true })
            (await RevenueLine("RECORDED", optedIn, year: 2011))
                ?.Value.Should()
                .Be(otherBasis ? null : 17_283_000m);
        (await RevenueLine("RECORDED", optedIn: true, year: 2011) == null).Should().Be(otherBasis);
    }

    // The year-end report tags interest income as net in every quarter, so no filing states both lines soundly and the
    // sums rest on what its other lines prove.
    [Fact]
    public async Task BankRevenueSeries_NoFilingStatesBothLines_ReadsTheProvenSums()
    {
        var issuer = await SeedRecorded(
            string.Join(
                '\n',
                RecordedBankQuarters
                    .StBancorpTwoYears.Split('\n')
                    .Where(row => row.Contains("0001193125-14-063033") && row.Contains(" 2013 Q"))
            )
        );
        var facts = new StatementFactRepository(_db);
        var concepts = new FinancialConceptRepository(_db);
        var bank = await BankTopLineFacts.Load(facts, concepts, issuer.Id);
        bank.StatesBothParts.Should().BeFalse();

        var rows = await BankRevenueSeries.LoadWithReplacedYears(
            facts,
            bank,
            [],
            ComparableRevenueTotals.None,
            issuer.Id,
            FirstFiledReleaseChecks.NoStore,
            statements: null,
            AnnualFactRows.Empty,
            canFill: null,
            yearsFromReports: issuer.FiscalYearsFromReports
        );

        foreach (var reading in new[] { rows.Today, rows.WithFirstFiled })
            reading
                .Single(row => row.FiscalPeriod == SecFiscalPeriod.Q4)
                .Value.Should()
                .Be(46_966_000m);
        rows.ReplacedYears.Should().BeEmpty();
        (
            await BankRevenueSeries.LoadReported(
                facts,
                concepts,
                null,
                issuer.Id,
                2013,
                SecFiscalPeriod.Q4,
                yearsFromReports: issuer.FiscalYearsFromReports
            )
        )
            .Value.Should()
            .Be(46_966_000m);
    }

    // A figure the host holds outside its facts is what the statement shows for the quarter without the option, so the
    // quarter as first filed does not take its place, nor hide the period it alone makes a statement of.
    [Fact]
    public async Task Statement_AHostNotesTheQuarter_ShowsItInsteadOfTheQuarterFirstFiled()
    {
        await SeedRestatedYear();
        var host = new NotedRevenueHost(_revenue.Tag, 77m);

        foreach (var year in new int?[] { 2023, null })
        {
            var statement = await Statements(optedIn: false, noted: host)
                .GetFinancialStatement("MOVE", "income", year, "Q4");
            statement.Should().Contain("FY2023 Q4").And.Contain("$77,000,000");
            (
                await Statements(optedIn: true, noted: host)
                    .GetFinancialStatement("MOVE", "income", year, "Q4")
            )
                .Should()
                .Be(statement);
        }
    }

    [Fact]
    public async Task Series_AHostNotesTheQuarter_ShowsItInsteadOfTheQuarterFirstFiled()
    {
        await SeedRestatedYear();
        var host = new NotedRevenueHost(_revenue.Tag, 77m);

        var history = await Facts(optedIn: false, noted: host).GetFinancialFact("MOVE", "revenue");
        history.Should().Contain($"$77,000,000 {NotedRevenueHost.Marker}");
        (await Facts(optedIn: true, noted: host).GetFinancialFact("MOVE", "revenue"))
            .Should()
            .Be(history);
    }

    // A filter that cuts every row still names what is on record, the same with the option as without it.
    [Fact]
    public async Task Series_AHostNotesTheQuarterAndTheFormCutsEveryRow_NamesTheSameRecord()
    {
        await SeedRestatedYear();
        var host = new NotedRevenueHost(_revenue.Tag, 77m, form: DocumentType.EightK);

        var without = await Facts(optedIn: false, noted: host)
            .GetFinancialFact("MOVE", "revenue", form: "20-F");

        without.Should().Contain("Q4").And.Contain("8-K");
        (await Facts(optedIn: true, noted: host).GetFinancialFact("MOVE", "revenue", form: "20-F"))
            .Should()
            .Be(without);
    }

    // The noted figure is another line's, so the quarter is added to the statement that figure makes.
    [Theory]
    [InlineData(2023)]
    [InlineData(null)]
    public async Task Statement_AHostNotesAnotherLine_AddsTheQuarterBesideIt(int? year)
    {
        await SeedRestatedYear();
        _db.Add(Concept("NetIncomeLoss"));
        await _db.SaveChangesAsync();
        var host = new NotedRevenueHost("NetIncomeLoss", 7m);

        (
            await Statements(optedIn: false, noted: host)
                .GetFinancialStatement("MOVE", "income", year, "Q4")
        )
            .Should()
            .Contain("FY2023 Q4")
            .And.Contain("$7,000,000")
            .And.NotContain("$30,000,000");
        (
            await Statements(optedIn: true, noted: host)
                .GetFinancialStatement("MOVE", "income", year, "Q4")
        )
            .Should()
            .Contain("FY2023 Q4")
            .And.Contain("$7,000,000")
            .And.Contain("$30,000,000")
            .And.Contain("Derived quarter (as first filed)");
    }

    // A noted figure of another year neither moves nor hides the quarter.
    [Fact]
    public async Task Series_AHostNotesAnotherYear_ShowsBoth()
    {
        await SeedRestatedYear();

        (
            await Facts(optedIn: true, noted: new NotedRevenueHost(_revenue.Tag, 77m, 2022))
                .GetFinancialFact("MOVE", "revenue")
        )
            .Should()
            .Contain(Marked)
            .And.Contain($"$77,000,000 {NotedRevenueHost.Marker}");
    }

    private async Task<FinancialFactCaptureRow> RevenueLine(
        string ticker,
        bool optedIn,
        bool provenTotals = false,
        int year = 2023
    )
    {
        using var captured = McpResultCapture.Begin();
        await Statements(optedIn, provenTotals).GetFinancialStatement(ticker, "income", year, "Q4");
        return captured
            .Get<FinancialStatementCapture>()
            ?.Lines.SingleOrDefault(line => line.Concept == "revenue")
            ?.Fact;
    }

    private async Task<EquityIssuer> SeedRecorded(string rows)
    {
        var issuer = Issuer("RECORDED");
        var concepts = new Dictionary<string, FinancialConcept>();
        foreach (var (tag, fact) in RecordedBankQuarters.Read(rows))
        {
            if (!concepts.TryGetValue(tag, out var concept))
                concepts[tag] = concept = Concept(tag);
            fact.EquityIssuerId = issuer.Id;
            fact.FinancialConcept = concept;
            _db.Add(fact);
        }
        await _db.SaveChangesAsync();
        return issuer;
    }

    private async Task SeedRestatedYear()
    {
        var issuer = Issuer("MOVE");
        foreach (var concept in new[] { _revenue, _cost })
        {
            foreach (var year in new[] { 2023, 2024 })
                SeedQuarters(issuer, concept, year);
            Year(issuer, concept, 100m, 2023, "2024-02-14");
            Year(issuer, concept, 90m, 2023, "2025-02-14");
            Year(issuer, concept, 110m, 2024, "2025-02-14");
        }
        await _db.SaveChangesAsync();
    }

    private void SeedQuarters(
        EquityIssuer issuer,
        FinancialConcept concept,
        int year,
        decimal share = 1m,
        int? filedYear = null
    )
    {
        foreach (
            var (value, start, end, period, filed) in new[]
            {
                (20m, "01-01", "03-31", SecFiscalPeriod.Q1, "05-08"),
                (25m, "04-01", "06-30", SecFiscalPeriod.Q2, "08-08"),
                (25m, "07-01", "09-30", SecFiscalPeriod.Q3, "11-07"),
            }
        )
        {
            Fact(
                issuer,
                concept,
                value * share,
                $"{year}-{start}",
                $"{year}-{end}",
                period,
                $"{filedYear ?? year}-{filed}",
                DocumentType.TenQ
            );
        }
    }

    private void Year(
        EquityIssuer issuer,
        FinancialConcept concept,
        decimal millions,
        int year,
        string filed,
        DocumentType form = null
    ) =>
        Fact(
            issuer,
            concept,
            millions,
            $"{year}-01-01",
            $"{year}-12-31",
            SecFiscalPeriod.FullYear,
            filed,
            form ?? DocumentType.TenK
        );

    private void Fact(
        EquityIssuer issuer,
        FinancialConcept concept,
        decimal millions,
        string start,
        string end,
        SecFiscalPeriod period,
        string filed,
        DocumentType form
    ) =>
        _db.Add(
            new FinancialFact
            {
                EquityIssuerId = issuer.Id,
                FinancialConcept = concept,
                Unit = "USD",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = DateOnly.Parse(start),
                PeriodEnd = DateOnly.Parse(end),
                Value = millions * 1_000_000m,
                FiscalYear = DateOnly.Parse(end).Year,
                FiscalPeriod = period,
                Form = form,
                FiledDate = DateOnly.Parse(filed),
                AccessionNumber = $"{issuer.Cik}-{filed}",
                DimensionsKey = "",
            }
        );

    private FinancialFactsTools Facts(
        bool optedIn,
        bool provenTotals = false,
        INotedFigureSource noted = null
    ) =>
        new(
            new StatementFactRepository(_db),
            new FinancialConceptRepository(_db),
            new EquityIssuerRepository(_db),
            new StockSplitRepository(_db),
            null,
            NullLogger<FinancialFactsTools>.Instance,
            asFirstFiledRevenueOptIn: optedIn
                ? new AsFirstFiledRevenueQuarterOptIn(ShowsUnchecked: true)
                : null,
            statedRevenueRepository: new ReleaseStatedRevenueRepository(_db),
            revenueTotalsOptIn: provenTotals ? new RevenueTotalsOptIn() : null,
            notedFigureSource: noted
        );

    private FinancialStatementTools Statements(
        bool optedIn,
        bool provenTotals = false,
        INotedFigureSource noted = null
    ) =>
        new(
            new StatementFactRepository(_db),
            new FinancialConceptRepository(_db),
            new EquityIssuerRepository(_db),
            new StockSplitRepository(_db),
            null,
            NullLogger<FinancialStatementTools>.Instance,
            asFirstFiledRevenueOptIn: optedIn
                ? new AsFirstFiledRevenueQuarterOptIn(ShowsUnchecked: true)
                : null,
            statedRevenueRepository: new ReleaseStatedRevenueRepository(_db),
            revenueTotalsOptIn: provenTotals ? new RevenueTotalsOptIn() : null,
            notedFigureSource: noted
        );

    private EquityIssuer Issuer(string ticker)
    {
        var issuer = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: ticker + " Company",
            Cik: ticker
        );
        _db.Add(issuer);
        // Looked up, with no release that states the quarter: these tests are about the rule itself.
        foreach (var year in new[] { 2022, 2023, 2024 })
            _db.Add(
                new ReleaseStatedRevenue
                {
                    EquityIssuerId = issuer.Id,
                    PeriodEnd = new DateOnly(year, 12, 31),
                    Version = ReleaseStatedRevenue.CurrentVersion,
                    TextsFingerprint = "none",
                }
            );
        return issuer;
    }

    private static FinancialConcept Concept(string tag) =>
        new()
        {
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = tag,
            Label = tag,
        };

    private static EquiblesFinancialDbContext NewDb()
    {
        var db = new EquiblesFinancialDbContext(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
                new FinancialFactsTestModuleConfiguration(),
                new ReportedStatementsTestModuleConfiguration(),
            }
        );
        db.Database.EnsureCreated();
        return db;
    }
}
