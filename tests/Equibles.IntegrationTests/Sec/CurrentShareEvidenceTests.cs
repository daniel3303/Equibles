using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public class CurrentShareEvidenceTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    [Theory]
    [InlineData(2025)]
    [InlineData(2027)]
    public async Task InvalidCurrentContextFallsBackWithoutLosingForeignForm(int invalidYear)
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "DATE",
            Name: "Date evidence",
            Cik: "0000001234"
        );
        DbContext.Add(stock);
        await DbContext.SaveChangesAsync();
        var concept = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
            Label = "Shares",
        };
        FinancialFact Fact(
            decimal value,
            DateOnly asOf,
            DateOnly filed,
            DateOnly report,
            DocumentType form
        ) =>
            new()
            {
                EquityIssuerId = stock.Id,
                FinancialConcept = concept,
                Document = new Document
                {
                    EquityIssuerId = stock.Id,
                    DocumentType = form,
                    ReportingDate = filed,
                    ReportingForDate = report,
                    AccessionNumber = filed.ToString("yyyyMMdd"),
                    Content = new File
                    {
                        Name = "filing",
                        Extension = "htm",
                        ContentType = "text/html",
                    },
                },
                Value = value,
                Unit = "shares",
                PeriodType = FactPeriodType.Instant,
                PeriodStart = asOf,
                PeriodEnd = asOf,
                FiledDate = filed,
                Form = form,
                AccessionNumber = filed.ToString("yyyyMMdd"),
                DimensionsKey = "",
            };
        var rejected = Fact(
            200,
            new(invalidYear, 4, 1),
            new(2026, 5, 1),
            new(2026, 3, 31),
            DocumentType.TwentyF
        );
        DbContext.AddRange(
            Fact(100, new(2026, 1, 1), new(2026, 2, 1), new(2026, 1, 1), DocumentType.SixK),
            rejected
        );
        await DbContext.SaveChangesAsync();
        var provider = new SharesOutstandingProvider(
            new FinancialFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new StockSplitRepository(DbContext)
        );
        Assert.Equal(100, await provider.GetReportedSharesOutstanding(stock));
        Assert.True(await provider.IsForeignPrivateIssuer(stock));
        Assert.Equal(new DateOnly(invalidYear, 4, 1), rejected.PeriodEnd);
        Assert.Equal(200, rejected.Value);
    }

    // Sibannac's 10-Q put its 60M authorized shares on the cover beside the 17.5M outstanding on its
    // balance sheet; its later 10-K/A repeats an older, right count.
    [Theory]
    [InlineData(60_000_000, 17_527_194)]
    [InlineData(100_000_000, 60_000_000)]
    public async Task ACoverCountEqualToTheAuthorizedSharesReplacesNoAmendment(
        long authorized,
        long expected
    )
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "SNNC",
            Name: "Sibannac",
            Cik: "0001313938"
        );
        var cover = Concept(FactTaxonomy.Dei, "EntityCommonStockSharesOutstanding");
        DbContext.AddRange(
            stock,
            Count(cover, 60_000_000, new(2017, 9, 27), new(2017, 12, 11), DocumentType.TenQ),
            Count(
                Concept(FactTaxonomy.UsGaap, "CommonStockSharesAuthorized"),
                authorized,
                new(2017, 2, 28),
                new(2017, 12, 11),
                DocumentType.TenQ
            ),
            Count(
                Concept(FactTaxonomy.UsGaap, "CommonStockSharesOutstanding"),
                17_527_194,
                new(2017, 2, 28),
                new(2017, 12, 11),
                DocumentType.TenQ
            ),
            Count(cover, 17_527_194, new(2016, 8, 31), new(2019, 2, 4), DocumentType.TenKa)
        );
        await DbContext.SaveChangesAsync();

        var provider = new SharesOutstandingProvider(
            new FinancialFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new StockSplitRepository(DbContext)
        );
        Assert.Equal(expected, await provider.GetReportedSharesOutstanding(stock));

        static FinancialConcept Concept(FactTaxonomy taxonomy, string tag) =>
            new()
            {
                Taxonomy = taxonomy,
                Tag = tag,
                Label = tag,
            };
        FinancialFact Count(
            FinancialConcept concept,
            long value,
            DateOnly asOf,
            DateOnly filed,
            DocumentType form
        ) =>
            new()
            {
                EquityIssuerId = stock.Id,
                FinancialConcept = concept,
                Value = value,
                Unit = "shares",
                PeriodType = FactPeriodType.Instant,
                PeriodStart = asOf,
                PeriodEnd = asOf,
                FiledDate = filed,
                Form = form,
                AccessionNumber = filed.ToString("yyyyMMdd"),
                DimensionsKey = "",
            };
    }
}
