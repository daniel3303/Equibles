using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

public partial class PerShareCurrencyExtractionTests
{
    [Theory]
    [InlineData("AED", "EUR", false)]
    [InlineData("AED", "EUR", true)]
    [InlineData("EUR", "AED", false)]
    [InlineData("EUR", "AED", true)]
    public async Task Extract_InlineRefusalMovesCurrency_PreservesTheJsonStatementSlot(
        string previousCurrency,
        string currentCurrency,
        bool jsonFirst
    )
    {
        var page = new EsefPerShareReport().Money("Revenue", 2025, "6");
        if (currentCurrency == "AED")
            page.Text("Basic earnings per share (AED)");
        var inline = await Seed(
            2025,
            page.PerShare(Eps, 2025, "0,79", scale: 3).Build(Lei, "EUR", "AED")
        );
        var copy = await Seed(2025, Json(Lei, Eps, 2025, "790", "AED"), XbrlType.JsonXbrl);
        var statement = await SeedInheritedRefusal(inline, copy, previousCurrency + "/shares");

        if (jsonFirst)
        {
            await ExtractTwice(copy);
            await AssertFacts(Facts(copy), statement);
        }

        await ExtractTwice(inline);

        await AssertFacts(Facts(copy), statement);
        await DbContext.Entry(copy).ReloadAsync();
        copy.XbrlFactsVersion.Should().Be(0);
        copy.XbrlFactsAttempts.Should().Be(0);

        await ExtractTwice(copy);
        await ExtractTwice(inline);

        await AssertFacts(Facts(copy), statement);
        var refusals = await DbContext
            .Set<FinancialFactRefusal>()
            .AsNoTracking()
            .OrderBy(row => row.FiledDate)
            .ToListAsync();
        refusals
            .Should()
            .HaveCount(2)
            .And.OnlyContain(row =>
                row.Unit == currentCurrency + "/shares"
                && row.Source == FinancialFactSource.FilingXbrl
                && row.Value == 790m
                && row.Rule == nameof(PerShareScaleRule.UnprovenPerShareScale)
            );
        refusals
            .Select(row => row.DocumentId)
            .Should()
            .BeEquivalentTo(new Guid?[] { inline.Id, copy.Id });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Extract_InlineRefusalBecomesUnreadable_PreservesTheJsonStatementSlot(
        bool jsonFirst
    )
    {
        var page = new EsefPerShareReport()
            .Money("Revenue", 2025, "6")
            .DotDecimal(Eps, 2025, "7,9,0");
        var inline = await Seed(2025, page.Build(Lei));
        var copy = await Seed(2025, Json(Lei, Eps, 2025, "790", "EUR"), XbrlType.JsonXbrl);
        var statement = await SeedInheritedRefusal(inline, copy, "EUR/shares");

        if (jsonFirst)
        {
            await ExtractTwice(copy);
            await AssertFacts(Facts(copy), statement);
        }

        await ExtractTwice(inline);
        await AssertFacts(Facts(copy), statement);

        await ExtractTwice(copy);
        await ExtractTwice(inline);

        await AssertFacts(Facts(copy), statement);
        var refusal = await DbContext
            .Set<FinancialFactRefusal>()
            .AsNoTracking()
            .SingleAsync(row => row.DocumentId == inline.Id);
        refusal.Source.Should().Be(FinancialFactSource.FilingXbrl);
        refusal.Rule.Should().Be(nameof(UnreadableFigureRule.UnreadableFigure));
    }

    [Fact]
    public async Task Extract_FormerInlineReportIsReclassified_PreservesTheJsonStatementSlot()
    {
        var inline = await Seed(2025, Report().Build(Lei));
        var copy = await Seed(2025, Json(Lei, Eps, 2025, "790", "AED"), XbrlType.JsonXbrl);
        var other = await Seed(
            2026,
            new EsefPerShareReport().Money("Revenue", 2026, "6").Build(Lei)
        );
        var statement = await SeedInheritedRefusal(inline, copy, "AED/shares");
        var otherCurrency = await Store(
            copy,
            Eps,
            2025,
            0.79m,
            "EUR/shares",
            FinancialFactSource.ReportedStatement
        );
        inline.DocumentType = DocumentType.TenK;
        await DbContext.SaveChangesAsync();

        await ExtractTwice(other);
        await AssertFacts(Facts(copy), statement, otherCurrency);

        await ExtractTwice(copy);
        await AssertFacts(Facts(copy), statement, otherCurrency);
        var refusal = await DbContext
            .Set<FinancialFactRefusal>()
            .AsNoTracking()
            .SingleAsync(row => row.DocumentId == copy.Id);
        refusal.Unit.Should().Be("EUR/shares");
        refusal.Rule.Should().Be(nameof(PerShareScaleRule.UnprovenPerShareScale));
    }

    [Fact]
    public async Task Extract_InlineVerdictPrecedesFilingFormChange_CannotSettleTheJsonCopy()
    {
        var inline = await Seed(2025, Report().Build(Lei));
        var copy = await Seed(2025, Json(Lei, Eps, 2025, "790", "EUR"), XbrlType.JsonXbrl);
        var other = await Seed(
            2026,
            new EsefPerShareReport().Money("Revenue", 2026, "6").Build(Lei)
        );
        var statement = await SeedInheritedRefusal(inline, copy, "EUR/shares");
        const string evidence =
            """{"fault":"FiledScale","scale":3,"proof":"OtherFiling","corrected":0.79}""";
        await DbContext
            .Set<FinancialFactRefusal>()
            .Where(row => row.DocumentId == inline.Id)
            .ExecuteUpdateAsync(setters =>
                setters
                    .SetProperty(row => row.Rule, nameof(PerShareScaleRule.CorrectedPerShareScale))
                    .SetProperty(row => row.Evidence, evidence)
            );
        inline.DocumentType = DocumentType.EsefReport;
        await DbContext.SaveChangesAsync();

        await ExtractTwice(other);
        await AssertFacts(Facts(copy), statement);

        await ExtractTwice(copy);
        await AssertFacts(Facts(copy), statement);
    }

    [Fact]
    public async Task Extract_LaterFilingProvesInlineCorrection_ReplacesTheJsonStatementSlot()
    {
        var inline = await Seed(
            2025,
            new EsefPerShareReport().PerShare(Eps, 2025, "0,79", scale: 3).Build(Lei)
        );
        var copy = await Seed(2025, Json(Lei, Eps, 2025, "790", "EUR"), XbrlType.JsonXbrl);
        var later = await Seed(2026, Report().Build(Lei));
        var statement = await SeedInheritedRefusal(inline, copy, "EUR/shares");
        await ExtractTwice(copy);
        await AssertFacts(Facts(copy), statement);

        await ExtractTwice(later);

        var corrected = await Facts(copy).SingleAsync();
        corrected.Id.Should().Be(statement.Id);
        corrected.DocumentId.Should().Be(copy.Id);
        corrected.Source.Should().Be(FinancialFactSource.FilingXbrl);
        corrected.Value.Should().Be(0.79m);
        corrected.Form.Should().Be(copy.DocumentType);
        corrected.FiledDate.Should().Be(copy.ReportingDate);
        corrected.PeriodType.Should().Be(FactPeriodType.Duration);
        corrected.FiscalYear.Should().Be(2025);
        corrected.FiscalPeriod.Should().Be(SecFiscalPeriod.FullYear);
        corrected.Frame.Should().BeNull();
        corrected.Decimals.Should().BeNull();
        await ExtractTwice(copy);
        await AssertFacts(Facts(copy), corrected);
    }

    private async Task<FinancialFact> SeedInheritedRefusal(
        Document inline,
        Document copy,
        string unit
    )
    {
        inline.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        copy.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        copy.XbrlFactsAttempts = 2;
        await StoreConcept(Eps);
        var earlier = await Store(inline, Eps, 2025, 790m, unit, FinancialFactSource.FilingXbrl);
        await Refuse(
            earlier,
            nameof(PerShareScaleRule.UnprovenPerShareScale),
            """{"fault":"FiledScale","scale":3}"""
        );
        await Facts(inline).ExecuteDeleteAsync();
        var statement = await Store(
            copy,
            Eps,
            2025,
            0.79m,
            unit,
            FinancialFactSource.ReportedStatement,
            fact =>
            {
                fact.FiledDate = copy.ReportingDate.AddDays(-1);
                fact.Frame = "CY2025";
                fact.Decimals = 4;
            }
        );
        var withheld = statement.Restamped(2025, SecFiscalPeriod.FullYear);
        withheld.Source = FinancialFactSource.FilingXbrl;
        withheld.Value = 790m;
        withheld.Frame = null;
        withheld.FiledDate = copy.ReportingDate;
        await Refuse(
            withheld,
            nameof(PerShareScaleRule.UnprovenPerShareScale),
            """{"fault":"FiledScale","scale":3,"proof":"InlineCopy"}"""
        );
        return statement;
    }

    [Theory]
    [InlineData(FinancialFactSource.ReportedStatement)]
    [InlineData(FinancialFactSource.ExchangeDisclosure)]
    [InlineData((FinancialFactSource)99)]
    public async Task Extract_MatchingRowsOfAnotherSource_KeepsFactAndRefusal(
        FinancialFactSource source
    )
    {
        var report = await Seed(2025, Report().Build(Lei, "EUR", "AED"));
        var sec = await Seed(2025, Report().Build(Lei), edition: 1);
        sec.DocumentType = DocumentType.TenK;
        await StoreConcept(Eps);
        var foreign = await Store(report, Eps, 2025, 0.79m, "AED/shares", source);
        var control = await Store(sec, Eps, 2025, 0.79m, "AED/shares", source);
        var refusal = await Refuse(foreign, nameof(PerShareScaleRule.UnprovenPerShareScale));

        await ExtractTwice(report);

        (await Stored(report))
            .Should()
            .Equal($"{Eps} 2025 0.79 AED/shares", $"{Eps} 2025 0.79 EUR/shares");
        (await Facts(report).SingleAsync(row => row.Unit == foreign.Unit))
            .Should()
            .BeEquivalentTo(
                foreign,
                options =>
                    options
                        .Excluding(row => row.Issuer)
                        .Excluding(row => row.Document)
                        .Excluding(row => row.FinancialConcept)
            );
        await AssertFacts(Facts(sec), control);
        await AssertRefusals(refusal);
    }

    [Fact]
    public async Task Extract_UnreadableMoney_KeepsMatchingStatementFactAndRefusal()
    {
        const string revenue = "Revenue";
        var report = await Seed(
            2025,
            new EsefPerShareReport()
                .DotDecimal(revenue, 2025, "1,234,56")
                .Build(Lei)
                .Replace("unitRef=\"eps\"", "unitRef=\"eur\"")
        );
        await StoreConcept(revenue);
        var fact = await Store(
            report,
            revenue,
            2025,
            123456m,
            "EUR",
            FinancialFactSource.ReportedStatement
        );
        var refusal = await Refuse(fact, nameof(PerShareScaleRule.UnprovenPerShareScale));

        await ExtractTwice(report);

        await AssertFacts(DbContext.Set<FinancialFact>().AsNoTracking(), fact);
        await AssertRefusals(refusal);
    }

    [Fact]
    public async Task Extract_UnreadableMoneyRefusalKeyHeldByAnotherSource_KeepsEarlierFact()
    {
        const string revenue = "Revenue";
        var report = await Seed(
            2025,
            new EsefPerShareReport()
                .DotDecimal(revenue, 2025, "1,234,56")
                .Build(Lei)
                .Replace("unitRef=\"eps\"", "unitRef=\"eur\"")
        );
        await StoreConcept(revenue);
        var fact = await Store(
            report,
            revenue,
            2025,
            123456m,
            "EUR",
            FinancialFactSource.CompanyFacts
        );
        var refusal = await Refuse(fact, nameof(UnreadableFigureRule.UnreadableFigure));
        refusal.Source = FinancialFactSource.ReportedStatement;
        await DbContext.SaveChangesAsync();

        await ExtractTwice(report);

        await AssertFacts(DbContext.Set<FinancialFact>().AsNoTracking(), fact);
        await AssertRefusals(refusal);
    }

    [Fact]
    public async Task Extract_StructuredValueSupersedesStatementFill_TakesFilingProvenance()
    {
        var report = await Seed(2025, Report().Build(Lei, "EUR", "AED"));
        await StoreConcept(Eps);
        var fill = await Store(
            report,
            Eps,
            2025,
            7m,
            "EUR/shares",
            FinancialFactSource.ReportedStatement,
            fact =>
            {
                fact.FiledDate = report.ReportingForDate;
                fact.PeriodType = FactPeriodType.Instant;
                fact.Frame = "CY2025";
                fact.Decimals = 0;
                fact.FiscalYear = 2024;
            }
        );
        await Store(report, Eps, 2025, 0.79m, "AED/shares", FinancialFactSource.CompanyFacts);

        await ExtractTwice(report);

        var fact = await Facts(report).SingleAsync();
        fact.Id.Should().Be(fill.Id);
        fact.Source.Should().Be(FinancialFactSource.FilingXbrl);
        fact.Value.Should().Be(0.79m);
        fact.Decimals.Should().Be(2);
        fact.Frame.Should().BeNull();
        fact.PeriodType.Should().Be(FactPeriodType.Duration);
        fact.FiscalYear.Should().Be(2025);
        fact.FiledDate.Should().Be(report.ReportingDate);
    }

    [Fact]
    public async Task Extract_RecoveredYearEnd_RefreshesLegacyEsefIdentityAndKeepsExchangeDisclosure()
    {
        var report = await Seed(2024, await Excerpt("atalaya-2024"), lei: "549300QNQPXVRXGXOX56");
        report.Issuer.FiscalYearEndMonthChangedAt = new DateTime(
            2026,
            1,
            1,
            0,
            0,
            0,
            DateTimeKind.Utc
        );
        await StoreConcept(Proposed);
        report.Issuer.FiscalYearEndFromReports.Should().BeTrue();
        var legacy = await Store(
            report,
            Proposed,
            2024,
            0.03m,
            "USD/shares",
            FinancialFactSource.CompanyFacts,
            fact =>
            {
                fact.FiscalYear = 2023;
                fact.FiscalPeriod = SecFiscalPeriod.Q3;
            }
        );
        var disclosure = await Store(
            report,
            Proposed,
            2023,
            0.04m,
            "USD/shares",
            FinancialFactSource.ExchangeDisclosure,
            fact =>
            {
                fact.FiscalYear = 2022;
                fact.FiscalPeriod = SecFiscalPeriod.Q3;
                fact.Decimals = -2;
                fact.Frame = "CY2023";
            }
        );

        legacy.FiscalYear = 2024;
        legacy.FiscalPeriod = SecFiscalPeriod.FullYear;
        legacy.Decimals = 2;
        await Extract(report);
        await AssertFacts(Facts(report), legacy, disclosure);
        await Extract(report);
        await AssertFacts(Facts(report), legacy, disclosure);
    }

    [Theory]
    [InlineData(FinancialFactSource.ReportedStatement, true)]
    [InlineData(FinancialFactSource.ExchangeDisclosure, false)]
    [InlineData((FinancialFactSource)99, false)]
    public async Task Extract_ReplacementKeyOccupiedByUnrelatedFact_LeavesBothRows(
        FinancialFactSource source,
        bool differentDocument
    )
    {
        var report = await Seed(2025, Report().Build(Lei, "EUR", "AED"));
        var other = await Seed(2024, Report().Build(Lei));
        await StoreConcept(Eps);
        var legacy = await Store(
            report,
            Eps,
            2025,
            0.79m,
            "AED/shares",
            FinancialFactSource.CompanyFacts
        );
        var collision = await Store(
            report,
            Eps,
            2025,
            0.79m,
            "EUR/shares",
            source,
            fact =>
            {
                if (differentDocument)
                    fact.DocumentId = other.Id;
                fact.Decimals = -2;
                fact.FiscalYear = 2023;
            }
        );

        await ExtractTwice(report);

        await AssertFacts(
            DbContext.Set<FinancialFact>().AsNoTracking().Where(f => f.Unit.EndsWith("/shares")),
            legacy,
            collision
        );
    }

    [Fact]
    public async Task Extract_WithheldReplacement_KeepsMatchingStatementAndRecordsStructuredRefusal()
    {
        var report = await Seed(
            2025,
            new EsefPerShareReport()
                .Money("Revenue", 2025, "6")
                .PerShare(Eps, 2025, "0,79", scale: 3)
                .Build(Lei, "EUR", "AED")
        );
        await StoreConcept(Eps);
        var earlier = await Store(
            report,
            Eps,
            2025,
            790m,
            "AED/shares",
            FinancialFactSource.CompanyFacts
        );
        var fill = await Store(
            report,
            Eps,
            2025,
            790m,
            "EUR/shares",
            FinancialFactSource.ReportedStatement
        );
        var hostRefusal = await Refuse(fill, nameof(PerShareScaleRule.CorrectedPerShareScale));
        await Refuse(earlier, nameof(PerShareScaleRule.UnprovenPerShareScale));

        await ExtractTwice(report);

        await AssertFacts(Facts(report), fill);
        var refusals = await DbContext.Set<FinancialFactRefusal>().AsNoTracking().ToListAsync();
        refusals
            .Should()
            .HaveCount(2)
            .And.ContainEquivalentOf(
                hostRefusal,
                options =>
                    options.Excluding(row => row.Issuer).Excluding(row => row.FinancialConcept)
            );
        refusals
            .Should()
            .Contain(row =>
                row.Source == FinancialFactSource.FilingXbrl
                && row.Unit == "EUR/shares"
                && row.Value == 790m
            );
    }

    [Fact]
    public async Task Extract_HostRefusalOccupiesSameRuleKey_KeepsLedgerAndExistingFact()
    {
        var report = await Seed(
            2025,
            new EsefPerShareReport().PerShare(Eps, 2025, "0,79", scale: 3).Build(Lei)
        );
        await StoreConcept(Eps);
        var fill = await Store(
            report,
            Eps,
            2025,
            790m,
            "EUR/shares",
            FinancialFactSource.ReportedStatement
        );
        var hostRefusal = await Refuse(fill, nameof(PerShareScaleRule.UnprovenPerShareScale));

        await ExtractTwice(report);

        await AssertFacts(Facts(report), fill);
        await AssertRefusals(hostRefusal);
    }

    [Fact]
    public async Task Extract_ScaleSettledByLaterFiling_ReplacesStatementFill()
    {
        var scaled = await Seed(
            2025,
            new EsefPerShareReport().PerShare(Eps, 2025, "0,79", scale: 3).Build(Lei)
        );
        var later = await Seed(2026, Report().Build(Lei));
        var statement = await Seed(2024, Report().Build(Lei));
        await StoreConcept(Eps);
        var fill = await Store(
            scaled,
            Eps,
            2025,
            790m,
            "EUR/shares",
            FinancialFactSource.ReportedStatement
        );
        var witness = await Store(
            statement,
            Eps,
            2025,
            0.79m,
            "EUR/shares",
            FinancialFactSource.ReportedStatement
        );

        await ExtractTwice(scaled);

        await AssertFacts(Facts(scaled), fill);
        var withheld = await DbContext.Set<FinancialFactRefusal>().AsNoTracking().SingleAsync();
        withheld.Source.Should().Be(FinancialFactSource.FilingXbrl);
        withheld.Rule.Should().Be(nameof(PerShareScaleRule.UnprovenPerShareScale));

        await ExtractTwice(later);

        var corrected = await Facts(scaled).SingleAsync();
        corrected.Source.Should().Be(FinancialFactSource.FilingXbrl);
        corrected.Value.Should().Be(0.79m);
        corrected.FiledDate.Should().Be(scaled.ReportingDate);
        corrected.Decimals.Should().BeNull();
        await AssertFacts(Facts(statement), witness);
        (await DbContext.Set<FinancialFactRefusal>().AsNoTracking().SingleAsync())
            .Rule.Should()
            .Be(nameof(PerShareScaleRule.CorrectedPerShareScale));
    }

    [Fact]
    public async Task Extract_StatementFiguresInInlineAndJsonCopies_AreNeitherEvidenceNorReplayTriggers()
    {
        var inline = await Seed(2025, Report().Build(Lei, "EUR", "AED"));
        var copy = await Seed(2025, Json(Lei, Eps, 2025, "0.79", "AED"), XbrlType.JsonXbrl);
        copy.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        await StoreConcept(Eps);
        var onPage = await Store(
            inline,
            Eps,
            2025,
            0.79m,
            "AED/shares",
            FinancialFactSource.ReportedStatement
        );
        var inCopy = await Store(
            copy,
            Eps,
            2025,
            0.79m,
            "AED/shares",
            FinancialFactSource.ReportedStatement
        );
        var pageRefusal = await Refuse(onPage, nameof(PerShareScaleRule.UnprovenPerShareScale));
        var copyRefusal = await Refuse(inCopy, nameof(PerShareScaleRule.UnprovenPerShareScale));

        await ExtractTwice(copy);
        (await Stored(copy))
            .Should()
            .Equal($"{Eps} 2025 0.79 AED/shares", $"{Eps} 2025 0.79 EUR/shares");

        await Extract(inline);

        await DbContext.Entry(copy).ReloadAsync();
        copy.XbrlFactsVersion.Should().Be(XbrlFactExtractionService.CurrentVersion);
        await ExtractTwice(copy);

        (await Stored(copy))
            .Should()
            .Equal($"{Eps} 2025 0.79 AED/shares", $"{Eps} 2025 0.79 EUR/shares");
        (await Facts(copy).SingleAsync(row => row.Unit == "EUR/shares"))
            .Source.Should()
            .Be(FinancialFactSource.FilingXbrl);
        await AssertRefusals(pageRefusal, copyRefusal);
    }

    [Fact]
    public async Task Extract_MoneyWitnessesMustBeStructuredAndFromAnotherReportingPeriod()
    {
        const string revenue = "Revenue";
        var report = await Seed(2025, Report().Build(Lei, "EUR", "AED"));
        var table = await Seed(2024, Report().Build(Lei));
        var samePeriod = await Seed(2025, Report().Build(Lei, "AED"), edition: 1);
        samePeriod.ReportingDate = report.ReportingDate.AddDays(1);
        await StoreConcept(revenue);
        await Store(table, revenue, 2024, 6m, "AED", FinancialFactSource.ReportedStatement);
        await Extract(samePeriod);

        await ExtractTwice(report);

        (await Stored(report)).Should().Equal($"{Eps} 2025 0.79 EUR/shares");
        (await Stored(samePeriod)).Should().Equal($"{Eps} 2025 0.79 AED/shares");
    }

    [Fact]
    public async Task Extract_CurrencyCleanup_LeavesOtherDimensionsOfAnOwnedFigure()
    {
        var report = await Seed(2025, Report().Build(Lei, "EUR", "AED"));
        await StoreConcept(Eps);
        await Store(report, Eps, 2025, 0.79m, "AED/shares", FinancialFactSource.CompanyFacts);
        var segment = await Store(
            report,
            Eps,
            2025,
            0.79m,
            "AED/shares",
            FinancialFactSource.FilingXbrl,
            fact => fact.DimensionsKey = new string('a', 64)
        );
        var refusal = await Refuse(segment, nameof(PerShareScaleRule.UnprovenPerShareScale));

        await ExtractTwice(report);

        await AssertFacts(Facts(report).Where(row => row.Unit == "AED/shares"), segment);
        (await Facts(report).SingleAsync(row => row.Unit == "EUR/shares"))
            .DimensionsKey.Should()
            .BeEmpty();
        await AssertRefusals(refusal);
    }

    [Fact]
    public async Task Extract_DimensionalFactKeyHeldByAnotherSource_LeavesItsValueAndMetadata()
    {
        const string segment = """
            <xbrli:segment><xbrldi:explicitMember xmlns:xbrldi="http://xbrl.org/2006/xbrldi"
              dimension="ifrs-full:GeographicalAreasAxis">ifrs-full:EuropeMember</xbrldi:explicitMember></xbrli:segment>
            """;
        var envelope = new EsefPerShareReport()
            .Money("Revenue", 2025, "6")
            .Build(Lei)
            .Replace("</xbrli:entity>", segment + "</xbrli:entity>");
        var report = await Seed(2025, envelope);
        await Extract(report);
        var facts = DbContext.Set<FinancialFact>().AsNoTracking();
        var written = await facts.SingleAsync();
        written.DimensionsKey.Should().NotBeEmpty();
        await facts.ExecuteUpdateAsync(setters =>
            setters
                .SetProperty(fact => fact.Source, FinancialFactSource.ExchangeDisclosure)
                .SetProperty(fact => fact.Value, 19m)
                .SetProperty(fact => fact.Decimals, -2)
        );
        var external = await facts.SingleAsync();

        await ExtractTwice(report);

        await AssertFacts(facts, external);
    }

    [Fact]
    public async Task Extract_OnlyAStatementFactDisagreesWithFilingScale_LeavesItsReportAtCurrentVersion()
    {
        var donor = await Seed(2024, Json(Lei, Eps, 2025, "790", "EUR"), XbrlType.JsonXbrl);
        donor.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        await StoreConcept(Eps);
        var fill = await Store(
            donor,
            Eps,
            2025,
            790m,
            "EUR/shares",
            FinancialFactSource.ReportedStatement
        );
        var report = await Seed(2025, Report().Build(Lei));

        await ExtractTwice(report);

        await DbContext.Entry(donor).ReloadAsync();
        donor.XbrlFactsVersion.Should().Be(XbrlFactExtractionService.CurrentVersion);
        donor.XbrlFactsVersion = XbrlFactExtractionService.PerShareScaleReplayVersion - 1;
        await DbContext.SaveChangesAsync();
        (
            await PerShareScaleReplay.Due(
                DbContext,
                DbContext.Set<Document>(),
                CancellationToken.None
            )
        )
            .Should()
            .BeEmpty();
        await AssertFacts(Facts(donor), fill);
    }

    [Theory]
    [InlineData(FinancialFactSource.ReportedStatement, false)]
    [InlineData(FinancialFactSource.CompanyFacts, true)]
    public async Task Replay_JsonRefusalOnlyQualifiesWithStructuredOwnership(
        FinancialFactSource source,
        bool due
    )
    {
        var copy = await Seed(2025, Json(Lei, Eps, 2025, "790", "EUR"), XbrlType.JsonXbrl);
        copy.XbrlFactsVersion = XbrlFactExtractionService.JsonPerShareReplayVersion - 1;
        await StoreConcept(Eps);
        var fact = await Store(copy, Eps, 2025, 790m, "EUR/shares", source);
        await Refuse(
            fact,
            nameof(PerShareScaleRule.UnprovenPerShareScale),
            """{"fault":"UnscaledCopy"}"""
        );
        await Facts(copy).ExecuteDeleteAsync();

        var candidates = await PerShareScaleReplay
            .JsonLines(DbContext, DbContext.Set<Document>())
            .Select(document => document.Id)
            .ToListAsync();

        candidates.Should().Equal(due ? [copy.Id] : []);
    }

    [Fact]
    public async Task Due_OnlyAStatementFactDisagreesWithFilingCurrency_SkipsItsReport()
    {
        var report = await Seed(2025, Report().Build(Lei, "EUR"));
        await Extract(report);
        await Store(report, Eps, 2025, 0.79m, "AED/shares", FinancialFactSource.ReportedStatement);
        await StoredBeforeAnyRestatement();
        report.XbrlFactsVersion = XbrlFactExtractionService.PerShareCurrencyVersion - 1;
        await DbContext.SaveChangesAsync();

        (await Due()).Should().BeEmpty();
    }

    private static async Task AssertFacts(
        IQueryable<FinancialFact> query,
        params FinancialFact[] expected
    ) =>
        (await query.ToListAsync())
            .Should()
            .BeEquivalentTo(
                expected,
                options =>
                    options
                        .Excluding(row => row.Issuer)
                        .Excluding(row => row.Document)
                        .Excluding(row => row.FinancialConcept)
            );

    private async Task AssertRefusals(params FinancialFactRefusal[] expected) =>
        (await DbContext.Set<FinancialFactRefusal>().AsNoTracking().ToListAsync())
            .Should()
            .BeEquivalentTo(
                expected,
                options =>
                    options.Excluding(row => row.Issuer).Excluding(row => row.FinancialConcept)
            );
}
