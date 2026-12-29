using System.Globalization;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Mcp.Tools;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

[Collection(ParadeDbCollection.Name)]
public class DividendToolsTests : ParadeDbMcpTestBase
{
    public DividendToolsTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private DividendTools Sut() =>
        new(
            new CashDividendRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            ErrorManager,
            NullLogger<DividendTools>()
        );

    private DividendTools SutReadingFilings() =>
        new(
            new CashDividendRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            ErrorManager,
            NullLogger<DividendTools>(),
            new FiledDividendEvidence(
                new FinancialFactRepository(DbContext),
                new IssuerSecurityRegistrationRepository(DbContext)
            )
        );

    private async Task SeedRegistration(
        EquityIssuer stock,
        string symbol,
        string title = "Common Stock, par value $0.01 per share"
    )
    {
        DbContext.Add(
            new IssuerSecurityRegistration
            {
                EquityIssuerId = stock.Id,
                TradingSymbol = symbol,
                Title = title,
                AccessionNumber = "0000000000-26-000001",
                FiledDate = DateOnly.FromDateTime(DateTime.UtcNow).AddMonths(-2),
            }
        );
        await DbContext.SaveChangesAsync();
    }

    private async Task SeedFact(
        EquityIssuer stock,
        string tag,
        decimal value,
        string dimensionsKey = "",
        FactTaxonomy taxonomy = FactTaxonomy.UsGaap,
        DocumentType form = null
    )
    {
        var concept =
            DbContext
                .Set<FinancialConcept>()
                .Local.FirstOrDefault(c => c.Tag == tag && c.Taxonomy == taxonomy)
            ?? DbContext
                .Set<FinancialConcept>()
                .FirstOrDefault(c => c.Tag == tag && c.Taxonomy == taxonomy)
            ?? DbContext
                .Set<FinancialConcept>()
                .Add(
                    new FinancialConcept
                    {
                        Taxonomy = taxonomy,
                        Tag = tag,
                        Label = tag,
                    }
                )
                .Entity;
        var end = DateOnly.FromDateTime(DateTime.UtcNow).AddMonths(-3);
        DbContext.Add(
            new FinancialFact
            {
                EquityIssuerId = stock.Id,
                FinancialConceptId = concept.Id,
                Unit = "USD",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = end.AddYears(-1).AddDays(1),
                PeriodEnd = end,
                Value = value,
                FiscalYear = end.Year,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                Form = form ?? DocumentType.TenK,
                FiledDate = end.AddMonths(1),
                AccessionNumber =
                    $"0000000000-{Random.Shared.Next(10, 99)}-{Random.Shared.Next(100000, 999999)}",
                DimensionsKey = dimensionsKey,
            }
        );
        await DbContext.SaveChangesAsync();
    }

    private async Task<EquityIssuer> SeedStock(
        string ticker = "AAPL",
        string name = "Apple Inc.",
        params string[] secondaryTickers
    )
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: name,
            Cik: Random.Shared.NextInt64(1_000_000_000L, 9_999_999_999L).ToString(),
            SecondaryTickers: secondaryTickers.ToList()
        );
        foreach (var listing in stock.Securities.SelectMany(security => security.Listings))
            listing.TradingCurrency = "USD";
        DbContext.Add(stock);
        await DbContext.SaveChangesAsync();
        return stock;
    }

    private async Task SeedDividend(
        EquityIssuer stock,
        DateOnly exDate,
        decimal amount,
        CashDividendSource source = CashDividendSource.ChartFeed,
        string listedTicker = null
    )
    {
        DbContext.Add(
            new CashDividend
            {
                EquityIssuerId = stock.Id,
                EquityListingId = stock
                    .Securities.SelectMany(security => security.Listings)
                    .Single(listing =>
                        listing.Ticker == (listedTicker ?? stock.Presentation.Listing.Ticker)
                    )
                    .Id,
                Currency = "USD",
                ExDate = exDate,
                AmountPerShare = amount,
                Source = source,
            }
        );
        await DbContext.SaveChangesAsync();
    }

    [Fact]
    public async Task GetDividendHistory_DistributionInShares_SeparatesValueFromCash()
    {
        var stock = await SeedStock("CENT", "Central Garden & Pet");
        await SeedDividend(stock, new DateOnly(2007, 2, 6), 22.866093m);
        var row = DbContext.Set<CashDividend>().Local.Single();
        row.Kinds = CashDividendKinds.DistributionInShares;
        row.InKindPerShare = row.AmountPerShare;
        row.ReturnOfCapitalPerShare = 0m;
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetDividendHistory("CENT");

        result.Should().Contain("2007-02-06 | $0.00 | $22.866093 | Distribution in shares");
        result.Should().Contain("Cash Per Share | Value In Shares Per Share");
    }

    [Fact]
    public async Task GetDividendHistory_MixedAndUnknownPayments_LeavesCapitalInCashAndFlagsUncertainty()
    {
        var stock = await SeedStock();
        await SeedDividend(stock, new DateOnly(2025, 5, 12), 5m);
        var mixed = DbContext.Set<CashDividend>().Local.Single();
        mixed.Kinds =
            CashDividendKinds.DistributionInShares
            | CashDividendKinds.Dividend
            | CashDividendKinds.Amortization;
        mixed.InKindPerShare = 3m;
        mixed.ReturnOfCapitalPerShare = 1m;
        await SeedDividend(stock, new DateOnly(2025, 2, 10), 0.25m);

        var result = await Sut().GetDividendHistory("AAPL");

        result
            .Should()
            .Contain(
                "2025-05-12 | $2.00 | $3.00 | Dividend, Amortization, Distribution in shares | $1.00"
            );
        result.Should().Contain("2025-02-10 | $0.25 | unconfirmed");
        result.Should().Contain("payment form unconfirmed");
    }

    [Fact]
    public async Task GetDividendHistory_ReturnsNewestFirstWithoutProvenance()
    {
        EquityIssuer stock = await SeedStock();
        await SeedDividend(stock, new DateOnly(2025, 2, 10), 0.25m);
        await SeedDividend(stock, new DateOnly(2025, 5, 12), 0.26m, CashDividendSource.External);

        var result = await Sut().GetDividendHistory("AAPL");

        result
            .Should()
            .Contain("Dividend history for Apple Inc. (AAPL) by ex-dividend date, newest first:");
        result.IndexOf("2025-05-12").Should().BeLessThan(result.IndexOf("2025-02-10"));
        result.Should().Contain("2025-05-12 | $0.26");
        result.Should().Contain("payment form unconfirmed");
        result.Should().NotContain("External");
        result.Should().NotContain("| Source");
    }

    [Fact]
    public async Task GetDividendHistory_FiltersByExDateAndPagesWithOffset()
    {
        EquityIssuer stock = await SeedStock();
        await SeedDividend(stock, new DateOnly(2025, 2, 10), 0.25m);
        await SeedDividend(stock, new DateOnly(2025, 5, 12), 0.26m);
        await SeedDividend(stock, new DateOnly(2025, 8, 11), 0.27m);

        var filtered = await Sut()
            .GetDividendHistory(
                "AAPL",
                startDate: new DateTime(2025, 5, 1),
                endDate: new DateTime(2025, 8, 1)
            );
        var secondPage = await Sut().GetDividendHistory("AAPL", maxResults: 1, offset: 1);

        filtered.Should().Contain("2025-05-12");
        filtered.Should().NotContain("2025-02-10");
        filtered.Should().NotContain("2025-08-11");
        secondPage.Should().Contain("2025-05-12");
        secondPage.Should().Contain("pass offset=2 to continue");
    }

    [Fact]
    public async Task GetDividendHistory_SecondaryShareClass_ReadsOnlyItsOwnListing()
    {
        var stock = await SeedStock("BRK-B", "Berkshire Hathaway Inc.", "BRK-A");
        await SeedDividend(stock, new DateOnly(2025, 2, 10), 0.25m);

        var outcome = Equibles.Core.Contracts.AnswerOutcome.Begin();
        var withoutOwnPayments = await Sut().GetDividendHistory("BRK.A");
        // A listed line with no dividend rows is the host's gap, named by the listing asked for.
        outcome.Read().Should().Be((Equibles.Core.Contracts.AnswerOutcome.NoData, "BRK-A"));
        await SeedDividend(stock, new DateOnly(2025, 3, 10), 375m, listedTicker: "BRK-A");
        var ownPayments = await Sut().GetDividendHistory("BRK.A");
        var primary = await Sut().GetDividendHistory("BRK-B");

        withoutOwnPayments.Should().Contain("No cash-dividend records are stored for BRK-A.");
        ownPayments
            .Should()
            .Contain("Dividend history for BRK-A by ex-dividend date, newest first:");
        ownPayments.Should().Contain("2025-03-10 | $375");
        ownPayments.Should().NotContain("2025-02-10");
        primary.Should().Contain("2025-02-10 | $0.25");
        primary.Should().NotContain("2025-03-10");
    }

    // A company whose own statements report a common dividend we do not store is a gap in our data.
    [Fact]
    public async Task GetDividendHistory_FiledCommonDividendNotStored_IsMarkedNoData()
    {
        var stock = await SeedStock("KO", "Coca-Cola Co");
        await SeedRegistration(stock, "KO");
        await SeedFact(stock, "CommonStockDividendsPerShareDeclared", 1.94m);

        var outcome = Equibles.Core.Contracts.AnswerOutcome.Begin();
        var result = await SutReadingFilings().GetDividendHistory("KO");

        result.Should().Contain("No cash-dividend records are stored for KO.");
        outcome.Read().Should().Be((Equibles.Core.Contracts.AnswerOutcome.NoData, "KO"));
    }

    // A company whose statements are on record but report no dividend on its common shares pays none:
    // its empty answer is correct, including one that pays only preferred dividends.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetDividendHistory_NoCommonDividendFiled_IsNotMarked(bool preferredOnly)
    {
        var stock = await SeedStock("BHF", "Brighthouse Financial, Inc.");
        await SeedRegistration(stock, "BHF");
        await SeedFact(stock, "Revenues", 8_000_000_000m);
        if (preferredOnly)
        {
            await SeedFact(stock, "PaymentsOfDividends", 100_000_000m);
            await SeedFact(stock, "PreferredStockDividendsIncomeStatementImpact", 100_000_000m);
        }

        var outcome = Equibles.Core.Contracts.AnswerOutcome.Begin();
        var result = await SutReadingFilings().GetDividendHistory("BHF");

        result.Should().Contain("No cash-dividend records are stored for BHF.");
        outcome.Read().Should().Be(((string)null, (string)null));
    }

    // The total over every class counts when no preferred dividend sits beside it; an IFRS owners'
    // total counts undimensioned; a company with no statement on record keeps the mark.
    [Theory]
    [InlineData("PaymentsOfDividends", FactTaxonomy.UsGaap, "")]
    [InlineData("DividendsPaidClassifiedAsFinancingActivities", FactTaxonomy.IfrsFull, "")]
    [InlineData("DividendsRecognisedAsDistributionsToOwnersOfParent", FactTaxonomy.IfrsFull, "")]
    [InlineData(null, FactTaxonomy.UsGaap, "")]
    public async Task GetDividendHistory_TotalsAndMissingStatements_AreMarked(
        string tag,
        FactTaxonomy taxonomy,
        string dimensionsKey
    )
    {
        var stock = await SeedStock("ASML", "ASML Holding N.V.");
        await SeedRegistration(stock, "ASML", "Ordinary shares, nominal value EUR 0.09 per share");
        if (tag != null)
            await SeedFact(stock, tag, 2_000_000_000m, dimensionsKey, taxonomy);

        var outcome = Equibles.Core.Contracts.AnswerOutcome.Begin();
        await SutReadingFilings().GetDividendHistory("ASML");

        outcome.Read().Should().Be((Equibles.Core.Contracts.AnswerOutcome.NoData, "ASML"));
    }

    // IAMGOLD's 2025 40-F: its one dividend, 128.3M, went to the minorities of a subsidiary, and the equity statement's
    // DividendsPaid repeats it, so neither figure says its common shares are paid.
    [Fact]
    public async Task GetDividendHistory_OnlyMinoritiesDividendsFiled_IsNotMarked()
    {
        var stock = await SeedStock("IAG", "IAMGOLD Corporation");
        await SeedRegistration(stock, "IAG", "Common Shares, without par value");
        foreach (var tag in new[] { "DividendsPaid", "DividendsPaidToNoncontrollingInterests" })
            await SeedFact(
                stock,
                tag,
                128_300_000m,
                taxonomy: FactTaxonomy.IfrsFull,
                form: DocumentType.FortyF
            );

        var outcome = Equibles.Core.Contracts.AnswerOutcome.Begin();
        await SutReadingFilings().GetDividendHistory("IAG");

        outcome.Read().Should().Be(((string)null, (string)null));
    }

    // A US line the issuer's own registration does not name as common shares (a preferred series,
    // or no registration at all) is never judged by the common shares' dividends.
    [Theory]
    [InlineData(
        "Depositary Shares, each representing a 1/1,000th interest in a share of 6.600% Non-Cumulative Preferred Stock, Series A"
    )]
    [InlineData(null)]
    public async Task GetDividendHistory_LineNotRegisteredAsCommonShares_IsMarked(string title)
    {
        var stock = await SeedStock("BHF", "Brighthouse Financial, Inc.", "BHFAP");
        await SeedRegistration(stock, "BHF");
        if (title != null)
            await SeedRegistration(stock, "BHFAP", title);
        await SeedFact(stock, "Revenues", 8_000_000_000m);

        var outcome = Equibles.Core.Contracts.AnswerOutcome.Begin();
        await SutReadingFilings().GetDividendHistory("BHFAP");

        outcome.Read().Should().Be((Equibles.Core.Contracts.AnswerOutcome.NoData, "BHFAP"));
    }

    // Only an operating company's own reports say it pays nothing: a fund's reports are no evidence.
    [Fact]
    public async Task GetDividendHistory_OnlyFundReportsOnRecord_IsMarked()
    {
        var stock = await SeedStock("GOF", "Guggenheim Strategic Opportunities Fund");
        await SeedRegistration(stock, "GOF");
        await SeedFact(stock, "Revenues", 150_000_000m, form: DocumentType.NCsr);

        var outcome = Equibles.Core.Contracts.AnswerOutcome.Begin();
        await SutReadingFilings().GetDividendHistory("GOF");

        outcome.Read().Should().Be((Equibles.Core.Contracts.AnswerOutcome.NoData, "GOF"));
    }

    // A venue line is judged by its issuer's reports only when its regulator records ordinary shares.
    [Theory]
    [InlineData(EquitySecurityKind.OrdinaryShare, false)]
    [InlineData(EquitySecurityKind.ExchangeTradedFund, true)]
    public async Task GetDividendHistory_VenueLine_IsJudgedOnlyWhenOrdinaryShares(
        EquitySecurityKind kind,
        bool marked
    )
    {
        EquityIssuer issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "ABC",
            Name: "Venue Holding N.V.",
            MarketCountryCode: "NL",
            MarketIdentifierCode: "XAMS",
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "EUR",
            QuoteUnitMultiplier: 1m
        );
        issuer.Presentation.Listing.IdentitySourceUrl = "https://example.test/afm-register";
        issuer.Presentation.Listing.Security.SecurityType = kind;
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();
        await SeedFact(
            issuer,
            "Revenue",
            1_000_000_000m,
            taxonomy: FactTaxonomy.IfrsFull,
            form: DocumentType.EsefAnnualReport
        );

        var outcome = Equibles.Core.Contracts.AnswerOutcome.Begin();
        await SutReadingFilings().GetDividendHistory("XAMS:ABC");

        outcome
            .Read()
            .Should()
            .Be(
                marked
                    ? (Equibles.Core.Contracts.AnswerOutcome.NoData, "XAMS:ABC")
                    : ((string)null, (string)null)
            );
    }

    // A date range that misses the listing's stored dividends is a correct empty answer.
    [Fact]
    public async Task GetDividendHistory_RangeMissingStoredDividends_IsNotMarked()
    {
        var stock = await SeedStock();
        await SeedFact(stock, "CommonStockDividendsPerShareDeclared", 1m);
        await SeedDividend(stock, new DateOnly(2025, 2, 10), 0.25m);

        var outcome = Equibles.Core.Contracts.AnswerOutcome.Begin();
        var result = await SutReadingFilings()
            .GetDividendHistory(
                "AAPL",
                startDate: new DateTime(2020, 1, 1),
                endDate: new DateTime(2020, 12, 31)
            );

        result
            .Should()
            .Contain("No stored cash-dividend records match the ex-date range for AAPL.");
        outcome.Read().Should().Be(((string)null, (string)null));
    }

    [Fact]
    public async Task GetDividendHistory_SecondaryEtfSeries_ReadsItsOwnListingWithoutTheTrustName()
    {
        var trust = await SeedStock("FNDA", "Schwab Strategic Trust", "SCHD");
        await SeedDividend(trust, new DateOnly(2026, 9, 24), 0.22m);
        await SeedDividend(trust, new DateOnly(2026, 9, 24), 0.26m, listedTicker: "SCHD");

        var result = await Sut().GetDividendHistory("SCHD");

        result.Should().Contain("Dividend history for SCHD by ex-dividend date, newest first:");
        result.Should().Contain("2026-09-24 | $0.26");
        result.Should().NotContain("$0.22");
        result.Should().NotContain("Schwab Strategic Trust");
    }

    [Fact]
    public async Task GetDividendHistory_InvertedDateRange_ReturnsCorrectiveError()
    {
        var result = await Sut()
            .GetDividendHistory(
                "AAPL",
                startDate: new DateTime(2025, 8, 1),
                endDate: new DateTime(2025, 5, 1)
            );

        result.Should().Contain("startDate 2025-08-01 is after endDate 2025-05-01");
    }

    [Fact]
    public async Task GetDividendHistory_UnderNonGregorianCulture_RendersIsoDate()
    {
        EquityIssuer stock = await SeedStock();
        await SeedDividend(stock, new DateOnly(2025, 5, 12), 0.26m);

        var previous = CultureInfo.CurrentCulture;
        string result;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("ar-SA");
            result = await Sut().GetDividendHistory("AAPL");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }

        result.Should().Contain("2025-05-12 | $0.26");
    }

    [Fact]
    public async Task GetDividendHistory_EscapesCompanyNameInHeading()
    {
        EquityIssuer stock = await SeedStock(name: "Pipe | Corp\\Line\nTwo");
        await SeedDividend(stock, new DateOnly(2025, 5, 12), 0.26m);

        var result = await Sut().GetDividendHistory("AAPL");

        result.Should().Contain(@"Pipe \| Corp\\Line Two (AAPL)");
        result.Should().NotContain("Corp\\Line\nTwo");
    }

    // A listing outside the US keeps its trading currency, and its bare ticker still means the US listing.
    [Fact]
    public async Task GetDividendHistory_VenueSymbol_ReadsThatListingInItsCurrency()
    {
        await SeedStock("MC", "US Namesake Corp");
        EquityIssuer lvmh = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "MC",
            Name: "LVMH",
            MarketCountryCode: "FR",
            MarketIdentifierCode: "XPAR",
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "EUR",
            QuoteUnitMultiplier: 1m
        );
        lvmh.Presentation.Listing.IdentitySourceUrl = "https://example.test/amf-register";
        DbContext.Add(lvmh);
        DbContext.Add(
            new CashDividend
            {
                EquityIssuerId = lvmh.Id,
                EquityListingId = lvmh.Presentation.Listing.Id,
                Currency = "EUR",
                ExDate = new DateOnly(2025, 4, 24),
                AmountPerShare = 7.5m,
                Source = CashDividendSource.ChartFeed,
            }
        );
        await DbContext.SaveChangesAsync();

        var venue = await Sut().GetDividendHistory("XPAR:MC");
        venue.Should().Contain("LVMH (XPAR:MC)").And.Contain("7.50 EUR");

        (await Sut().GetDividendHistory("MC.PA")).Should().Contain("LVMH (XPAR:MC)");
        (await Sut().GetDividendHistory("MC")).Should().NotContain("LVMH");
    }

    // Where a line's source classifies its payments the table names each row's kinds and states the part that
    // returns capital, with the note that it is no income; a line whose source classifies nothing shows neither.
    [Fact]
    public async Task GetDividendHistory_ClassifiedPayments_NameTheirKindsAndTheCapitalReturned()
    {
        EquityIssuer fund = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "HGLG11",
            Name: "Logistics Fund",
            MarketCountryCode: "BR",
            MarketIdentifierCode: "BVMF",
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "BRL",
            QuoteUnitMultiplier: 1m
        );
        fund.Presentation.Listing.IdentitySourceUrl = "https://example.test/exchange-directory";
        DbContext.Add(fund);
        DbContext.Add(
            new CashDividend
            {
                EquityIssuerId = fund.Id,
                EquityListingId = fund.Presentation.Listing.Id,
                Currency = "BRL",
                ExDate = new DateOnly(2026, 3, 2),
                AmountPerShare = 2m,
                Kinds = CashDividendKinds.Amortization | CashDividendKinds.Income,
                ReturnOfCapitalPerShare = 1.2m,
                Source = CashDividendSource.External,
            }
        );
        DbContext.Add(
            new CashDividend
            {
                EquityIssuerId = fund.Id,
                EquityListingId = fund.Presentation.Listing.Id,
                Currency = "BRL",
                ExDate = new DateOnly(2026, 2, 2),
                AmountPerShare = 0.8m,
                Kinds = CashDividendKinds.Income,
                ReturnOfCapitalPerShare = 0m,
                Source = CashDividendSource.External,
            }
        );
        await DbContext.SaveChangesAsync();
        EquityIssuer plain = await SeedStock();
        await SeedDividend(plain, new DateOnly(2025, 2, 10), 0.25m);

        var result = await Sut().GetDividendHistory("BVMF:HGLG11");

        result.Should().Contain("Amount Per Share | Kind | Of Which Return Of Capital");
        result.Should().Contain("2026-03-02 | 2.00 BRL | Income, Amortization | 1.20 BRL");
        result.Should().Contain("2026-02-02 | 0.80 BRL | Income | -");
        result.Should().Contain("A return of capital is cash paid to holders that is no income");
        var unclassified = await Sut().GetDividendHistory("AAPL");
        unclassified.Should().NotContain("| Kind").And.NotContain("return of capital");
    }

    // A payment no source states in dollars shows the declared amount and the official rate it was converted at, with
    // the note that it is converted; a line with no converted payment shows neither.
    [Fact]
    public async Task GetDividendHistory_ConvertedPayments_ShowWhatTheyWereConvertedFrom()
    {
        EquityIssuer stock = await SeedStock("ENB", "Enbridge Inc.");
        await SeedDividend(stock, new DateOnly(2026, 8, 14), 0.68m);
        DbContext.Add(
            new CashDividend
            {
                EquityIssuerId = stock.Id,
                EquityListingId = stock.Presentation.Listing.Id,
                Currency = "USD",
                ExDate = new DateOnly(2026, 11, 14),
                AmountPerShare = 0.690931m,
                ConvertedFromCurrency = "CAD",
                ConvertedFromAmountPerShare = 0.97m,
                ConversionRate = 0.7123m,
                ConversionRateDate = new DateOnly(2026, 12, 1),
                Source = CashDividendSource.External,
            }
        );
        await DbContext.SaveChangesAsync();
        EquityIssuer plain = await SeedStock();
        await SeedDividend(plain, new DateOnly(2025, 2, 10), 0.25m);

        var result = await Sut().GetDividendHistory("ENB");

        result.Should().Contain("Amount Per Share | Converted From");
        result.Should().Contain("2026-11-14 | $0.690931 | 0.97 CAD at 0.7123 (2026-12-01)");
        result.Should().Contain("2026-08-14 | $0.68 | -");
        result
            .Should()
            .Contain("A converted amount is the declared amount at the official exchange rate");
        var stated = await Sut().GetDividendHistory("AAPL");
        stated.Should().NotContain("Converted From").And.NotContain("converted amount");
    }

    // A bare ticker only a listing abroad uses names that MIC:TICKER spelling to retry with.
    [Fact]
    public async Task GetDividendHistory_BareTickerListedOnlyAbroad_NamesItsMicTickerSpelling()
    {
        EquityIssuer bcp = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "BCP",
            Name: "Banco Comercial Portugues",
            MarketCountryCode: "PT",
            MarketIdentifierCode: "XLIS",
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "EUR",
            QuoteUnitMultiplier: 1m
        );
        bcp.Presentation.Listing.IdentitySourceUrl = "https://example.test/cmvm-register";
        DbContext.Add(bcp);
        await DbContext.SaveChangesAsync();

        (await Sut().GetDividendHistory("BCP"))
            .Should()
            .StartWith("Stock 'BCP' not found.")
            .And.Contain("listed as XLIS:BCP");

        // Two current US claimants make the ticker ambiguous, not missing, so no venue is offered for it.
        DbContext.AddRange(
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "BCP",
                Name: "First US Claimant",
                Cik: "0000000101",
                MarketIdentifierCode: "XNYS"
            ),
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "BCP",
                Name: "Second US Claimant",
                Cik: "0000000102",
                MarketIdentifierCode: "XNAS"
            )
        );
        await DbContext.SaveChangesAsync();

        (await Sut().GetDividendHistory("BCP")).Should().Be("Stock 'BCP' not found.");
    }
}
