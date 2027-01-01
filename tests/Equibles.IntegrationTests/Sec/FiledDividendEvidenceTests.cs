using Equibles.CommonStocks.Data.Models;
using Equibles.Core.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

/// <summary>What the IFRS dividend elements of an annual report say of its common shares.</summary>
[Collection(ParadeDbCollection.Name)]
public class FiledDividendEvidenceTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private static readonly DateOnly YearEnd = new(2025, 12, 31);
    private static readonly DateOnly Today = new(2026, 12, 29);

    // IAMGOLD's 40-F for 2025: all 128.3M went to a subsidiary's minorities, which the equity statement's element does
    // not tell apart from a dividend of its own.
    [Fact]
    public async Task Read_OnlyTheEquityStatementsDividends_IsUnknown()
    {
        (
            await Verdict(
                ("DividendsPaid", 128_300_000m),
                ("DividendsPaidToNoncontrollingInterests", 128_300_000m)
            )
        )
            .Should()
            .Be(FiledDividends.Unknown);
    }

    // Electrolux Professional's report for 2025, in SEK: it states the element only in the columns of its equity
    // statement, with no consolidated figure. A column proves no common dividend, but it is no sign of none either.
    [Fact]
    public async Task Read_TheEquityStatementsDividendsOnlyByColumn_IsUnknown()
    {
        (await Verdict([("DividendsPaid", 244_000_000m)], dimensionsKey: "owners-of-parent"))
            .Should()
            .Be(FiledDividends.Unknown);
    }

    [Theory]
    [InlineData("")]
    [InlineData("owners-of-parent")]
    public async Task Read_AZeroInTheEquityStatement_IsNoneFiled(string dimensionsKey)
    {
        (await Verdict([("Revenue", 1_000_000_000m), ("DividendsPaid", 0m)], dimensionsKey))
            .Should()
            .Be(FiledDividends.NoneFiled);
    }

    // Petrobras' 20-F for 2025 tags the dividends paid to its shareholders, Vale's those declared to them.
    [Theory]
    [InlineData("DividendsPaidToEquityHoldersOfParentClassifiedAsFinancingActivities")]
    [InlineData("DividendsRecognisedAsDistributionsToOwnersOfParent")]
    public async Task Read_ADividendToTheOwnersBesideThem_ProvesACommonDividend(string owners)
    {
        (await Verdict(("DividendsPaid", 6_060_000_000m), (owners, 8_114_000_000m)))
            .Should()
            .Be(FiledDividends.CommonDividendsFiled);
    }

    [Fact]
    public async Task Read_NoDividendAtAll_IsNoneFiled()
    {
        (await Verdict(("Revenue", 1_000_000_000m))).Should().Be(FiledDividends.NoneFiled);
    }

    // A line registered as just "Common" counts as common shares once the cover was read in full, unless a sibling has or
    // had its symbol: the title may be the sibling's.
    [Theory]
    [InlineData(null, FiledDividends.NoneFiled)]
    [InlineData("SIB", FiledDividends.Unknown)]
    [InlineData("FI-LR", FiledDividends.Unknown)]
    public async Task Read_ABareCommonTitle_CountsOnlyUnderASymbolOfItsOwn(
        string siblingNow,
        FiledDividends expected
    )
    {
        await Verdict(("Revenue", 1_000_000_000m));
        var issuer = await DbContext.Set<EquityIssuer>().SingleAsync();
        var cover = CoverFilingSeed.Create(issuer.Id, "cover", 29);
        DbContext.Add(cover);
        DbContext.Add(
            new IssuerSecurityRegistration
            {
                EquityIssuerId = issuer.Id,
                TradingSymbol = "FILR",
                Title = "Common",
                AccessionNumber = cover.AccessionNumber,
                FullTitleDocumentId = cover.Id,
                FullTitleXbrlContentId = cover.XbrlContentId,
                FiledDate = cover.ReportingDate,
            }
        );
        if (siblingNow != null)
        {
            var sibling = new EquitySecurity { EquityIssuerId = issuer.Id };
            var listing = new EquityListing
            {
                EquitySecurityId = sibling.Id,
                MarketCountryCode = "US",
                Ticker = "FI-LR",
            };
            sibling.Listings.Add(listing);
            DbContext.Add(sibling);
            await DbContext.SaveChangesAsync();
            listing.Ticker = siblingNow;
        }
        await DbContext.SaveChangesAsync();

        (await Read(issuer.Id, "FILR")).Should().Be(expected);
    }

    private Task<FiledDividends> Verdict(params (string Tag, decimal Value)[] filed) =>
        Verdict(filed, dimensionsKey: "");

    private async Task<FiledDividends> Verdict(
        (string Tag, decimal Value)[] filed,
        string dimensionsKey
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "FILR",
            Name: "Filer"
        );
        DbContext.Set<EquityIssuer>().Add(issuer);
        foreach (var (tag, value) in filed)
        {
            var concept = new FinancialConcept
            {
                Id = Guid.NewGuid(),
                Taxonomy = FactTaxonomy.IfrsFull,
                Tag = tag,
                Label = tag,
            };
            DbContext.Set<FinancialConcept>().Add(concept);
            DbContext
                .Set<FinancialFact>()
                .Add(
                    new FinancialFact
                    {
                        EquityIssuerId = issuer.Id,
                        FinancialConceptId = concept.Id,
                        Unit = "USD",
                        PeriodType = FactPeriodType.Duration,
                        PeriodStart = new DateOnly(2025, 1, 1),
                        PeriodEnd = YearEnd,
                        Value = value,
                        FiscalYear = 2025,
                        FiscalPeriod = SecFiscalPeriod.FullYear,
                        Form = DocumentType.FortyF,
                        FiledDate = new DateOnly(2026, 2, 18),
                        AccessionNumber = "0001062993-26-001022",
                        DimensionsKey = dimensionsKey,
                    }
                );
        }
        await DbContext.SaveChangesAsync();

        // No symbol: the caller already knows the line trades common shares.
        return await Read(issuer.Id, usSymbol: null);
    }

    private Task<FiledDividends> Read(Guid issuerId, string usSymbol) =>
        new FiledDividendEvidence(
            new FinancialFactRepository(DbContext),
            new IssuerSecurityRegistrationRepository(DbContext)
        ).Read(issuerId, usSymbol, Today, CancellationToken.None);
}
