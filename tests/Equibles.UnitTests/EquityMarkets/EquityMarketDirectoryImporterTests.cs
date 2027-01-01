using System.Text.Json.Nodes;
using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.EquityMarkets.BusinessLogic.Directory;
using Equibles.EquityMarkets.Data;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Equibles.EquityMarkets.Repositories;
using Equibles.Integrations.Gleif;
using Equibles.Integrations.Gleif.Models;
using Equibles.UnitTests.Euronext;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Equibles.UnitTests.EquityMarkets;

/// <summary>
/// Contract: a market pass waits for the FIRDS universe, reconciles the whole directory first, then
/// imports only rows the gate confirms as the market's own share listings, re-verifies an unchanged
/// listing monthly rather than daily, and counts a failed row without abandoning the rest.
/// </summary>
public class EquityMarketDirectoryImporterTests
{
    private const string Lei = "529900S21EQ1BO4ESM68";
    private static readonly EquityMarket Paris = EquityMarketCatalog.TryGet("euronext-paris");
    private static readonly Guid SnapshotId = Guid.NewGuid();

    private static readonly IModuleConfiguration[] Modules =
    [
        new CommonStocksModuleConfiguration(),
        new EquityMarketsModuleConfiguration(),
    ];

    // The in-memory store keys FirdsInstrumentRecord's composite primary key against the entity type of the
    // first model that touched it, so every context of a test must share one model.
    private static DbContextOptions<EquiblesFinancialDbContext> NewDbOptions()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString(), new InMemoryDatabaseRoot())
            .EnableServiceProviderCaching(false)
            .Options;
        using var prototype = new EquiblesFinancialDbContext(options, Modules);
        return new DbContextOptionsBuilder<EquiblesFinancialDbContext>(options)
            .UseModel(prototype.Model)
            .Options;
    }

    private static EquiblesFinancialDbContext NewContext(
        DbContextOptions<EquiblesFinancialDbContext> options
    )
    {
        var context = new EquiblesFinancialDbContext(options, Modules);
        context.Database.EnsureCreated();
        return context;
    }

    private static IServiceScopeFactory ScopeFactory(
        DbContextOptions<EquiblesFinancialDbContext> options
    )
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => NewContext(options));
        services.AddScoped<FirdsImportRunRepository>();
        services.AddScoped<FirdsInstrumentRecordRepository>();
        services.AddScoped<EquityIssuerRepository>();
        services.AddScoped<EquityListingRepository>();
        services.AddScoped<EquityDirectorySourceRecordRepository>();
        services.AddScoped<IsinLegalEntityLookupRepository>();
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static async Task SeedFullImport(
        DbContextOptions<EquiblesFinancialDbContext> options,
        char category = 'E'
    )
    {
        using var context = NewContext(options);
        context.Add(
            new FirdsImportRun
            {
                Authority = "ESMA",
                Kind = FirdsFileKind.Full,
                FileName = $"FULINS_{category}_20260912_01of01.zip",
                PublishedOn = new DateOnly(2026, 9, 12),
                ImportedAt = DateTime.UtcNow,
            }
        );
        await context.SaveChangesAsync();
    }

    private static async Task SeedFirds(
        DbContextOptions<EquiblesFinancialDbContext> options,
        string isin,
        string mic = "XPAR",
        string venue = "XPAR",
        string cfi = "ESVUFR",
        DateTime? terminated = null,
        string authority = "FR",
        bool? issuerRequested = null,
        string lei = Lei,
        string currency = "EUR"
    )
    {
        using var context = NewContext(options);
        context.Add(
            new FirdsInstrumentRecord
            {
                Authority = "ESMA",
                Isin = isin,
                Mic = mic,
                IssuerRequested = issuerRequested,
                Lei = lei,
                Cfi = cfi,
                Currency = currency,
                FullName = isin,
                RelevantCompetentAuthority = authority,
                RelevantTradingVenue = venue,
                TerminationDate = terminated,
                ObservedAt = DateTime.UtcNow,
            }
        );
        await context.SaveChangesAsync();
    }

    private static async Task SeedVerifiedListing(
        DbContextOptions<EquiblesFinancialDbContext> options,
        EquityMarketDirectoryRow row,
        DateTime capturedAt,
        string ticker = null,
        string lei = Lei,
        string source = "euronext"
    )
    {
        using var context = NewContext(options);
        var issuer = new EquityIssuer
        {
            Name = row.Name,
            NameAliases = [row.Name],
            LegalEntityIdentifier = lei,
        };
        var security = new EquitySecurity { Issuer = issuer, Isin = row.Isin };
        issuer.Securities.Add(security);
        security.Listings.Add(
            new EquityListing
            {
                Security = security,
                Ticker = ticker ?? row.Symbol,
                MarketIdentifierCode = row.MarketIdentifierCode,
                MarketCountryCode = "FR",
                TradingCurrency = "EUR",
                QuoteUnitMultiplier = 1m,
                IdentityState = EquityIdentityState.Verified,
                IsDirectoryListed = true,
                IdentitySourceUrl = row.SourceUrl.AbsoluteUri,
            }
        );
        context.Add(issuer);
        context.Add(
            new EquityDirectorySourceRecord
            {
                Source = source,
                SourceRecordKey = row.SourceUrl.AbsoluteUri,
                PayloadHash = Guid.NewGuid().ToString("N"),
                PayloadJson = "{}",
                CapturedAt = capturedAt,
            }
        );
        await context.SaveChangesAsync();
    }

    private static EquityMarketDirectoryRow Row(
        string isin,
        string symbol,
        string mic = "XPAR",
        string statedPrimaryMarket = null
    ) =>
        new()
        {
            Isin = isin,
            MarketIdentifierCode = mic,
            Symbol = symbol,
            Name = symbol + " SA",
            ReportedCurrency = "EUR",
            StatedPrimaryMarketIdentifierCode = statedPrimaryMarket,
            SourceUrl = new Uri($"https://live.euronext.com/en/product/equities/{isin}-{mic}"),
        };

    private static GleifIssuerIdentity Issuer(string isin, string lei = Lei) =>
        new()
        {
            RequestedIsin = isin,
            LegalEntityIdentifier = lei,
            LegalName = isin + " SE",
            EntityStatus = "ACTIVE",
            RegistrationStatus = "ISSUED",
            RelatedIsins = [isin],
        };

    private sealed record Harness(
        EquityMarketDirectoryImporter Importer,
        FakeSource Source,
        EquityDirectoryIdentityImporter Identity,
        EquityDirectorySnapshotManager Snapshots,
        GleifIdentityClient Gleif
    );

    private static Harness Build(
        DbContextOptions<EquiblesFinancialDbContext> options,
        params EquityMarketDirectoryRow[] rows
    ) => Build(options, "euronext", "euronext-paris", rows);

    private static Harness Build(
        DbContextOptions<EquiblesFinancialDbContext> options,
        string sourceKey,
        string marketCode,
        EquityMarketDirectoryRow[] rows,
        params FakeSource[] moreProductSources
    )
    {
        var scopeFactory = ScopeFactory(options);
        var identity = Substitute.For<EquityDirectoryIdentityImporter>(scopeFactory);
        identity
            .ImportListing(Arg.Any<EquityDirectoryListingInput>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Guid.NewGuid()));
        var snapshots = Substitute.For<EquityDirectorySnapshotManager>(scopeFactory);
        snapshots
            .Reconcile(Arg.Any<EquityDirectorySnapshotInput>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(SnapshotId));
        var gleif = Substitute.For<GleifIdentityClient>(
            new HttpClient(),
            NullLogger<GleifIdentityClient>.Instance
        );
        gleif
            .GetIssuerForIsin(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(Issuer(call.Arg<string>())));
        var source = new FakeSource(rows, sourceKey, marketCode);
        var importer = new EquityMarketDirectoryImporter(
            [source],
            [
                new FakeProductSource(source),
                .. moreProductSources.Select(more => new FakeProductSource(more)),
            ],
            gleif,
            identity,
            snapshots,
            scopeFactory,
            Substitute.For<ILogger<EquityMarketDirectoryImporter>>()
        );
        return new Harness(importer, source, identity, snapshots, gleif);
    }

    [Fact]
    public async Task TheProductPass_AdmitsEveryLineFirdsRecordsAsAProductOnTheMarketWithItsKind()
    {
        var options = NewDbOptions();
        await SeedFullImport(options);
        await SeedFullImport(options, 'C');
        await SeedFirds(
            options,
            "IE00B5BMR087",
            mic: "XETA",
            venue: "XLON",
            cfi: "CEOGES",
            authority: "IE"
        );
        await SeedFirds(
            options,
            "IE0009JOT9U1",
            mic: "XETA",
            venue: "XFRA",
            cfi: "EYAYFT",
            authority: "IE"
        );
        await SeedFirds(
            options,
            "DE0007164600",
            mic: "XETA",
            venue: "XETA",
            cfi: "ESVUFR",
            authority: "DE"
        );
        var harness = Build(
            options,
            "xetra-etp",
            "xetra",
            [
                Row("IE00B5BMR087", "SXR8", mic: "XETR"),
                Row("IE0009JOT9U1", "IGLD", mic: "XETR"),
                Row("DE0007164600", "SAP", mic: "XETR"),
                Row("IE000UNKNOWN0", "NONE", mic: "XETR"),
            ]
        );

        var result = await harness.Importer.ImportExchangeTradedProducts(
            EquityMarketCatalog.TryGet("xetra"),
            CancellationToken.None
        );

        (result.Error, result.Imported, result.Skipped).Should().Be(((string)null, 2, 2));
        await harness
            .Snapshots.Received(1)
            .Reconcile(
                Arg.Is<EquityDirectorySnapshotInput>(input =>
                    input.Source == "xetra-etp" && input.ExchangeTradedProducts
                ),
                Arg.Any<CancellationToken>()
            );
        await harness
            .Identity.Received(1)
            .ImportListing(
                Arg.Is<EquityDirectoryListingInput>(input =>
                    input.Ticker == "SXR8"
                    && input.SecurityType == EquitySecurityKind.ExchangeTradedFund
                    && input.TradingCurrency == "EUR"
                ),
                Arg.Any<CancellationToken>()
            );
        await harness
            .Identity.Received(1)
            .ImportListing(
                Arg.Is<EquityDirectoryListingInput>(input =>
                    input.Ticker == "IGLD"
                    && input.SecurityType == EquitySecurityKind.ExchangeTradedNote
                ),
                Arg.Any<CancellationToken>()
            );
    }

    // A venue that publishes its funds and its commodities and notes as two lists runs both, each reconciled under its own
    // key; a line FIRDS files as debt has no product record and is refused, whichever list names it.
    [Fact]
    public async Task TheProductPass_RunsEveryListTheMarketPublishes()
    {
        var options = NewDbOptions();
        await SeedFullImport(options);
        await SeedFullImport(options, 'C');
        await SeedFirds(
            options,
            "IE00B5BMR087",
            mic: "XETA",
            venue: "XLON",
            cfi: "CEOGES",
            authority: "IE"
        );
        await SeedFirds(options, "IE0009JOT9U1", mic: "XETA", venue: "XETA", cfi: "EYAYFT");
        await SeedFirds(options, "JE00B1VS3770", mic: "XETA", venue: "XETA", cfi: "DAZSPR");
        var notes = new FakeSource(
            [Row("IE0009JOT9U1", "IGLD", mic: "XETR"), Row("JE00B1VS3770", "PHAU", mic: "XETR")],
            "xetra-etc-etn",
            "xetra"
        );
        var harness = Build(
            options,
            "xetra-etp",
            "xetra",
            [Row("IE00B5BMR087", "SXR8", mic: "XETR")],
            notes
        );

        var result = await harness.Importer.ImportExchangeTradedProducts(
            EquityMarketCatalog.TryGet("xetra"),
            CancellationToken.None
        );

        (result.Error, result.Listings, result.Imported, result.Skipped)
            .Should()
            .Be(((string)null, 3, 2, 1));
        (harness.Source.Captures, notes.Captures).Should().Be((1, 1));
        foreach (var key in new[] { "xetra-etp", "xetra-etc-etn" })
        {
            await harness
                .Snapshots.Received(1)
                .Reconcile(
                    Arg.Is<EquityDirectorySnapshotInput>(input =>
                        input.Source == key && input.ExchangeTradedProducts
                    ),
                    Arg.Any<CancellationToken>()
                );
        }
        await harness
            .Identity.Received(1)
            .ImportListing(
                Arg.Is<EquityDirectoryListingInput>(input =>
                    input.Ticker == "IGLD"
                    && input.Source == "xetra-etc-etn"
                    && input.SecurityType == EquitySecurityKind.ExchangeTradedNote
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task TheProductPass_AdmitsASubFundWhoseUmbrellaGleifMapsTheIsinTo()
    {
        const string umbrella = "549300Q7FFITMZ2PFZ28";
        var options = NewDbOptions();
        await SeedFullImport(options);
        await SeedFullImport(options, 'C');
        await SeedFirds(
            options,
            "IE00B5BMR087",
            mic: "XETA",
            venue: "XLON",
            cfi: "CEOGES",
            authority: "IE"
        );
        var harness = Build(
            options,
            "xetra-etp",
            "xetra",
            [Row("IE00B5BMR087", "SXR8", mic: "XETR")]
        );
        harness
            .Gleif.GetIssuerForIsin("IE00B5BMR087", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Issuer("IE00B5BMR087", umbrella)));
        harness
            .Gleif.GetUmbrellaFundLei(Lei, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(umbrella));
        harness
            .Gleif.GetIssuerForLei(Lei, Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult(
                    new GleifIssuerIdentity
                    {
                        RequestedLei = Lei,
                        LegalEntityIdentifier = Lei,
                        LegalName = "iShares Core S&P 500 UCITS ETF",
                        EntityStatus = "ACTIVE",
                        RegistrationStatus = "ISSUED",
                    }
                )
            );

        var result = await harness.Importer.ImportExchangeTradedProducts(
            EquityMarketCatalog.TryGet("xetra"),
            CancellationToken.None
        );

        (result.Error, result.Imported, result.Failed).Should().Be(((string)null, 1, 0));
        await harness
            .Identity.Received(1)
            .ImportListing(
                Arg.Is<EquityDirectoryListingInput>(input =>
                    input.LegalEntityIdentifier == Lei
                    && input.IssuerName == "iShares Core S&P 500 UCITS ETF"
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task TheProductPass_WaitsForTheCollectiveInvestmentFiles()
    {
        var options = NewDbOptions();
        await SeedFullImport(options);
        var harness = Build(
            options,
            "xetra-etp",
            "xetra",
            [Row("IE00B5BMR087", "SXR8", mic: "XETR")]
        );

        var result = await harness.Importer.ImportExchangeTradedProducts(
            EquityMarketCatalog.TryGet("xetra"),
            CancellationToken.None
        );

        result.Error.Should().NotBeNull();
        harness.Source.Captures.Should().Be(0);
    }

    [Fact]
    public async Task WithoutAFirdsFullImport_TheMarketPassWaitsAndTouchesNothing()
    {
        var options = NewDbOptions();
        var harness = Build(options, Row("FR0000120271", "TTE"));

        var result = await harness.Importer.Import(Paris, CancellationToken.None);

        result.Error.Should().Contain("FIRDS universe");
        result.Listings.Should().Be(0);
        harness.Source.Captures.Should().Be(0);
        await harness
            .Snapshots.DidNotReceive()
            .Reconcile(Arg.Any<EquityDirectorySnapshotInput>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheWholeDirectoryIsReconciled_ThenOnlyPrimaryVenueSharesAreImported()
    {
        var options = NewDbOptions();
        await SeedFullImport(options);
        await SeedFirds(options, "FR0000120271");
        await SeedFirds(options, "NL0000235190", venue: "XAMS");
        await SeedFirds(options, "FR0010451203", cfi: "EDCNFR");
        await SeedFirds(options, "FR0000121014", terminated: DateTime.UtcNow.AddDays(-1));
        var rows = new[]
        {
            Row("FR0000120271", "TTE"),
            Row("NL0000235190", "AIR"),
            Row("FR0010451203", "RXL"),
            Row("FR0000121014", "MC"),
            Row("FR0000120073", "AI"),
        };
        var harness = Build(options, rows);

        var result = await harness.Importer.Import(Paris, CancellationToken.None);

        result.Error.Should().BeNull();
        result.Listings.Should().Be(5);
        result.Imported.Should().Be(1);
        result
            .Skipped.Should()
            .Be(
                4,
                "a secondary venue, a receipt, a terminated line and an unknown ISIN are not primary-venue shares"
            );
        result.Failed.Should().Be(0);
        result.Current.Should().Be(0);
        harness.Source.Resolved.Should().Equal("FR0000120271");
        await harness
            .Snapshots.Received(1)
            .Reconcile(
                Arg.Is<EquityDirectorySnapshotInput>(input =>
                    input.Source == "euronext"
                    && !input.ExchangeTradedProducts
                    && input.EvidenceSource == "fake-euronext-directory-v1"
                    && input.SourceRecordKey == FakeSource.DirectoryUrl
                    && input.MarketCountryCode == "FR"
                    && input.MarketIdentifierCodes.SequenceEqual(Paris.MarketIdentifierCodes)
                    && input.Listings.Count == 5
                    && input.Listings.Any(key =>
                        key.Isin == "FR0000120073"
                        && key.Ticker == "AI"
                        && key.MarketIdentifierCode == "XPAR"
                    )
                ),
                Arg.Any<CancellationToken>()
            );
        await harness
            .Identity.Received(1)
            .ImportListing(
                Arg.Is<EquityDirectoryListingInput>(input =>
                    input.Isin == "FR0000120271"
                    && input.Ticker == "TTE"
                    && input.Source == "euronext"
                    && input.DirectorySnapshotId == SnapshotId
                    && input.LegalEntityIdentifier == Lei
                    && input.TradingCurrency == "EUR"
                    && input.QuoteUnitMultiplier == 1m
                ),
                Arg.Any<CancellationToken>()
            );
    }

    // ABN AMRO lists certificates of its shares on Amsterdam and no share (FIRDS row read on 2026-12-02). The second
    // receipt is not a register row: its issuer also lists a share, so the receipt is a second line of the company.
    [Theory]
    [InlineData("GB00B9275X97", "213800VT5KBM7JLIV118", "2138003PFXHA22YPN676", false, true)]
    [InlineData("US46625H1005", "54930049CEWDI46Y3U28", "8I5DZWZKVSZI1NUHU748", false, false)]
    [InlineData("US46625H1005", "54930049CEWDI46Y3U28", "8I5DZWZKVSZI1NUHU748", true, true)]
    public async Task RecordedIssuerEntitiesPassThroughPreparationAndOperatorsNeedCorroboration(
        string isin,
        string registerLei,
        string agencyLei,
        bool corroborates,
        bool admits
    )
    {
        var market = EquityMarketCatalog.TryGet("lse");
        var now = new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
        var opts = NewDbOptions();
        using var context = NewContext(opts);
        var home = new FirdsInstrumentRecord
        {
            Authority = "FCA",
            Isin = isin,
            Cfi = "ESVUFR",
            Lei = registerLei,
            Mic = "AIMX",
            RelevantTradingVenue = "AIMX",
            FirstTradeDate = now.AddYears(-1),
        };
        context.Add(home);
        if (corroborates)
        {
            // Use the recorded operator's own share and an issuer-requested corroborating claim to
            // test that the positive operator list does not prohibit its admission.
            context.Add(
                new FirdsInstrumentRecord
                {
                    Authority = "ESMA",
                    Isin = isin,
                    Cfi = "ESVUFR",
                    Lei = agencyLei,
                    Mic = "HAMB",
                    RelevantTradingVenue = "HAMB",
                    FirstTradeDate = now.AddYears(-1),
                    IssuerRequested = true,
                }
            );
        }
        await context.SaveChangesAsync();
        var captured = JsonNode.Parse(
            await File.ReadAllTextAsync(
                Path.Combine(
                    AppContext.BaseDirectory,
                    "TestAssets",
                    "Gleif",
                    "firds-disagreement-entities.json"
                )
            )
        );
        var agency = (JsonObject)captured[agencyLei].DeepClone();
        agency["relationships"] = new JsonObject
        {
            ["isins"] = new JsonObject
            {
                ["links"] = new JsonObject
                {
                    ["related"] = $"https://api.gleif.org/api/v1/lei-records/{agencyLei}/isins",
                },
            },
        };
        var meta = new JsonObject
        {
            ["goldenCopy"] = new JsonObject { ["publishDate"] = "2026-12-23T00:00:00Z" },
            ["pagination"] = new JsonObject { ["total"] = 1 },
        };
        var bodies = new[]
        {
            new JsonObject
            {
                ["meta"] = meta.DeepClone(),
                ["data"] = new JsonArray(agency),
            }.ToJsonString(),
            new JsonObject
            {
                ["meta"] = meta.DeepClone(),
                ["links"] = new JsonObject(),
                ["data"] = new JsonArray(
                    new JsonObject
                    {
                        ["type"] = "isins",
                        ["attributes"] = new JsonObject { ["lei"] = agencyLei, ["isin"] = isin },
                    }
                ),
            }.ToJsonString(),
            new JsonObject
            {
                ["meta"] = meta.DeepClone(),
                ["data"] = captured[registerLei].DeepClone(),
            }.ToJsonString(),
        };
        using var http = new HttpClient(new EuronextDirectoryTestHandler(bodies));
        var preparer = new EquityMarketDirectoryRowPreparer(
            new GleifIdentityClient(http, NullLogger<GleifIdentityClient>.Instance),
            ScopeFactory(opts)
        );
        var url = new Uri("https://www.londonstockexchange.com/");
        var row = new EquityMarketDirectoryRow
        {
            Isin = isin,
            MarketIdentifierCode = "AIMX",
            Symbol = "SHARE",
            SourceUrl = url,
        };
        var product = new EquityMarketDirectoryProduct
        {
            SourceIssuerIdentifier = registerLei,
            SourceUrl = url,
        };
        var admission = new EquityMarketDirectoryAdmission(home);
        if (!admits)
        {
            var refusal = await Assert.ThrowsAsync<InvalidDataException>(() =>
                preparer.Prepare(
                    market,
                    "lse",
                    row,
                    product,
                    admission,
                    false,
                    true,
                    now,
                    CancellationToken.None
                )
            );
            Assert.Equal("FIRDS and GLEIF disagree on the security's issuer.", refusal.Message);
            return;
        }
        var input = await preparer.Prepare(
            market,
            "lse",
            row,
            product,
            admission,
            false,
            true,
            now,
            CancellationToken.None
        );
        Assert.True(input.ProvisionalIssuer);
        Assert.Equal(corroborates ? agencyLei : registerLei, input.LegalEntityIdentifier);
        Assert.Equal([isin], input.RelatedIsins);
    }

    [Fact]
    public async Task CasaDeBucovinaWaitsWhenTheHomeRegisterNamesTheInactiveIssuer()
    {
        const string isin = "ROBUCMACNOR5";
        const string homeLei = "2549003JCE4UBBB88S53";
        const string reporterLei = "213800D1EI4B9WTWWD28";
        var market = EquityMarketCatalog.TryGet("bucharest");
        var london = EquityMarketCatalog.TryGet("lse");
        var url = new Uri("https://bvb.ro/");
        var row = new EquityMarketDirectoryRow
        {
            Isin = isin,
            MarketIdentifierCode = "XBSE",
            Symbol = "BCM",
            ReportedCurrency = "RON",
            SourceUrl = url,
        };
        var options = NewDbOptions();
        await using var context = NewContext(options);
        context.AddRange(
            new FirdsInstrumentRecord
            {
                Authority = "ESMA",
                Isin = isin,
                Cfi = "ESVUFR",
                Lei = homeLei,
                Mic = "XBSE",
                RelevantTradingVenue = "XBSE",
                Currency = "RON",
            },
            new FirdsInstrumentRecord
            {
                Authority = "FCA",
                Isin = isin,
                Cfi = "ESVUFR",
                Lei = reporterLei,
                Mic = "XLOM",
                RelevantTradingVenue = "XLOM",
            }
        );
        await context.SaveChangesAsync();
        var register = new FirdsInstrumentRecordRepository(context);
        var now = DateTime.UtcNow;
        var home = await register.GetLiveShare(
            isin,
            market.FirdsAuthority,
            market.FirdsVenueCodes,
            now
        );
        Assert.Equal(homeLei, home.Lei);
        Assert.True(EquityMarketDirectoryGate.IsHomeShare(market, row, home));
        Assert.Null(
            await register.GetLiveShare(isin, london.FirdsAuthority, london.FirdsVenueCodes, now)
        );

        var gleif = new GleifIssuerIdentity
        {
            RequestedIsin = isin,
            LegalEntityIdentifier = homeLei,
            LegalName = "Casa de Bucovina",
            RelatedIsins = [isin],
            EntityStatus = "INACTIVE",
            RegistrationStatus = "RETIRED",
        };
        Assert.False(FirdsIssuerDisagreement.Applies(home, gleif));
        var product = new EquityMarketDirectoryProduct
        {
            SourceIssuerIdentifier = homeLei,
            SourceUrl = url,
        };
        var refusal = Assert.Throws<InvalidDataException>(() =>
            EquityMarketDirectoryImporter.CreateInput(
                market,
                EquityMarketCatalog.RegisterDirectorySource,
                row,
                product,
                home,
                gleif
            )
        );
        Assert.Equal("GLEIF issuer is not a current legal identity.", refusal.Message);

        using var http = new HttpClient();
        var client = Substitute.For<GleifIdentityClient>(
            http,
            NullLogger<GleifIdentityClient>.Instance
        );
        client.GetIssuerForIsin(isin, Arg.Any<CancellationToken>()).Returns(gleif);
        var preparer = new EquityMarketDirectoryRowPreparer(client, ScopeFactory(options));

        var preparedRefusal = await Assert.ThrowsAsync<InvalidDataException>(() =>
            preparer.Prepare(
                market,
                EquityMarketCatalog.RegisterDirectorySource,
                row,
                product,
                new EquityMarketDirectoryAdmission(home),
                false,
                now,
                CancellationToken.None
            )
        );
        Assert.Equal(refusal.Message, preparedRefusal.Message);
        Assert.Empty(await context.Set<EquityDirectorySourceRecord>().ToListAsync());
    }

    [Fact]
    public async Task AReceiptThatIsItsIssuersOnlyLine_IsImportedAsADepositaryReceipt()
    {
        const string abnAmro = "BFXS5XCH7N0Y05NIXW11";
        var amsterdam = EquityMarketCatalog.TryGet("euronext-amsterdam");
        var options = NewDbOptions();
        await SeedFullImport(options);
        await SeedFirds(
            options,
            "NL0011540547",
            "XAMS",
            "XAMS",
            "EDSXDR",
            authority: "NL",
            lei: abnAmro
        );
        await SeedFirds(options, "NL0000852523", "XAMS", "XAMS", "EDSXNR", authority: "NL");
        await SeedFirds(options, "NL0000235190", "XAMS", "XAMS", authority: "NL");
        var harness = Build(
            options,
            "euronext",
            "euronext-amsterdam",
            [Row("NL0011540547", "ABN", "XAMS"), Row("NL0000852523", "SECOND", "XAMS")]
        );
        harness
            .Gleif.GetIssuerForIsin("NL0011540547", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Issuer("NL0011540547", abnAmro)));

        var result = await harness.Importer.Import(amsterdam, CancellationToken.None);

        result.Error.Should().BeNull();
        (result.Imported, result.Skipped, result.Failed).Should().Be((1, 1, 0));
        await harness
            .Identity.Received(1)
            .ImportListing(
                Arg.Is<EquityDirectoryListingInput>(input =>
                    input.Isin == "NL0011540547"
                    && input.LegalEntityIdentifier == abnAmro
                    && input.SecurityType == EquitySecurityKind.DepositaryReceipt
                ),
                Arg.Any<CancellationToken>()
            );
    }

    // OMC Tankers lists only a receipt on Euronext Growth Oslo. GLEIF maps the receipt's ISIN to the registrar keeping
    // it, whose nine ISINs the register files under three companies and never under the registrar (read 2026-12-02), so
    // the company the register names is the issuer, confirmed through GLEIF, and claims that one ISIN.
    [Fact]
    public async Task AReceiptGleifRegistersToItsRegistrar_TakesTheCompanyItsRegisterNames()
    {
        const string registrar = "6367005P4D1VRKCB0O07";
        const string omcTankers = "213800UN25ILPRUQVA75";
        string[] registered =
        [
            "NO0012785098",
            "NO0013597419",
            "NO0013036814",
            "NO0013758250",
            "NO0012843079",
            "NO0012748609",
            "NO0013759159",
            "NO0013326033",
            "NO0012751991",
        ];
        var oslo = EquityMarketCatalog.TryGet("euronext-oslo");
        var options = NewDbOptions();
        await SeedFullImport(options);
        await SeedFirds(
            options,
            "NO0013759159",
            "MERK",
            "MERK",
            "EDSXDR",
            authority: "NO",
            lei: omcTankers
        );
        await SeedFirds(
            options,
            "NO0013036814",
            "MERK",
            "MERK",
            "EDSXDR",
            authority: "NO",
            lei: "2138002THGIF5AGMVR57"
        );
        await SeedFirds(
            options,
            "NO0013597419",
            "XOSL",
            "XOSL",
            "EDSXDR",
            authority: "NO",
            lei: "5493005YJTU769NW5I10"
        );
        var harness = Build(
            options,
            "euronext",
            "euronext-oslo",
            [Row("NO0013759159", "OMC", "MERK")]
        );
        harness
            .Gleif.GetIssuerForIsin("NO0013759159", Arg.Any<CancellationToken>())
            .Returns(
                new GleifIssuerIdentity
                {
                    RequestedIsin = "NO0013759159",
                    LegalEntityIdentifier = registrar,
                    LegalName = "EQURO ISSUER SERVICES AS",
                    EntityStatus = "ACTIVE",
                    RegistrationStatus = "ISSUED",
                    RelatedIsins = [.. registered],
                    RelatedIsinCount = registered.Length,
                }
            );
        harness
            .Gleif.GetIssuerForLei(omcTankers, Arg.Any<CancellationToken>())
            .Returns(
                new GleifIssuerIdentity
                {
                    RequestedLei = omcTankers,
                    LegalEntityIdentifier = omcTankers,
                    LegalName = "OMC TANKERS LTD.",
                    EntityStatus = "ACTIVE",
                    RegistrationStatus = "ISSUED",
                }
            );

        var result = await harness.Importer.Import(oslo, CancellationToken.None);

        result.Error.Should().BeNull();
        (result.Imported, result.Skipped, result.Failed).Should().Be((1, 0, 0));
        await harness
            .Identity.Received(1)
            .ImportListing(
                Arg.Is<EquityDirectoryListingInput>(input =>
                    input.Isin == "NO0013759159"
                    && input.LegalEntityIdentifier == omcTankers
                    && input.IssuerName == "OMC TANKERS LTD."
                    && input.RelatedIsins.SequenceEqual(new[] { "NO0013759159" })
                    && input.SecurityType == EquitySecurityKind.DepositaryReceipt
                ),
                Arg.Any<CancellationToken>()
            );
    }

    // The British register files receipts of many companies under the operator of the venue that reported them
    // (rows read 2026-12-02). Were GLEIF to map such a receipt to its company, the register's entity names other
    // receipts and the company's ISINs prove nothing of a registrar, so the two sources stay in disagreement.
    [Fact]
    public async Task AReceiptWhoseRegisterNamesTheIssuerOfOtherReceipts_StaysRefused()
    {
        const string venueOperator = "21380063ZX54EUEMBR73";
        const string company = "7V6Z97IO7R1SEAO84Q32";
        var stockholm = EquityMarketCatalog.TryGet("nasdaq-stockholm");
        var options = NewDbOptions();
        await SeedFullImport(options);
        await SeedFirds(
            options,
            "SE0011115963",
            "MNSE",
            "MNSE",
            "EDSXDR",
            authority: "SE",
            lei: venueOperator
        );
        await SeedFirds(
            options,
            "AU0000045098",
            "MNSE",
            "MNSE",
            "EDSNXR",
            authority: "SE",
            lei: venueOperator
        );
        var harness = Build(
            options,
            "nasdaq-nordic",
            "nasdaq-stockholm",
            [Row("SE0011115963", "VNE-SDB", "FNSE")]
        );
        harness
            .Gleif.GetIssuerForIsin("SE0011115963", Arg.Any<CancellationToken>())
            .Returns(
                new GleifIssuerIdentity
                {
                    RequestedIsin = "SE0011115963",
                    LegalEntityIdentifier = company,
                    LegalName = "The company",
                    EntityStatus = "ACTIVE",
                    RegistrationStatus = "ISSUED",
                    RelatedIsins = ["SE0011115963", "AU0000045098"],
                    RelatedIsinCount = 2,
                }
            );

        var result = await harness.Importer.Import(stockholm, CancellationToken.None);

        (result.Imported, result.Failed).Should().Be((0, 1));
        await harness
            .Gleif.DidNotReceive()
            .GetIssuerForLei(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await harness
            .Identity.DidNotReceive()
            .ImportListing(Arg.Any<EquityDirectoryListingInput>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AShareFirdsHomesOnAnUnsoughtVenue_IsImportedOnTheMarketItsIssuerSought()
    {
        var options = NewDbOptions();
        await SeedFullImport(options);
        // A Growth transfer FIRDS homes on an MTF the issuer never sought; the issuer sought only Paris.
        await SeedFirds(options, "FR001401AOZ5", "ALXP", "SGMU", issuerRequested: true);
        await SeedFirds(options, "FR001401AOZ5", "SGMU", "SGMU", issuerRequested: false);
        // The same shape for a Canadian-issued share, whose Toronto home no FIRDS register reports.
        await SeedFirds(
            options,
            "CA03753D1042",
            "XMLI",
            "FRAB",
            authority: "DE",
            issuerRequested: true
        );
        await SeedFirds(
            options,
            "CA03753D1042",
            "FRAB",
            "FRAB",
            authority: "DE",
            issuerRequested: false
        );
        var harness = Build(
            options,
            Row("FR001401AOZ5", "ALPRO", "ALXP"),
            Row("CA03753D1042", "MLAPX", "XMLI")
        );

        var result = await harness.Importer.Import(Paris, CancellationToken.None);

        result.Error.Should().BeNull();
        result.Imported.Should().Be(1);
        result.Skipped.Should().Be(1);
        result.Failed.Should().Be(0);
        harness.Source.Resolved.Should().Equal("FR001401AOZ5");
    }

    [Fact]
    public async Task ARowEuronextHomesOnASiblingMarket_IsSkippedWithoutAnyLookup()
    {
        var options = NewDbOptions();
        await SeedFullImport(options);
        await SeedFirds(options, "BE0974278104", authority: "BE");
        var row = Row("BE0974278104", "ABO", "XPAR", "XBRU");
        row.SourceUrl = new Uri("https://live.euronext.com/en/product/equities/BE0974278104-XBRU");
        var harness = Build(options, row);

        var result = await harness.Importer.Import(Paris, CancellationToken.None);

        result.Error.Should().BeNull();
        result.Listings.Should().Be(1);
        result
            .Skipped.Should()
            .Be(
                1,
                "the directory homes the line on Brussels even where FIRDS files its relevant venue on Paris"
            );
        result.Imported.Should().Be(0);
        result.Failed.Should().Be(0);
        harness.Source.Resolved.Should().BeEmpty();
        await harness
            .Identity.DidNotReceive()
            .ImportListing(Arg.Any<EquityDirectoryListingInput>(), Arg.Any<CancellationToken>());
        await harness
            .Gleif.DidNotReceive()
            .GetIssuerForIsin(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AFailedRow_IsCountedAndTheRestOfTheMarketStillImports()
    {
        var options = NewDbOptions();
        await SeedFullImport(options);
        await SeedFirds(options, "FR0000120271");
        await SeedFirds(options, "FR0000120073");
        await SeedFirds(options, "FR0000125486");
        var harness = Build(
            options,
            Row("FR0000120271", "TTE"),
            Row("FR0000120073", "AI"),
            Row("FR0000125486", "DG")
        );
        harness
            .Gleif.GetIssuerForIsin("FR0000120073", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Issuer("FR0000120073", lei: "969500KLZPNMO8TUM811")));
        harness
            .Identity.ImportListing(
                Arg.Is<EquityDirectoryListingInput>(input => input.Isin == "FR0000125486"),
                Arg.Any<CancellationToken>()
            )
            .Returns<Task<Guid>>(_ =>
                throw new InvalidDataException("symbol owned by another listing")
            );

        var result = await harness.Importer.Import(Paris, CancellationToken.None);

        result.Imported.Should().Be(1);
        result.Failed.Should().Be(2, "a FIRDS/GLEIF issuer mismatch and a refused identity write");
        result.Skipped.Should().Be(0);
        harness.Source.Resolved.Should().Equal("FR0000120271", "FR0000120073", "FR0000125486");
    }

    [Fact]
    public async Task AVerifiedUnchangedListingCapturedThisMonth_IsCurrentWithoutAnyLookup()
    {
        var options = NewDbOptions();
        await SeedFullImport(options);
        await SeedFirds(options, "FR0000120271");
        var row = Row("FR0000120271", "TTE");
        await SeedVerifiedListing(options, row, DateTime.UtcNow.AddDays(-10));
        var harness = Build(options, row);

        var result = await harness.Importer.Import(Paris, CancellationToken.None);

        result.Current.Should().Be(1);
        result.Imported.Should().Be(0);
        harness.Source.Resolved.Should().BeEmpty();
        await harness
            .Gleif.DidNotReceive()
            .GetIssuerForIsin(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await harness
            .Identity.DidNotReceive()
            .ImportListing(Arg.Any<EquityDirectoryListingInput>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("MTAH", "MTAA", 0)]
    [InlineData("MTAA", "MTAA", 1)]
    [InlineData("MTAH", "MTAH", 1)]
    public async Task ARegularMilanLine_ReimportsWhileItsShareIsPresentedOnTheAfterHoursLine(
        string presentedMic,
        string rowMic,
        int current
    )
    {
        var milan = EquityMarketCatalog.TryGet("euronext-milan");
        var options = NewDbOptions();
        await SeedFullImport(options);
        await SeedFirds(options, "IT0000062072", mic: "MTAA", venue: "MTAA", authority: "IT");
        var regular = Row("IT0000062072", "G", mic: "MTAA");
        var afterHours = Row("IT0000062072", "2G", mic: "MTAH");
        using (var context = NewContext(options))
        {
            var issuer = new EquityIssuer
            {
                Name = regular.Name,
                NameAliases = [regular.Name, afterHours.Name],
                LegalEntityIdentifier = Lei,
            };
            var security = new EquitySecurity { Issuer = issuer, Isin = regular.Isin };
            issuer.Securities.Add(security);
            foreach (var line in new[] { regular, afterHours })
            {
                security.Listings.Add(
                    new EquityListing
                    {
                        Security = security,
                        Ticker = line.Symbol,
                        MarketIdentifierCode = line.MarketIdentifierCode,
                        MarketCountryCode = "IT",
                        TradingCurrency = "EUR",
                        QuoteUnitMultiplier = 1m,
                        IdentityState = EquityIdentityState.Verified,
                        IsDirectoryListed = true,
                        IdentitySourceUrl = line.SourceUrl.AbsoluteUri,
                    }
                );
                context.Add(
                    new EquityDirectorySourceRecord
                    {
                        Source = "euronext",
                        SourceRecordKey = line.SourceUrl.AbsoluteUri,
                        PayloadHash = Guid.NewGuid().ToString("N"),
                        PayloadJson = "{}",
                        CapturedAt = DateTime.UtcNow.AddDays(-1),
                    }
                );
            }
            issuer.Presentation = new EquityIssuerPresentation
            {
                Issuer = issuer,
                Listing = security.Listings.Single(row => row.MarketIdentifierCode == presentedMic),
            };
            context.Add(issuer);
            // Another share presented on its after-hours line must not reopen this one.
            var other = new EquityIssuer { Name = "Other SpA", NameAliases = ["Other SpA"] };
            var otherSecurity = new EquitySecurity { Issuer = other, Isin = "IT0003128367" };
            other.Securities.Add(otherSecurity);
            var otherLine = new EquityListing
            {
                Security = otherSecurity,
                Ticker = "2ENEL",
                MarketIdentifierCode = "MTAH",
                MarketCountryCode = "IT",
                IdentityState = EquityIdentityState.Verified,
            };
            otherSecurity.Listings.Add(otherLine);
            other.Presentation = new EquityIssuerPresentation
            {
                Issuer = other,
                Listing = otherLine,
            };
            context.Add(other);
            await context.SaveChangesAsync();
        }
        var harness = Build(
            options,
            "euronext",
            "euronext-milan",
            [rowMic == "MTAA" ? regular : afterHours]
        );

        var result = await harness.Importer.Import(milan, CancellationToken.None);

        result.Skipped.Should().Be(0);
        result.Current.Should().Be(current);
        result.Imported.Should().Be(1 - current);
        if (current == 0)
            await harness
                .Identity.Received(1)
                .ImportListing(
                    Arg.Is<EquityDirectoryListingInput>(input =>
                        input.MarketIdentifierCode == "MTAA"
                        && input.ExtendedSessionMarketIdentifierCodes.SequenceEqual(
                            new[] { "MTAH" }
                        )
                    ),
                    Arg.Any<CancellationToken>()
                );
    }

    [Fact]
    public async Task MissingLeiReopensRecentListingAndUsesExactFirdsRecovery()
    {
        var options = NewDbOptions();
        await SeedFullImport(options);
        await SeedFirds(options, "FR0000120271");
        var row = Row("FR0000120271", "TTE");
        await SeedVerifiedListing(options, row, DateTime.UtcNow.AddHours(-1), lei: null);
        var harness = Build(options, row);
        harness
            .Gleif.GetIssuerForIsin(row.Isin, Arg.Any<CancellationToken>())
            .Returns(new GleifIssuerIdentity { RequestedIsin = row.Isin });
        harness
            .Gleif.GetIssuerForLei(Lei, Arg.Any<CancellationToken>())
            .Returns(
                new GleifIssuerIdentity
                {
                    RequestedLei = Lei,
                    LegalEntityIdentifier = Lei,
                    EntityStatus = "ACTIVE",
                    RegistrationStatus = "ISSUED",
                }
            );
        var result = await harness.Importer.Import(Paris, CancellationToken.None);
        result.Current.Should().Be(0);
        result.Imported.Should().Be(1);
        result.Failed.Should().Be(0);
        await harness.Gleif.Received(1).GetIssuerForLei(Lei, Arg.Any<CancellationToken>());
        await harness
            .Identity.Received(1)
            .ImportListing(
                Arg.Is<EquityDirectoryListingInput>(input =>
                    input.LegalEntityIdentifier == Lei
                    && input.RelatedIsins.SequenceEqual(new[] { row.Isin })
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task PrimaryLookupFailureNeverFallsBackToAnotherIdentityRoute()
    {
        var options = NewDbOptions();
        await SeedFullImport(options);
        await SeedFirds(options, "FR0000120271");
        var row = Row("FR0000120271", "TTE");
        var harness = Build(options, row);
        harness
            .Gleif.GetIssuerForIsin(row.Isin, Arg.Any<CancellationToken>())
            .Returns<Task<GleifIssuerIdentity>>(_ =>
                throw new InvalidDataException("ambiguous identity")
            );
        var result = await harness.Importer.Import(Paris, CancellationToken.None);
        result.Failed.Should().Be(1);
        result.Imported.Should().Be(0);
        await harness
            .Gleif.DidNotReceive()
            .GetIssuerForLei(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AListingCapturedOverAMonthAgo_IsReverified()
    {
        var options = NewDbOptions();
        await SeedFullImport(options);
        await SeedFirds(options, "FR0000120271");
        var row = Row("FR0000120271", "TTE");
        await SeedVerifiedListing(
            options,
            row,
            DateTime.UtcNow
                - EquityMarketDirectoryImporter.ReverificationInterval
                - TimeSpan.FromHours(1)
        );
        var harness = Build(options, row);

        var result = await harness.Importer.Import(Paris, CancellationToken.None);

        result.Current.Should().Be(0);
        result.Imported.Should().Be(1);
        harness.Source.Resolved.Should().Equal("FR0000120271");
    }

    [Fact]
    public async Task AChangedSymbol_IsReverifiedEvenWhenCapturedYesterday()
    {
        var options = NewDbOptions();
        await SeedFullImport(options);
        await SeedFirds(options, "FR0000120271");
        var row = Row("FR0000120271", "TTE");
        await SeedVerifiedListing(options, row, DateTime.UtcNow.AddDays(-1), ticker: "FP");
        var harness = Build(options, row);

        var result = await harness.Importer.Import(Paris, CancellationToken.None);

        result.Current.Should().Be(0);
        result.Imported.Should().Be(1);
    }

    [Fact]
    public async Task AXetraRow_IsImportedOnlyWhenTheListAndFirdsAgreeItsHomeIsDeutscheBoerse()
    {
        var options = NewDbOptions();
        await SeedFullImport(options);
        await SeedFirds(options, "DE0007164600", mic: "XETA", venue: "FRAA", authority: "DE");
        await SeedFirds(options, "DE0005495626", mic: "XETB", venue: "MUNB", authority: "DE");
        await SeedFirds(options, "LU2818110020", mic: "XETA", venue: "XETA", authority: "LV");
        await SeedFirds(options, "ATFREQUENT09", mic: "XETA", venue: "WBAH", authority: "AT");
        await SeedFirds(options, "AT000000STR1", mic: "XETB", venue: "FRAB", authority: "DE");
        var rows = new[]
        {
            Row("DE0007164600", "SAP", "XETR", "XFRA"),
            Row("DE0005495626", "GME", "XETR", "FRAB"),
            Row("LU2818110020", "ELV", "XETR"),
            Row("ATFREQUENT09", "FQT", "XETR", "XFRA"),
            Row("AT000000STR1", "XD4", "XETR", "XWBO"),
        };
        var harness = Build(options, "xetra", "xetra", rows);

        var result = await harness.Importer.Import(
            EquityMarketCatalog.TryGet("xetra"),
            CancellationToken.None
        );

        result.Error.Should().BeNull();
        result.Listings.Should().Be(5);
        result.Imported.Should().Be(3);
        result
            .Skipped.Should()
            .Be(
                2,
                "a home FIRDS places in Austria and a Vienna-primary share are not Xetra's own listings"
            );
        result.Failed.Should().Be(0);
        harness.Source.Resolved.Should().Equal("DE0007164600", "DE0005495626", "LU2818110020");
        await harness
            .Identity.Received(1)
            .ImportListing(
                Arg.Is<EquityDirectoryListingInput>(input =>
                    input.Isin == "DE0007164600"
                    && input.Ticker == "SAP"
                    && input.Source == "xetra"
                    && input.MarketIdentifierCode == "XETR"
                    && input.MarketCountryCode == "DE"
                    && input.PayloadJson.Contains("\"StatedPrimaryMarketIdentifierCode\":\"XFRA\"")
                    && input.PayloadJson.Contains("\"RelevantTradingVenue\":\"FRAA\"")
                ),
                Arg.Any<CancellationToken>()
            );
    }

    // A Slovenian company's lines on Xetra and Paris: Slovenia is in no catalog market, FIRDS files the share's relevant
    // venue in Ljubljana, and the directory states Ljubljana as its primary market.
    private const string SlovenianIsin = "SI0031102120";
    private static readonly EquityMarket Xetra = EquityMarketCatalog.TryGet("xetra");

    private static async Task SeedSlovenianLines(
        DbContextOptions<EquiblesFinancialDbContext> options,
        bool? requestedOnXetra = true,
        bool? requestedInParis = null
    )
    {
        await SeedFullImport(options);
        await SeedFirds(
            options,
            SlovenianIsin,
            "XETA",
            "XLJU",
            authority: "SI",
            issuerRequested: requestedOnXetra
        );
        await SeedFirds(
            options,
            SlovenianIsin,
            "XPAR",
            "XLJU",
            authority: "SI",
            issuerRequested: requestedInParis
        );
    }

    private static EquityMarketDirectoryRow SlovenianRow(string mic = "XETR") =>
        Row(SlovenianIsin, "KRKG", mic, mic == "XETR" ? "XLJU" : null);

    // An active listing of a security of this ISIN under an issuer with this LEI, as another pass stored it.
    private static async Task SeedListing(
        DbContextOptions<EquiblesFinancialDbContext> options,
        string isin,
        string mic,
        string country,
        string lei = Lei
    )
    {
        using var context = NewContext(options);
        var issuer = new EquityIssuer { Name = isin, LegalEntityIdentifier = lei };
        var security = new EquitySecurity { Issuer = issuer, Isin = isin };
        issuer.Securities.Add(security);
        security.Listings.Add(
            new EquityListing
            {
                Security = security,
                Ticker = "KRKG",
                MarketIdentifierCode = mic,
                MarketCountryCode = country,
                IdentityState = EquityIdentityState.Verified,
                IsDirectoryListed = true,
            }
        );
        context.Add(issuer);
        await context.SaveChangesAsync();
    }

    [Fact]
    public async Task ALineTheCompanyRequestedWhereItIsHeldNowhere_IsAdmittedAsItsListingOnTheMarket()
    {
        var options = NewDbOptions();
        await SeedSlovenianLines(options);
        var harness = Build(options, "xetra", "xetra", [SlovenianRow()]);

        var result = await harness.Importer.Import(Xetra, CancellationToken.None);

        result.Error.Should().BeNull();
        result.Imported.Should().Be(1);
        result.Requested.Should().Be(1);
        result.Skipped.Should().Be(0);
        harness.Source.Resolved.Should().Equal(SlovenianIsin);
        await harness
            .Identity.Received(1)
            .ImportListing(
                Arg.Is<EquityDirectoryListingInput>(input =>
                    input.Isin == SlovenianIsin
                    && input.MarketIdentifierCode == "XETR"
                    && input.MarketCountryCode == "DE"
                    && input.LegalEntityIdentifier == Lei
                    && !input.HomeListing
                ),
                Arg.Any<CancellationToken>()
            );
        // The snapshot carries the row like any other, so a directory that stops listing it withdraws it.
        await harness
            .Snapshots.Received(1)
            .Reconcile(
                Arg.Is<EquityDirectorySnapshotInput>(input =>
                    input.Listings.Any(key =>
                        key.Isin == SlovenianIsin && key.MarketIdentifierCode == "XETR"
                    )
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task ALineTheCompanyNeverRequested_StaysRefused(bool? requested)
    {
        var options = NewDbOptions();
        await SeedSlovenianLines(options, requestedOnXetra: requested);
        var harness = Build(options, "xetra", "xetra", [SlovenianRow()]);

        var result = await harness.Importer.Import(Xetra, CancellationToken.None);

        result.Skipped.Should().Be(1);
        result.Requested.Should().Be(0);
        harness.Source.Resolved.Should().BeEmpty();
    }

    // The share joins as one more listing and never as the home, whether its other market states a venue code or is the
    // US directory, which states none.
    [Theory]
    [InlineData("XLJU", "SI")]
    [InlineData(null, "US")]
    public async Task ARequestedLineOfAShareHeldOnAnotherMarket_IsAdmittedBesideIt(
        string mic,
        string country
    )
    {
        var options = NewDbOptions();
        await SeedSlovenianLines(options);
        await SeedListing(options, SlovenianIsin, mic, country);
        var harness = Build(options, "xetra", "xetra", [SlovenianRow()]);

        var result = await harness.Importer.Import(Xetra, CancellationToken.None);

        (result.Imported, result.Requested, result.Skipped).Should().Be((1, 1, 0));
        await harness
            .Identity.Received(1)
            .ImportListing(
                Arg.Is<EquityDirectoryListingInput>(input =>
                    input.Isin == SlovenianIsin
                    && input.MarketIdentifierCode == "XETR"
                    && !input.HomeListing
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task ALineTheCompanyNeverRequestedOfAShareHeldOnAnotherMarket_StaysRefusedOffTheSecondLineList()
    {
        var options = NewDbOptions();
        await SeedSlovenianLines(options, requestedOnXetra: false);
        await SeedListing(options, SlovenianIsin, "XLJU", "SI");
        var harness = Build(options, "xetra", "xetra", [SlovenianRow()]);

        var result = await harness.Importer.Import(
            Xetra with
            {
                SecondLineCodes = [],
            },
            CancellationToken.None
        );

        (result.Imported, result.Requested, result.Skipped).Should().Be((0, 0, 1));
        harness.Source.Resolved.Should().BeEmpty();
    }

    // The write names the security it may join, so it never opens another, and the line never arrives as the home.
    [Fact]
    public async Task ALineTheCompanyNeverRequestedOfAShareHeldOnAnotherMarket_JoinsItAsASecondLine()
    {
        var options = NewDbOptions();
        await SeedSlovenianLines(options, requestedOnXetra: false);
        await SeedListing(options, SlovenianIsin, "XLJU", "SI");
        Guid held;
        using (var context = NewContext(options))
            held = (await context.Set<EquitySecurity>().SingleAsync()).Id;
        var harness = Build(options, "xetra", "xetra", [SlovenianRow()]);

        var result = await harness.Importer.Import(Xetra, CancellationToken.None);

        (result.Imported, result.SecondLines, result.Requested, result.Skipped)
            .Should()
            .Be((1, 1, 0, 0));
        await harness
            .Identity.Received(1)
            .ImportListing(
                Arg.Is<EquityDirectoryListingInput>(input =>
                    input.SecondLine
                    && input.ProvenSecurityId == held
                    && !input.HomeListing
                    && input.SecurityType == null
                    && input.MarketIdentifierCode == "XETR"
                ),
                Arg.Any<CancellationToken>()
            );
        await harness
            .Snapshots.Received(1)
            .Reconcile(
                Arg.Is<EquityDirectorySnapshotInput>(input =>
                    input.SecondLineMarketIdentifierCodes.SequenceEqual(new[] { "XETR" })
                ),
                Arg.Any<CancellationToken>()
            );
    }

    // Euronext Milan, 2026-12-26. Each row links to itself, so the source defers to FIRDS for its home.
    [Fact]
    public async Task MilanSecondLine_AdmitsBgemAndRefusesEtlxAndAfterHours()
    {
        const string isin = "US88554D2053";
        const string lei = "5493003HHDOCCW4OP744";
        var milan = EquityMarketCatalog.TryGet("euronext-milan");
        var options = NewDbOptions();
        await SeedFullImport(options);
        await SeedListing(options, isin, "FRAB", "DE", lei);
        foreach (var mic in new[] { "BGEM", "ETLX" })
            await SeedFirds(
                options,
                isin,
                mic,
                "FRAB",
                authority: "DE",
                issuerRequested: false,
                lei: lei,
                currency: "USD"
            );
        var harness = Build(
            options,
            "euronext",
            milan.Code,
            [Row(isin, "4DDD", "ETLX"), Row(isin, "1DDD", "BGEM"), Row(isin, "2DDD", "MTAH")]
        );
        harness
            .Gleif.GetIssuerForIsin(isin, Arg.Any<CancellationToken>())
            .Returns(Issuer(isin, lei));

        var result = await harness.Importer.Import(milan, CancellationToken.None);

        (result.Imported, result.SecondLines, result.Skipped).Should().Be((1, 1, 2));
        var input = harness
            .Identity.ReceivedCalls()
            .SelectMany(call => call.GetArguments())
            .OfType<EquityDirectoryListingInput>()
            .Should()
            .ContainSingle()
            .Subject;
        (input.MarketIdentifierCode, input.Ticker, input.TradingCurrency)
            .Should()
            .Be(("BGEM", "1DDD", "EUR"));
        var evidence = JsonNode.Parse(input.PayloadJson)["Firds"];
        evidence["Mic"].GetValue<string>().Should().Be("BGEM");
        evidence["Currency"].GetValue<string>().Should().Be("USD");
    }

    [Fact]
    public async Task SeveralRegisteredSecondLineSegments_UseEachSegmentsOwnRegisterEvidence()
    {
        const string isin = "US88554D2053";
        const string lei = "5493003HHDOCCW4OP744";
        var market = EquityMarketCatalog.TryGet("euronext-milan") with
        {
            SecondLineCodes = ["BGEM", "ETLX"],
        };
        var options = NewDbOptions();
        await SeedFullImport(options);
        await SeedListing(options, isin, "FRAB", "DE", lei);
        foreach (var mic in new[] { "BGEM", "ETLX" })
            await SeedFirds(
                options,
                isin,
                mic,
                "FRAB",
                authority: "DE",
                issuerRequested: false,
                lei: lei,
                currency: "USD"
            );
        var harness = Build(
            options,
            "euronext",
            market.Code,
            [Row(isin, "4DDD", "ETLX"), Row(isin, "1DDD", "BGEM"), Row(isin, "2DDD", "MTAH")]
        );
        harness
            .Gleif.GetIssuerForIsin(isin, Arg.Any<CancellationToken>())
            .Returns(Issuer(isin, lei));

        var result = await harness.Importer.Import(market, CancellationToken.None);

        (result.Imported, result.SecondLines, result.Skipped).Should().Be((2, 2, 1));
        var inputs = harness
            .Identity.ReceivedCalls()
            .SelectMany(call => call.GetArguments())
            .OfType<EquityDirectoryListingInput>()
            .ToList();
        inputs
            .Select(input => (input.MarketIdentifierCode, input.Ticker, input.TradingCurrency))
            .Should()
            .BeEquivalentTo([("ETLX", "4DDD", "EUR"), ("BGEM", "1DDD", "EUR")]);
        foreach (var input in inputs)
        {
            var evidence = JsonNode.Parse(input.PayloadJson)["Firds"];
            evidence["Mic"].GetValue<string>().Should().Be(input.MarketIdentifierCode);
            evidence["Currency"].GetValue<string>().Should().Be("USD");
        }
    }

    [Fact]
    public async Task MilanSecondLine_WithoutAPriceCurrency_NeverUsesTheRegisterDenomination()
    {
        const string isin = "SE0000379190";
        var milan = EquityMarketCatalog.TryGet("euronext-milan");
        var options = NewDbOptions();
        await SeedFullImport(options);
        await SeedListing(options, isin, "XSTO", "SE");
        await SeedFirds(
            options,
            isin,
            "BGEM",
            "XSTO",
            authority: "SE",
            issuerRequested: false,
            currency: "SEK"
        );
        var row = Row(isin, "1CAST", "BGEM");
        row.ReportedCurrency = "";
        var harness = Build(options, "euronext", milan.Code, [row]);

        var result = await harness.Importer.Import(milan, CancellationToken.None);

        (result.SecondLines, result.Skipped, result.Failed).Should().Be((0, 1, 0));
        harness.Source.Resolved.Should().BeEmpty();
    }

    private const string OtherLei = "HWUPKR0MPOU8FGXBT394";

    // The company's LEI is never a second line's to write: a different one in the register or in GLEIF refuses the row.
    [Fact]
    public async Task ASecondLineWhoseIssuerIsNotTheCompanyHoldingTheShare_IsRefused()
    {
        var byRegister = NewDbOptions();
        await SeedSlovenianLines(byRegister, requestedOnXetra: false);
        await SeedListing(byRegister, SlovenianIsin, "XLJU", "SI", lei: OtherLei);
        var register = Build(byRegister, "xetra", "xetra", [SlovenianRow()]);

        var refused = await register.Importer.Import(Xetra, CancellationToken.None);

        (refused.Imported, refused.SecondLines, refused.Skipped).Should().Be((0, 0, 1));
        register.Source.Resolved.Should().BeEmpty();

        var byGleif = NewDbOptions();
        await SeedSlovenianLines(byGleif, requestedOnXetra: false);
        await SeedListing(byGleif, SlovenianIsin, "XLJU", "SI");
        var gleif = Build(byGleif, "xetra", "xetra", [SlovenianRow()]);
        gleif
            .Gleif.GetIssuerForIsin(SlovenianIsin, Arg.Any<CancellationToken>())
            .Returns(Issuer(SlovenianIsin, OtherLei));

        (await gleif.Importer.Import(Xetra, CancellationToken.None)).Failed.Should().Be(1);
        await gleif
            .Identity.DidNotReceive()
            .ImportListing(Arg.Any<EquityDirectoryListingInput>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NewSecondLines_BeyondThePassLimit_WaitForTheNextPass()
    {
        var options = NewDbOptions();
        await SeedFullImport(options);
        string[] isins = [SlovenianIsin, "SI0031102153", "SI0021117344"];
        foreach (var isin in isins)
        {
            await SeedFirds(options, isin, "XETB", "XLJU", authority: "SI", issuerRequested: false);
            await SeedListing(options, isin, "XLJU", "SI");
        }
        var harness = Build(
            options,
            "xetra",
            "xetra",
            [.. isins.Select((isin, index) => Row(isin, "SI" + index, "XETR", "XLJU"))]
        );
        harness.Importer.MaxNewSecondLinesPerPass = 2;

        var result = await harness.Importer.Import(Xetra, CancellationToken.None);

        (result.Imported, result.SecondLines, result.Deferred, result.Skipped)
            .Should()
            .Be((2, 2, 1, 1));
        harness.Source.Resolved.Should().Equal(isins.Take(2));
    }

    [Fact]
    public async Task ARequestedLineOfAnIssuerHeldUnderAnotherSecurity_IsRefused()
    {
        var options = NewDbOptions();
        await SeedSlovenianLines(options);
        await SeedListing(options, "SI0031102153", "XLJU", "SI");
        var harness = Build(options, "xetra", "xetra", [SlovenianRow()]);

        var result = await harness.Importer.Import(Xetra, CancellationToken.None);

        result.Skipped.Should().Be(1);
        result.Requested.Should().Be(0);
        harness.Source.Resolved.Should().BeEmpty();
    }

    // A Swiss listing states its ISIN, so the line on Xetra joins the same security: holding the company in Zurich, by
    // the share or by its issuer's other share, never refuses a line the company requested.
    [Theory]
    [InlineData(SlovenianIsin)]
    [InlineData("SI0031102153")]
    public async Task ARequestedLineOfACompanyHeldInSwitzerland_IsStillAdmitted(string heldIsin)
    {
        var options = NewDbOptions();
        await SeedSlovenianLines(options);
        await SeedListing(options, heldIsin, "XSWX", "CH");
        var harness = Build(options, "xetra", "xetra", [SlovenianRow()]);

        var result = await harness.Importer.Import(Xetra, CancellationToken.None);

        result.Requested.Should().Be(1);
        result.Imported.Should().Be(1);
        result.Skipped.Should().Be(0);
    }

    [Fact]
    public async Task AnAdmittedRequestedLine_ReadsAsCurrentOnTheNextPass()
    {
        var options = NewDbOptions();
        await SeedSlovenianLines(options);
        var row = SlovenianRow();
        await SeedVerifiedListing(options, row, DateTime.UtcNow.AddDays(-10), source: "xetra");
        var harness = Build(options, "xetra", "xetra", [row]);

        var result = await harness.Importer.Import(Xetra, CancellationToken.None);

        result.Current.Should().Be(1, "the row's own listing never counts as held elsewhere");
        result.Requested.Should().Be(1);
        result.Skipped.Should().Be(0);
        result.Imported.Should().Be(0);
        harness.Source.Resolved.Should().BeEmpty();
    }

    [Fact]
    public async Task TwoMarketsWithARequestedLineOfOneUnheldCompany_BothListTheShare()
    {
        var options = NewDbOptions();
        await SeedSlovenianLines(options, requestedOnXetra: true, requestedInParis: true);
        var xetra = Build(options, "xetra", "xetra", [SlovenianRow()]);
        // The identity write the mocked importer stands in for: the admitted row becomes an active Xetra listing.
        xetra
            .Identity.ImportListing(
                Arg.Any<EquityDirectoryListingInput>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async _ =>
            {
                await SeedListing(options, SlovenianIsin, "XETR", "DE");
                return Guid.NewGuid();
            });
        var paris = Build(options, SlovenianRow("XPAR"));

        var first = await xetra.Importer.Import(Xetra, CancellationToken.None);
        var second = await paris.Importer.Import(Paris, CancellationToken.None);
        var again = await xetra.Importer.Import(Xetra, CancellationToken.None);

        first.Requested.Should().Be(1);
        first.Imported.Should().Be(1);
        second.Requested.Should().Be(1, "Xetra holds the same share by now");
        second.Imported.Should().Be(1);
        again.Requested.Should().Be(1, "the first market's own listing never refuses its row");
        again.Skipped.Should().Be(0);
    }

    [Fact]
    public async Task AHomeMarketListingTheShareLater_TakesTheHomeRowAndTheRequestedOneWaitsForIt()
    {
        var options = NewDbOptions();
        await SeedFullImport(options);
        // The share's home joins the catalog: the register names a Paris venue as relevant, so Paris homes it.
        await SeedFirds(options, SlovenianIsin, "XETA", "XPAR", issuerRequested: true);
        await SeedFirds(options, SlovenianIsin, "XPAR", "XPAR", issuerRequested: true);
        var row = SlovenianRow();
        await SeedVerifiedListing(options, row, DateTime.UtcNow.AddDays(-10), source: "xetra");
        var xetra = Build(options, "xetra", "xetra", [row]);
        var paris = Build(options, SlovenianRow("XPAR"));

        var home = await paris.Importer.Import(Paris, CancellationToken.None);
        var secondary = await xetra.Importer.Import(Xetra, CancellationToken.None);

        home.Imported.Should().Be(1);
        home.Requested.Should().Be(0, "Paris holds the share as its home");
        await paris
            .Identity.Received(1)
            .ImportListing(
                Arg.Is<EquityDirectoryListingInput>(input =>
                    input.Isin == SlovenianIsin && input.HomeListing
                ),
                Arg.Any<CancellationToken>()
            );
        secondary.Requested.Should().Be(0);
        secondary
            .Skipped.Should()
            .Be(1, "another catalog market homes the share and its line is not held yet");
        // The stored Xetra line stays: only the directory dropping the row withdraws it.
        await xetra
            .Snapshots.Received(1)
            .Reconcile(
                Arg.Is<EquityDirectorySnapshotInput>(input =>
                    input.Listings.Any(key => key.Isin == SlovenianIsin)
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task AMarketWithoutAServingSource_IsRefusedLoudly()
    {
        var options = NewDbOptions();
        var harness = Build(options);
        var import = () =>
            harness.Importer.Import(EquityMarketCatalog.TryGet("xetra"), CancellationToken.None);
        await import.Should().ThrowAsync<InvalidOperationException>();
    }

    // The share fake read as a product list, so one fixture serves either pass.
    internal sealed class FakeProductSource(FakeSource inner)
        : IExchangeTradedProductDirectorySource
    {
        public string SourceKey => inner.SourceKey;

        public bool Supports(EquityMarket market) => inner.Supports(market);

        public Task<EquityMarketDirectorySnapshot> CaptureProducts(
            EquityMarket market,
            CancellationToken cancellationToken
        ) => inner.Capture(market, cancellationToken);

        public Task<EquityMarketDirectoryProduct> Resolve(
            EquityMarket market,
            EquityMarketDirectoryRow row,
            FirdsInstrumentRecord firds,
            CancellationToken cancellationToken
        ) => inner.Resolve(market, row, firds, cancellationToken);
    }

    internal sealed class FakeSource(
        IReadOnlyList<EquityMarketDirectoryRow> rows,
        string sourceKey = "euronext",
        string marketCode = "euronext-paris"
    ) : IEquityMarketDirectorySource
    {
        public const string DirectoryUrl =
            "https://live.euronext.com/en/markets/paris/equities/list";

        public int Captures { get; private set; }
        public List<string> Resolved { get; } = [];

        public string SourceKey => sourceKey;

        public bool Supports(EquityMarket market) => market.Code == marketCode;

        public Task<EquityMarketDirectorySnapshot> Capture(
            EquityMarket market,
            CancellationToken cancellationToken
        )
        {
            Captures++;
            return Task.FromResult(
                new EquityMarketDirectorySnapshot
                {
                    EvidenceSource = "fake-" + sourceKey + "-directory-v1",
                    SourceUrl = new Uri(DirectoryUrl),
                    CapturedAt = DateTime.UtcNow,
                    PayloadJson = "{\"rows\":" + rows.Count + "}",
                    Rows = rows.ToList(),
                }
            );
        }

        public Task<EquityMarketDirectoryProduct> Resolve(
            EquityMarket market,
            EquityMarketDirectoryRow row,
            FirdsInstrumentRecord firds,
            CancellationToken cancellationToken
        )
        {
            Resolved.Add(row.Isin);
            return Task.FromResult(
                new EquityMarketDirectoryProduct
                {
                    SourceIssuerIdentifier = "issuer-" + row.Isin,
                    Name = row.Name,
                    SourceUrl = row.SourceUrl,
                    ReportedCurrency = row.ReportedCurrency,
                    Evidence = new { row.Isin },
                }
            );
        }
    }
}
