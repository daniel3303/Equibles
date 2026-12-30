using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Repositories;
using Equibles.TestSupport;
using FluentAssertions;
using Xunit;

namespace Equibles.IntegrationTests.Prices;

[Collection(ParadeDbCollection.Name)]
public class StoredStockPriceProviderPostgresTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task GetClosingPrices_RenamedSecondaryLine_MatchesHistoricalSourceTickerOnly()
    {
        var issuer = EquityIssuerSeed.Create(
            Ticker: "PRMA",
            Name: "Renamed Secondary Corp",
            SecondaryTickers: ["OLD"]
        );
        var historicalDate = new DateOnly(2026, 3, 10);
        var renamedDate = new DateOnly(2026, 4, 10);

        await using (var db = fixture.CreateDbContext())
        {
            db.Add(issuer);
            var primary = NativeListingSeed.ForStock(db, issuer);
            var secondary = NativeListingSeed.ForStock(db, issuer, "OLD");
            secondary.Ticker = "NEW";

            db.AddRange(
                CreateBar(primary, "PRMA", historicalDate, 100m),
                CreateBar(secondary, "OLD", historicalDate, 42m),
                CreateBar(secondary, "NEW", renamedDate, 84m)
            );
            await db.SaveChangesAsync();
        }

        await using var context = fixture.CreateDbContext();
        var provider = new StoredStockPriceProvider(context);

        var onHistoricalDate = await provider.GetClosingPrices([
            (issuer.Id, "OLD", historicalDate),
            (issuer.Id, "NEW", historicalDate),
        ]);

        onHistoricalDate.Should().ContainSingle();
        onHistoricalDate[(issuer.Id, "OLD", historicalDate)].Should().Be(42m);
        onHistoricalDate.Should().NotContainKey((issuer.Id, "NEW", historicalDate));

        var onRenamedDate = await provider.GetClosingPrices([
            (issuer.Id, "OLD", renamedDate),
            (issuer.Id, "NEW", renamedDate),
        ]);

        onRenamedDate.Should().ContainSingle();
        onRenamedDate[(issuer.Id, "NEW", renamedDate)].Should().Be(84m);
        onRenamedDate.Should().NotContainKey((issuer.Id, "OLD", renamedDate));
    }

    [Fact]
    public async Task GetClosingPrices_RenamedPrimaryLine_PreservesSourceTickerMatchingBehavior()
    {
        var issuer = EquityIssuerSeed.Create(Ticker: "OLDP", Name: "Renamed Primary Corp");
        var oldDate = new DateOnly(2026, 3, 10);
        var newDate = new DateOnly(2026, 3, 14);

        await using (var db = fixture.CreateDbContext())
        {
            db.Add(issuer);
            var primary = NativeListingSeed.ForStock(db, issuer);
            primary.Ticker = "NEWP";

            db.AddRange(
                CreateBar(primary, "OLDP", oldDate, 111m),
                CreateBar(primary, "NEWP", newDate, 222m)
            );
            await db.SaveChangesAsync();
        }

        await using var context = fixture.CreateDbContext();
        var provider = new StoredStockPriceProvider(context);

        // On oldDate, the only bar on the main line has SourceTicker "OLDP", which differs from
        // the current PrimaryTicker "NEWP": null primary key stays absent while "OLDP" resolves.
        var beforeRenameBar = await provider.GetClosingPrices([
            (issuer.Id, null, oldDate),
            (issuer.Id, "OLDP", oldDate),
        ]);

        beforeRenameBar.Should().ContainSingle();
        beforeRenameBar[(issuer.Id, "OLDP", oldDate)].Should().Be(111m);
        beforeRenameBar.Should().NotContainKey((issuer.Id, null, oldDate));

        // On newDate, the "NEWP" bar matches PrimaryTicker (keyed as null) while "OLDP" remains
        // within the 7-day lookback under its own SourceTicker.
        var afterRenameBar = await provider.GetClosingPrices([
            (issuer.Id, null, newDate),
            (issuer.Id, "OLDP", newDate),
        ]);

        afterRenameBar.Should().HaveCount(2);
        afterRenameBar[(issuer.Id, null, newDate)].Should().Be(222m);
        afterRenameBar[(issuer.Id, "OLDP", newDate)].Should().Be(111m);
    }

    [Fact]
    public async Task GetClosingPrices_DuplicateUsTickerWithMainLine_KeepsMainLineAndExcludesDuplicateSecondary()
    {
        var issuer = EquityIssuerSeed.Create(Ticker: "DUP", Name: "Duplicate With Main Corp");
        var date = new DateOnly(2026, 3, 15);

        await using (var db = fixture.CreateDbContext())
        {
            db.Add(issuer);
            var main = NativeListingSeed.ForStock(db, issuer);
            var duplicateSecondary = AddListing(issuer, "DUP", marketCountryCode: "US");

            db.AddRange(
                CreateBar(main, "DUP", date, 100m),
                CreateBar(duplicateSecondary, "DUP-HIST", date, 999m)
            );
            await db.SaveChangesAsync();
        }

        await using var context = fixture.CreateDbContext();
        var provider = new StoredStockPriceProvider(context);

        var result = await provider.GetClosingPrices([
            (issuer.Id, null, date),
            (issuer.Id, "DUP-HIST", date),
        ]);

        result.Should().ContainSingle();
        result[(issuer.Id, null, date)].Should().Be(100m);
        result.Should().NotContainKey((issuer.Id, "DUP-HIST", date));
    }

    [Fact]
    public async Task GetClosingPrices_DuplicateUsTickerWithoutMainLine_ExcludesDuplicateSecondaries()
    {
        var issuerWithMain = EquityIssuerSeed.Create(
            Ticker: "MAIN",
            Name: "Issuer With Main And Duplicate Secondaries"
        );
        var issuerWithoutPresentation = new EquityIssuer
        {
            Id = Guid.NewGuid(),
            Name = "Issuer Without Presentation",
        };
        var date = new DateOnly(2026, 3, 15);

        await using (var db = fixture.CreateDbContext())
        {
            db.AddRange(issuerWithMain, issuerWithoutPresentation);
            var mainLine = NativeListingSeed.ForStock(db, issuerWithMain);
            var dupSecA = AddListing(issuerWithMain, "TWIN", marketCountryCode: "US");
            var dupSecB = AddListing(issuerWithMain, "TWIN", marketCountryCode: "US");

            var orphanDupA = AddListing(issuerWithoutPresentation, "ORPH", marketCountryCode: "US");
            var orphanDupB = AddListing(issuerWithoutPresentation, "ORPH", marketCountryCode: "US");
            var orphanUnique = AddListing(
                issuerWithoutPresentation,
                "UNIQ",
                marketCountryCode: "US"
            );

            db.AddRange(
                CreateBar(mainLine, "MAIN", date, 150m),
                CreateBar(dupSecA, "TWIN", date, 50m),
                CreateBar(dupSecB, "TWIN", date, 60m),
                CreateBar(orphanDupA, "ORPH", date, 10m),
                CreateBar(orphanDupB, "ORPH", date, 20m),
                CreateBar(orphanUnique, "UNIQ", date, 77m)
            );
            await db.SaveChangesAsync();
        }

        await using var context = fixture.CreateDbContext();
        var provider = new StoredStockPriceProvider(context);

        var result = await provider.GetClosingPrices([
            (issuerWithMain.Id, null, date),
            (issuerWithMain.Id, "TWIN", date),
            (issuerWithoutPresentation.Id, "ORPH", date),
            (issuerWithoutPresentation.Id, "UNIQ", date),
        ]);

        result.Should().HaveCount(2);
        result[(issuerWithMain.Id, null, date)].Should().Be(150m);
        result[(issuerWithoutPresentation.Id, "UNIQ", date)].Should().Be(77m);
        result.Should().NotContainKey((issuerWithMain.Id, "TWIN", date));
        result.Should().NotContainKey((issuerWithoutPresentation.Id, "ORPH", date));
    }

    [Fact]
    public async Task GetClosingPrices_ForeignListingSharingTicker_DoesNotExcludeUniqueUsSecondary()
    {
        var issuer = EquityIssuerSeed.Create(
            Ticker: "USMN",
            Name: "Dual Listed Corp",
            SecondaryTickers: ["SHR"]
        );
        var date = new DateOnly(2026, 3, 15);

        await using (var db = fixture.CreateDbContext())
        {
            db.Add(issuer);
            var usSecondary = NativeListingSeed.ForStock(db, issuer, "SHR");
            var foreignSameTicker = AddListing(
                issuer,
                "SHR",
                marketCountryCode: "GB",
                marketIdentifierCode: "XLON"
            );

            db.AddRange(
                CreateBar(usSecondary, "SHR", date, 88m),
                CreateBar(foreignSameTicker, "SHR", date, 999m)
            );
            await db.SaveChangesAsync();
        }

        await using var context = fixture.CreateDbContext();
        var provider = new StoredStockPriceProvider(context);

        var result = await provider.GetClosingPrices([(issuer.Id, "SHR", date)]);

        result.Should().ContainSingle();
        result[(issuer.Id, "SHR", date)].Should().Be(88m);
    }

    [Fact]
    public async Task GetClosingPrices_StoodInUsMainBehindForeignPresentation_UsesStoodInUsLine()
    {
        var issuer = EquityIssuerSeed.Create(Ticker: "USAD", Name: "Cross Border Corp");
        var date = new DateOnly(2026, 3, 15);

        await using (var db = fixture.CreateDbContext())
        {
            var usMain = issuer.Presentation.Listing;
            var foreignHome = EquityIssuerSeed.PresentAtHome(
                issuer,
                "HOME",
                country: "CA",
                marketCode: "XTSE",
                currency: "CAD"
            );
            db.Add(issuer);

            db.AddRange(
                CreateBar(usMain, "USAD", date, 55m),
                CreateBar(foreignHome, "HOME", date, 75m)
            );
            await db.SaveChangesAsync();
        }

        await using var context = fixture.CreateDbContext();
        var provider = new StoredStockPriceProvider(context);

        var result = await provider.GetClosingPrices([(issuer.Id, null, date)]);

        result.Should().ContainSingle();
        result[(issuer.Id, null, date)].Should().Be(55m);
    }

    [Fact]
    public async Task GetClosingPrices_InactiveUsListings_IncludedInHistoricalLookupAndDuplicateCheck()
    {
        var issuerRetired = EquityIssuerSeed.Create(
            Ticker: "ACTA",
            Name: "Retired Secondary Corp",
            SecondaryTickers: ["RETA"]
        );
        var issuerDuplicate = EquityIssuerSeed.Create(
            Ticker: "ACTB",
            Name: "Active Plus Inactive Duplicate Corp",
            SecondaryTickers: ["DUPI"]
        );
        var date = new DateOnly(2026, 3, 15);

        await using (var db = fixture.CreateDbContext())
        {
            db.AddRange(issuerRetired, issuerDuplicate);
            var retiredSecondary = NativeListingSeed.ForStock(db, issuerRetired, "RETA");
            retiredSecondary.Active = false;
            retiredSecondary.DelistedOn = new DateOnly(2026, 4, 1);

            var activeDup = NativeListingSeed.ForStock(db, issuerDuplicate, "DUPI");
            var inactiveDup = AddListing(
                issuerDuplicate,
                "DUPI",
                marketCountryCode: "US",
                active: false
            );

            db.AddRange(
                CreateBar(retiredSecondary, "RETA", date, 33m),
                CreateBar(activeDup, "DUPI", date, 44m),
                CreateBar(inactiveDup, "DUPI", date, 55m)
            );
            await db.SaveChangesAsync();
        }

        await using var context = fixture.CreateDbContext();
        var provider = new StoredStockPriceProvider(context);

        var result = await provider.GetClosingPrices([
            (issuerRetired.Id, "RETA", date),
            (issuerDuplicate.Id, "DUPI", date),
        ]);

        result.Should().ContainSingle();
        result[(issuerRetired.Id, "RETA", date)].Should().Be(33m);
        result.Should().NotContainKey((issuerDuplicate.Id, "DUPI", date));
    }

    [Fact]
    public async Task GetClosingPrices_MixedCaseZeroVolumeLookbackAndMultiDateSecondaries_HandledAccurately()
    {
        var issuer = EquityIssuerSeed.Create(
            Ticker: "CLS-P",
            Name: "Multi Class Corp",
            SecondaryTickers: ["CLS-A", "CLS-B"]
        );
        var zeroVolumeOnlyIssuer = EquityIssuerSeed.Create(
            Ticker: "ZERO",
            Name: "Zero Volume Corp"
        );
        var boundaryIssuer = EquityIssuerSeed.Create(Ticker: "BDRY", Name: "Boundary Corp");

        var date1 = new DateOnly(2026, 3, 10);
        var date2 = new DateOnly(2026, 3, 20);
        var date3 = new DateOnly(2026, 3, 30);

        await using (var db = fixture.CreateDbContext())
        {
            db.AddRange(issuer, zeroVolumeOnlyIssuer, boundaryIssuer);
            var primary = NativeListingSeed.ForStock(db, issuer);
            var classA = NativeListingSeed.ForStock(db, issuer, "CLS-A");
            var classB = NativeListingSeed.ForStock(db, issuer, "CLS-B");
            var zeroListing = NativeListingSeed.ForStock(db, zeroVolumeOnlyIssuer);
            var boundaryListing = NativeListingSeed.ForStock(db, boundaryIssuer);

            db.AddRange(
                // Date 1: zero-volume bar on exact date must fall back to earlier positive-volume bar.
                CreateBar(primary, "CLS-P", date1.AddDays(-1), 123m, volume: 100),
                CreateBar(primary, "CLS-P", date1, 999m, volume: 0),
                CreateBar(classA, "CLS-A", date1, 500m, volume: 100),
                // Date 2: classA and classB bars present; request asks mixed-case cls-a only.
                CreateBar(classA, "CLS-A", date2, 610m, volume: 200),
                CreateBar(classB, "CLS-B", date2, 710m, volume: 200),
                // Date 3: primary and classB requested.
                CreateBar(primary, "CLS-P", date3, 130m, volume: 300),
                CreateBar(classB, "CLS-B", date3, 720m, volume: 300),
                // Zero-volume-only issuer returns absent.
                CreateBar(zeroListing, "ZERO", date1, 45m, volume: 0),
                // Exact 7-day lookback boundary: -7 included on date2, -8 excluded on date3.
                CreateBar(boundaryListing, "BDRY", date2.AddDays(-7), 70m, volume: 100),
                CreateBar(boundaryListing, "BDRY", date3.AddDays(-8), 80m, volume: 100)
            );
            await db.SaveChangesAsync();
        }

        await using var context = fixture.CreateDbContext();
        var provider = new StoredStockPriceProvider(context);

        var result = await provider.GetClosingPrices([
            (issuer.Id, null, date1),
            (issuer.Id, "cls-a", date2),
            (issuer.Id, "Cls-A", date2),
            (issuer.Id, null, date3),
            (issuer.Id, "cls-b", date3),
            (zeroVolumeOnlyIssuer.Id, null, date1),
            (boundaryIssuer.Id, null, date2),
            (boundaryIssuer.Id, null, date3),
        ]);

        result.Should().HaveCount(6);
        result[(issuer.Id, null, date1)].Should().Be(123m);
        result[(issuer.Id, "cls-a", date2)].Should().Be(610m);
        result[(issuer.Id, "Cls-A", date2)].Should().Be(610m);
        result[(issuer.Id, null, date3)].Should().Be(130m);
        result[(issuer.Id, "cls-b", date3)].Should().Be(720m);
        result[(boundaryIssuer.Id, null, date2)].Should().Be(70m);
        result.Should().NotContainKey((zeroVolumeOnlyIssuer.Id, null, date1));
        result.Should().NotContainKey((boundaryIssuer.Id, null, date3));
    }

    private static EquityListing AddListing(
        EquityIssuer issuer,
        string ticker,
        string marketCountryCode,
        string marketIdentifierCode = null,
        bool active = true
    )
    {
        var security = new EquitySecurity { Issuer = issuer, EquityIssuerId = issuer.Id };
        var listing = new EquityListing
        {
            Security = security,
            EquitySecurityId = security.Id,
            Ticker = ticker,
            MarketCountryCode = marketCountryCode,
            MarketIdentifierCode = marketIdentifierCode,
            Active = active,
        };
        security.Listings.Add(listing);
        issuer.Securities.Add(security);
        return listing;
    }

    private static EquityDailyStockPrice CreateBar(
        EquityListing listing,
        string sourceTicker,
        DateOnly date,
        decimal close,
        long volume = 1_000
    ) =>
        new()
        {
            Listing = listing,
            SourceTicker = sourceTicker,
            Date = date,
            Open = close,
            High = close,
            Low = close,
            Close = close,
            AdjustedClose = close,
            Volume = volume,
        };
}
