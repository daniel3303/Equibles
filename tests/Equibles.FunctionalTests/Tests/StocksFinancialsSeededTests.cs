using System.Text.RegularExpressions;
using Equibles.CommonStocks.Data.Models;
using Equibles.FunctionalTests.Fixtures;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using FluentAssertions;
using Microsoft.Playwright;
using Xunit;

namespace Equibles.FunctionalTests.Tests;

[Collection(FunctionalTestCollection.Name)]
[Trait("Category", "Functional")]
public class StocksFinancialsSeededTests
{
    private readonly WebAppFixture _web;
    private readonly PlaywrightFixture _playwright;

    public StocksFinancialsSeededTests(WebAppFixture web, PlaywrightFixture playwright)
    {
        _web = web;
        _playwright = playwright;
    }

    [Fact]
    public async Task Financials_WithSeededFact_RendersLineItemTable()
    {
        // Seed one FinancialFact (Revenues) so the Financials tab has data to display.
        var stockId = Guid.NewGuid();
        var conceptId = Guid.NewGuid();

        await _web.ResetAndSeedAsync(async db =>
        {
            db.Add(
                Equibles.TestSupport.EquityIssuerSeed.Create(
                    Id: stockId,
                    Ticker: "AAPL",
                    Name: "Apple Inc.",
                    Cik: "0000320193"
                )
            );

            db.Add(
                new FinancialConcept
                {
                    Id = conceptId,
                    Taxonomy = FactTaxonomy.UsGaap,
                    Tag = "Revenues",
                    Label = "Revenue",
                }
            );

            db.Add(
                new FinancialFact
                {
                    EquityIssuerId = stockId,
                    FinancialConceptId = conceptId,
                    Unit = "USD",
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = new DateOnly(2024, 1, 1),
                    PeriodEnd = new DateOnly(2024, 12, 31),
                    Value = 394_328_000_000m,
                    FiscalYear = 2024,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    Form = DocumentType.TenK,
                    FiledDate = new DateOnly(2025, 2, 1),
                    AccessionNumber = "0000320193-25-000001",
                }
            );

            await Task.CompletedTask;
        });

        var page = await _playwright.NewPageAsync(_web.BaseUrl);
        var response = await page.GotoAsync("/stocks/AAPL/financials");

        response.Should().NotBeNull();
        response!.Status.Should().Be(200);

        // Statement selector and period selector should render.
        await Assertions.Expect(page.Locator("#financials-statement")).ToHaveCountAsync(1);
        await Assertions.Expect(page.Locator("#financials-period")).ToHaveCountAsync(1);

        // The table should have at least one row with "Revenue" label.
        var tableRows = page.Locator("table tbody tr");
        var rowCount = await tableRows.CountAsync();
        rowCount.Should().BeGreaterThanOrEqualTo(1);

        // At least one row should show the seeded "Revenue" concept with its USD value.
        // Multiple rows may match "Revenue" (e.g., "Cost of Revenue"), so assert ≥1.
        var revenueRows = page.Locator("table tbody tr", new() { HasTextString = "Revenue" });
        var revenueCount = await revenueRows.CountAsync();
        revenueCount.Should().BeGreaterThanOrEqualTo(1);
        await Assertions.Expect(revenueRows.First).ToContainTextAsync("USD");
    }

    [Fact]
    public async Task Financials_NormalizedNetInterestIncome_RendersCalculatedDistinctFromDirect()
    {
        var stockId = Guid.NewGuid();
        var niiId = Guid.NewGuid();
        var ieId = Guid.NewGuid();
        var afterId = Guid.NewGuid();
        var provId = Guid.NewGuid();
        var grossId = Guid.NewGuid();

        await _web.ResetAndSeedAsync(async db =>
        {
            db.Add(
                Equibles.TestSupport.EquityIssuerSeed.Create(
                    Id: stockId,
                    Ticker: "BNKR",
                    Name: "Regional Bank Render",
                    Cik: "0000900099"
                )
            );
            db.AddRange(
                new FinancialConcept
                {
                    Id = niiId,
                    Taxonomy = FactTaxonomy.UsGaap,
                    Tag = "InterestIncomeExpenseNet",
                    Label = "Net Interest Income",
                },
                new FinancialConcept
                {
                    Id = ieId,
                    Taxonomy = FactTaxonomy.UsGaap,
                    Tag = "InterestExpense",
                    Label = "Interest Expense",
                },
                new FinancialConcept
                {
                    Id = afterId,
                    Taxonomy = FactTaxonomy.UsGaap,
                    Tag = "InterestIncomeExpenseAfterProvisionForLoanLoss",
                    Label = "Net Interest Income After Provision",
                },
                new FinancialConcept
                {
                    Id = provId,
                    Taxonomy = FactTaxonomy.UsGaap,
                    Tag = "ProvisionForLoanAndLeaseLosses",
                    Label = "Provision for Loan Losses",
                },
                new FinancialConcept
                {
                    Id = grossId,
                    Taxonomy = FactTaxonomy.UsGaap,
                    Tag = "InterestAndDividendIncomeOperating",
                    Label = "Interest and Dividend Income",
                }
            );

            void Add(
                Guid conceptId,
                string start,
                string end,
                int fy,
                decimal thousands,
                string filed,
                string accession
            ) =>
                db.Add(
                    new FinancialFact
                    {
                        EquityIssuerId = stockId,
                        FinancialConceptId = conceptId,
                        Unit = "USD",
                        PeriodType = FactPeriodType.Duration,
                        PeriodStart = DateOnly.Parse(start),
                        PeriodEnd = DateOnly.Parse(end),
                        Value = thousands * 1_000m,
                        FiscalYear = fy,
                        FiscalPeriod = SecFiscalPeriod.FullYear,
                        Form = DocumentType.TenK,
                        FiledDate = DateOnly.Parse(filed),
                        AccessionNumber = accession,
                    }
                );

            // FY2009: exact direct 373,147k (2010-11-16) plus later mistagged gross (2011-11-18).
            Add(
                niiId,
                "2008-10-01",
                "2009-09-30",
                2009,
                373_147,
                "2010-11-16",
                "0000900099-10-000001"
            );
            Add(
                grossId,
                "2008-10-01",
                "2009-09-30",
                2009,
                691_774,
                "2010-11-16",
                "0000900099-10-000001"
            );
            Add(
                ieId,
                "2008-10-01",
                "2009-09-30",
                2009,
                318_627,
                "2010-11-16",
                "0000900099-10-000001"
            );
            Add(
                afterId,
                "2008-10-01",
                "2009-09-30",
                2009,
                180_147,
                "2010-11-16",
                "0000900099-10-000001"
            );
            Add(
                provId,
                "2008-10-01",
                "2009-09-30",
                2009,
                193_000,
                "2010-11-16",
                "0000900099-10-000001"
            );
            Add(
                niiId,
                "2008-10-01",
                "2009-09-30",
                2009,
                691_774,
                "2011-11-18",
                "0000900099-11-000001"
            );
            Add(
                ieId,
                "2008-10-01",
                "2009-09-30",
                2009,
                318_627,
                "2011-11-18",
                "0000900099-11-000001"
            );
            Add(
                afterId,
                "2008-10-01",
                "2009-09-30",
                2009,
                180_147,
                "2011-11-18",
                "0000900099-11-000001"
            );
            Add(
                provId,
                "2008-10-01",
                "2009-09-30",
                2009,
                193_000,
                "2011-11-18",
                "0000900099-11-000001"
            );

            // FY2011: derived-only 416,939k (644,635 - 227,696 = 323,835 + 93,104).
            Add(
                niiId,
                "2010-09-30",
                "2011-09-30",
                2011,
                644_635,
                "2013-11-26",
                "0000900099-13-000001"
            );
            Add(
                ieId,
                "2010-09-30",
                "2011-09-30",
                2011,
                227_696,
                "2013-11-26",
                "0000900099-13-000001"
            );
            Add(
                afterId,
                "2010-09-30",
                "2011-09-30",
                2011,
                323_835,
                "2013-11-26",
                "0000900099-13-000001"
            );
            Add(
                provId,
                "2010-09-30",
                "2011-09-30",
                2011,
                93_104,
                "2013-11-26",
                "0000900099-13-000001"
            );

            await Task.CompletedTask;
        });

        var page = await _playwright.NewPageAsync(_web.BaseUrl);

        // Derived FY2011 renders $416,939,000 with superscript "c" and the calculated footnote.
        var derivedResp = await page.GotoAsync("/stocks/BNKR/financials?year=2011&period=FullYear");
        derivedResp.Should().NotBeNull();
        derivedResp!.Status.Should().Be(200);
        var derivedNiiRow = page.Locator(
            "table tbody tr",
            new() { HasTextString = "Net Interest Income" }
        ).First;
        await Assertions
            .Expect(derivedNiiRow)
            .ToContainTextAsync(new Regex(@"\$416[,.\s\u00a0]939[,.\s\u00a0]000"));
        var calculatedSup = derivedNiiRow.Locator("sup", new() { HasTextString = "c" });
        await Assertions.Expect(calculatedSup).ToHaveCountAsync(1);
        await Assertions
            .Expect(calculatedSup)
            .ToHaveAttributeAsync("title", NormalizedNetInterestIncome.DerivedNote);
        await Assertions
            .Expect(
                page.Locator("p", new() { HasTextString = NormalizedNetInterestIncome.DerivedNote })
            )
            .ToHaveCountAsync(1);

        // Direct FY2009 renders $373,147,000 WITHOUT superscript "c" and WITHOUT the calculated footnote.
        var directResp = await page.GotoAsync("/stocks/BNKR/financials?year=2009&period=FullYear");
        directResp.Should().NotBeNull();
        directResp!.Status.Should().Be(200);
        var directNiiRow = page.Locator(
            "table tbody tr",
            new() { HasTextString = "Net Interest Income" }
        ).First;
        await Assertions
            .Expect(directNiiRow)
            .ToContainTextAsync(new Regex(@"\$373[,.\s\u00a0]147[,.\s\u00a0]000"));
        await Assertions.Expect(directNiiRow.Locator("sup")).ToHaveCountAsync(0);
        await Assertions
            .Expect(
                page.Locator("p", new() { HasTextString = NormalizedNetInterestIncome.DerivedNote })
            )
            .ToHaveCountAsync(0);
    }
}
