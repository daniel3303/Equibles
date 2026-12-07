using System.Reflection;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using FluentAssertions;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// A holding-company reorganization moves a ticker to a new CIK that filed a successor-issuer
/// report. The sync continues the existing issuer under that CIK with the predecessor CIK
/// attached, instead of retiring the issuer and creating an empty one, and an issuer whose own
/// listing was withdrawn no longer counts as holding its ticker.
/// </summary>
public class CompanySyncServiceSuccessorAdoptionTests
{
    private const string PredecessorCik = "1593538";
    private const string SuccessorCik = "2152623";
    private const string Ticker = "NAVI";
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    private static EquiblesFinancialDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .EnableServiceProviderCaching(false)
            .Options;
        var db = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[] { new CommonStocksModuleConfiguration() }
        );
        db.Database.EnsureCreated();
        return db;
    }

    private static (CompanySyncService Sut, ISecEdgarClient Edgar, CapturingLogger Log) BuildSut()
    {
        var edgar = Substitute.For<ISecEdgarClient>();
        var log = new CapturingLogger();
        var sut = new CompanySyncService(
            Substitute.For<IServiceScopeFactory>(),
            edgar,
            Options.Create(new WorkerOptions()),
            log,
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            Substitute.For<IBus>()
        );
        return (sut, edgar, log);
    }

    // The sync's per-cycle state as BuildSyncState shapes it: feed-scoped stocks and CIKs, and the
    // active primary tickers over every row.
    private static object BuildState(
        EquiblesFinancialDbContext db,
        IReadOnlyList<EquityIssuer> stocks,
        params string[] secCiks
    )
    {
        var type = typeof(CompanySyncService).GetNestedType(
            "StockSyncState",
            BindingFlags.NonPublic
        );
        var state = Activator.CreateInstance(type);
        void Set(string name, object value) => type.GetProperty(name).SetValue(state, value);
        var feed = secCiks.Select(CikNormalizer.Canonicalize).ToHashSet(StringComparer.Ordinal);
        var inFeed = stocks
            .Where(stock => feed.Contains(CikNormalizer.Canonicalize(stock.Cik)))
            .ToList();
        var active = stocks
            .Where(stock =>
                stock.Presentation?.Listing is { MarketCountryCode: "US", Active: true }
            )
            .ToList();
        Set("SecCiks", feed);
        Set("ExistingStocks", inFeed);
        Set(
            "ExistingCiks",
            inFeed
                .Select(stock => CikNormalizer.Canonicalize(stock.Cik))
                .ToHashSet(StringComparer.Ordinal)
        );
        Set(
            "ExistingPrimaryTickers",
            active
                .Select(stock => stock.Presentation.Listing.Ticker)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
        );
        Set(
            "PrimaryTickerToStock",
            active.ToDictionary(
                stock => stock.Presentation.Listing.Ticker,
                stock => stock,
                StringComparer.OrdinalIgnoreCase
            )
        );
        Set("SecondaryCikToParent", new Dictionary<string, EquityIssuer>());
        Set("CommonStockRepository", new EquityIssuerRepository(db));
        Set(
            "CommonStockManager",
            new EquityIdentityManager(new EquityIssuerRepository(db), Substitute.For<IBus>())
        );
        Set("DbContext", db);
        return state;
    }

    private static T Get<T>(object state, string name) =>
        (T)state.GetType().GetProperty(name).GetValue(state);

    private static Task Invoke(
        CompanySyncService sut,
        string method,
        CompanyInfo company,
        object state
    ) =>
        (Task)
            typeof(CompanySyncService)
                .GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(sut, [company, Ticker, new List<string>(), state]);

    // The ticker ledger lists the issuer's CIK under the ticker until heldUntil (by default the previous
    // capture), as it does for a registrant SEC's directory just moved the ticker away from.
    private static async Task<EquityIssuer> Seed(
        EquiblesFinancialDbContext db,
        string cik,
        string name,
        bool active,
        DateOnly? heldUntil = null
    )
    {
        var seed = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: cik,
            Ticker: Ticker,
            Name: name,
            Active: active,
            Website: "https://www.example.com",
            SecondaryTickers: active ? ["JSM"] : null
        );
        seed.SecRegistrantProfileReadOn = Today;
        var lastObservedOn = heldUntil ?? Today.AddDays(-1);
        db.Add(seed);
        db.Add(
            new SecTickerDirectoryObservation
            {
                Cik = cik,
                Ticker = Ticker,
                Exchange = "Nasdaq",
                FirstObservedOn = lastObservedOn.AddDays(-30),
                LastObservedOn = lastObservedOn,
            }
        );
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return await new EquityIssuerRepository(db).GetAll().FirstAsync(stock => stock.Cik == cik);
    }

    private static CompanyMetadata Successor(SuccessorRegistration registration) =>
        new()
        {
            Cik = SuccessorCik,
            FilerCik = SuccessorCik,
            Name = "Navient Holdings, Inc.",
            EntityType = "other",
            SuccessorRegistration = registration,
        };

    private static SuccessorRegistration Report(DateOnly filedOn) =>
        new("8-K12B", filedOn, "0001193125-26-436899");

    private static CompanyInfo SuccessorCompany() =>
        new()
        {
            Cik = SuccessorCik,
            Name = "Navient Holdings, Inc.",
            Tickers = [Ticker],
        };

    private static async Task AssertContinuedUnderTheSuccessor(
        EquiblesFinancialDbContext db,
        EquityIssuer incumbent,
        object state
    )
    {
        var issuers = await new EquityIssuerRepository(db).GetAll().ToListAsync();
        var issuer = issuers.Should().ContainSingle().Subject;
        issuer.Id.Should().Be(incumbent.Id);
        issuer.Cik.Should().Be(SuccessorCik);
        issuer.SecondaryCiks.Should().Equal(PredecessorCik);
        issuer.Name.Should().Be(CompanyNameCasing.Normalize("Navient Holdings, Inc."));
        issuer.NameAliases.Should().Contain("Navient Corp");
        issuer.EntityType.Should().Be("other");
        issuer
            .SecRegistrantProfileReadOn.Should()
            .BeNull("the profile is re-read under the new CIK");
        issuer.Presentation.Listing.Ticker.Should().Be(Ticker);
        issuer.Presentation.Listing.Active.Should().BeTrue();
        issuer
            .Securities.SelectMany(security => security.Listings)
            .Single(listing => listing.Ticker == "JSM")
            .IsDirectoryListed.Should()
            .BeFalse("the successor's directory entry lists only the common stock");

        Get<Dictionary<string, EquityIssuer>>(state, "SecondaryCikToParent")
            .Should()
            .ContainKey(PredecessorCik)
            .WhoseValue.Id.Should()
            .Be(incumbent.Id);
        Get<HashSet<string>>(state, "ExistingCiks").Should().Contain(SuccessorCik);
        Get<Dictionary<string, EquityIssuer>>(state, "PrimaryTickerToStock")[Ticker]
            .Id.Should()
            .Be(incumbent.Id);
    }

    [Fact]
    public async Task ARecentSuccessorReport_ContinuesTheIncumbentUnderTheNewCik()
    {
        using var db = NewDb();
        var incumbent = await Seed(db, PredecessorCik, "Navient Corp", active: true);
        var (sut, edgar, log) = BuildSut();
        edgar.GetCompanyMetadata(SuccessorCik).Returns(Successor(Report(Today.AddDays(-3))));
        var state = BuildState(db, [incumbent], SuccessorCik);

        await Invoke(sut, "ReplaceObsoleteStock", SuccessorCompany(), state);

        log.Errors.Should().BeEmpty();
        await AssertContinuedUnderTheSuccessor(db, incumbent, state);
    }

    [Fact]
    public async Task ASuccessorReport_WithBothCiksInTheDirectory_StillContinuesTheIncumbent()
    {
        using var db = NewDb();
        var incumbent = await Seed(db, PredecessorCik, "Navient Corp", active: true);
        var (sut, edgar, log) = BuildSut();
        edgar.GetCompanyMetadata(SuccessorCik).Returns(Successor(Report(Today.AddDays(-3))));
        var state = BuildState(db, [incumbent], PredecessorCik, SuccessorCik);

        await Invoke(sut, "ReplaceObsoleteStock", SuccessorCompany(), state);

        log.Errors.Should().BeEmpty();
        log.Warnings.Should().BeEmpty("succession is not a parent/subsidiary collision");
        await AssertContinuedUnderTheSuccessor(db, incumbent, state);
    }

    // "lapsed": the incumbent's directory entry ended months ago, so a successor report by the new
    // holder of its ticker speaks of another company's reorganization.
    [Theory]
    [InlineData("none")]
    [InlineData("stale")]
    [InlineData("lapsed")]
    public async Task WithoutACurrentSuccessorReport_TheIncumbentIsRetiredAsBefore(string report)
    {
        using var db = NewDb();
        var incumbent = await Seed(
            db,
            PredecessorCik,
            "Navient Corp",
            active: true,
            heldUntil: report == "lapsed" ? Today.AddDays(-90) : null
        );
        var (sut, edgar, _) = BuildSut();
        edgar
            .GetCompanyMetadata(SuccessorCik)
            .Returns(
                Successor(
                    report switch
                    {
                        "stale" => Report(Today.AddDays(-200)),
                        "lapsed" => Report(Today.AddDays(-3)),
                        _ => null,
                    }
                )
            );
        var state = BuildState(db, [incumbent], SuccessorCik);

        await Invoke(sut, "ReplaceObsoleteStock", SuccessorCompany(), state);

        var issuers = await new EquityIssuerRepository(db).GetAll().ToListAsync();
        issuers.Should().HaveCount(2);
        var retired = issuers.Single(issuer => issuer.Id == incumbent.Id);
        retired.Cik.Should().Be(PredecessorCik);
        retired.Presentation.Listing.Active.Should().BeFalse();
        var created = issuers.Single(issuer => issuer.Id != incumbent.Id);
        created.Cik.Should().Be(SuccessorCik);
        created.Presentation.Listing.Ticker.Should().Be(Ticker);
        created.Presentation.Listing.Active.Should().BeTrue();
    }

    // What was proven for the predecessor's share leaves the successor's line: its CUSIP becomes an
    // alias, and the ISIN numbered after it and the venue-stated kind clear.
    [Theory]
    [InlineData("US63938C1080", null)]
    [InlineData("XS0000000001", "XS0000000001")]
    public async Task AContinuedIssuer_ReleasesThePredecessorsIdentity(string isin, string keptIsin)
    {
        using var db = NewDb();
        var incumbent = await Seed(db, PredecessorCik, "Navient Corp", active: true);
        var held = incumbent.Presentation.Listing.Security;
        held.Cusip = "63938C108";
        held.Isin = isin;
        held.SecurityType = EquitySecurityKind.TrustUnit;
        await db.SaveChangesAsync();
        var (sut, edgar, log) = BuildSut();
        edgar.GetCompanyMetadata(SuccessorCik).Returns(Successor(Report(Today.AddDays(-3))));
        var state = BuildState(db, [incumbent], SuccessorCik);

        await Invoke(sut, "ReplaceObsoleteStock", SuccessorCompany(), state);

        log.Errors.Should().BeEmpty();
        db.ChangeTracker.Clear();
        var issuer = await new EquityIssuerRepository(db).GetAll().SingleAsync();
        issuer.Cik.Should().Be(SuccessorCik);
        var security = issuer.Presentation.Listing.Security;
        security.Cusip.Should().BeNull();
        security.Isin.Should().Be(keptIsin);
        security.SecurityType.Should().Be(EquitySecurityKind.Unknown);
        (await db.Set<EquityIssuerCusipAlias>().ToListAsync())
            .Should()
            .ContainSingle(alias =>
                alias.EquityIssuerId == incumbent.Id && alias.Cusip == "63938C108"
            );
    }

    // Issuers adopted before adoption released the predecessor's identity are repaired once; one whose
    // CUSIP already moved after the handover holds the successor's own and keeps it.
    [Fact]
    public async Task TheRepair_ReleasesOnlyIdentitiesCarriedAcrossTheHandover_Once()
    {
        using var db = NewDb();
        var handover = Today.AddDays(-17);
        var carried = await Adopted(
            db,
            "BIP",
            "2155396",
            "1406234",
            handover,
            "G16252101",
            "BMG162521014"
        );
        var moved = await Adopted(
            db,
            "NAVI",
            SuccessorCik,
            PredecessorCik,
            handover,
            "63943R108",
            "US63943R1086"
        );
        db.Add(
            new EquityIssuerCusipAlias
            {
                EquityIssuerId = moved.Id,
                Cusip = "63938C108",
                CreationTime = handover.AddDays(15).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            }
        );
        await db.SaveChangesAsync();
        var (sut, edgar, log) = BuildSut();
        edgar
            .GetCompanyMetadata(Arg.Any<string>())
            .Returns(Successor(Report(handover.AddDays(-2))));
        var state = BuildState(db, [carried, moved], "2155396", SuccessorCik);
        var cursors = new Cursors(db);

        await Repair(sut, state, cursors);

        log.Errors.Should().BeEmpty();
        db.ChangeTracker.Clear();
        var issuers = await new EquityIssuerRepository(db).GetAll().ToListAsync();
        var released = issuers
            .Single(issuer => issuer.Id == carried.Id)
            .Presentation.Listing.Security;
        released.Cusip.Should().BeNull();
        released.Isin.Should().BeNull();
        released.SecurityType.Should().Be(EquitySecurityKind.Unknown);
        var kept = issuers.Single(issuer => issuer.Id == moved.Id).Presentation.Listing.Security;
        kept.Cusip.Should().Be("63943R108");
        kept.Isin.Should().Be("US63943R1086");
        (await db.Set<EquityIssuerCusipAlias>().Select(alias => alias.Cusip).ToListAsync())
            .Should()
            .BeEquivalentTo(["G16252101", "63938C108"]);

        (await db.Set<EquityIssuerSuccession>().ToListAsync())
            .Should()
            .BeEquivalentTo(
                [
                    new
                    {
                        EquityIssuerId = carried.Id,
                        ReleasedCusip = "G16252101",
                        HandoverOn = handover,
                    },
                    new
                    {
                        EquityIssuerId = moved.Id,
                        ReleasedCusip = (string)null,
                        HandoverOn = handover,
                    },
                ],
                options => options.ExcludingMissingMembers()
            );

        // A later identity the lanes prove for the successor is never released again, even by a
        // worker that read no cursor: the recorded succession is decided under the locks.
        var reproven = await db.Set<EquitySecurity>().SingleAsync(row => row.Id == released.Id);
        reproven.Cusip = "G1625A107";
        await db.SaveChangesAsync();
        await Repair(sut, BuildState(db, issuers, "2155396", SuccessorCik), new Cursors(db));
        db.ChangeTracker.Clear();
        (await db.Set<EquitySecurity>().SingleAsync(row => row.Id == released.Id))
            .Cusip.Should()
            .Be("G1625A107");
    }

    // Finding: a co-registrant SEC listed a day before the parent reads like a succession in the
    // ledger, but no successor-issuer report backs it, so the parent's valid identity stays.
    [Theory]
    [InlineData("no report", true)]
    [InlineData("unreadable", false)]
    public async Task TheRepair_LeavesACoRegistrantWithoutASuccessorReport(
        string edgarAnswer,
        bool stamped
    )
    {
        using var db = NewDb();
        var listedOn = Today.AddDays(-20);
        var parent = await Adopted(
            db,
            "BIP",
            "2155396",
            "1406234",
            listedOn.AddDays(1),
            "G16252101",
            "BMG162521014"
        );
        var (sut, edgar, log) = BuildSut();
        edgar
            .GetCompanyMetadata("2155396")
            .Returns(edgarAnswer == "unreadable" ? null : Successor(null));
        var cursors = new Cursors(db);

        await Repair(sut, BuildState(db, [parent], "2155396"), cursors);

        log.Errors.Should().BeEmpty();
        db.ChangeTracker.Clear();
        var security = await db.Set<EquitySecurity>().SingleAsync();
        security.Cusip.Should().Be("G16252101");
        security.Isin.Should().Be("BMG162521014");
        security.SecurityType.Should().Be(EquitySecurityKind.TrustUnit);
        (await db.Set<EquityIssuerSuccession>().AnyAsync()).Should().BeFalse();
        (await cursors.GetByName(CompanySyncService.PredecessorIdentityReleaseCursor) != null)
            .Should()
            .Be(stamped, "an unanswered EDGAR index is asked again next cycle");
    }

    // Finding: the historical fails sweep records an older CUSIP of the same issuer number after the
    // handover; that is no replacement, so the carried identity is still released.
    [Fact]
    public async Task TheRepair_ReleasesDespiteAnOlderAliasTheFailsSweepAddedAfterTheHandover()
    {
        using var db = NewDb();
        var handover = Today.AddDays(-17);
        var carried = await Adopted(
            db,
            "BIP",
            "2155396",
            "1406234",
            handover,
            "G16252101",
            "BMG162521014"
        );
        db.Add(
            new EquityIssuerCusipAlias
            {
                EquityIssuerId = carried.Id,
                Cusip = "G16252200",
                CreationTime = DateTime.UtcNow.AddDays(-1),
            }
        );
        await db.SaveChangesAsync();
        var (sut, edgar, log) = BuildSut();
        edgar.GetCompanyMetadata("2155396").Returns(Successor(Report(handover.AddDays(-2))));

        await Repair(sut, BuildState(db, [carried], "2155396"), new Cursors(db));

        log.Errors.Should().BeEmpty();
        db.ChangeTracker.Clear();
        var security = await db.Set<EquitySecurity>().SingleAsync();
        security.Cusip.Should().BeNull();
        security.Isin.Should().BeNull();
        (await db.Set<EquityIssuerCusipAlias>().Select(alias => alias.Cusip).ToListAsync())
            .Should()
            .BeEquivalentTo(["G16252101", "G16252200"]);
    }

    // Finding: with EDGAR unreadable the fails lane proved the successor's CUSIP while the issuer kept
    // the predecessor's CIK; the later adoption keeps that CUSIP and clears the ISIN numbered after the
    // retired one.
    [Fact]
    public async Task AnAdoptionAfterTheSuccessorsCusipWasProven_KeepsItAndClearsThePredecessorsIsin()
    {
        using var db = NewDb();
        var incumbent = await Seed(db, PredecessorCik, "Navient Corp", active: true);
        var held = incumbent.Presentation.Listing.Security;
        held.Cusip = "63943R108";
        held.Isin = "US63938C1080";
        held.SecurityType = EquitySecurityKind.TrustUnit;
        db.Add(new EquityIssuerCusipAlias { EquityIssuerId = incumbent.Id, Cusip = "63938C108" });
        await db.SaveChangesAsync();
        var (sut, edgar, log) = BuildSut();
        edgar.GetCompanyMetadata(SuccessorCik).Returns(Successor(Report(Today.AddDays(-3))));

        await Invoke(
            sut,
            "ReplaceObsoleteStock",
            SuccessorCompany(),
            BuildState(db, [incumbent], SuccessorCik)
        );

        log.Errors.Should().BeEmpty();
        db.ChangeTracker.Clear();
        var security = await db.Set<EquitySecurity>().SingleAsync(row => row.Id == held.Id);
        security.Cusip.Should().Be("63943R108");
        security.Isin.Should().BeNull();
        security.SecurityType.Should().Be(EquitySecurityKind.Unknown);
        var succession = await db.Set<EquityIssuerSuccession>().SingleAsync();
        succession.ReleasedCusip.Should().BeNull();
        succession.ReleasedIsin.Should().Be("US63938C1080");
    }

    // Finding: a successor that appeared briefly long before its takeover; the adoption dates the
    // handover from the takeover, so a predecessor fails row settled in between proves nothing.
    [Fact]
    public async Task AnAdoption_RecordsTheTakeoverNotAnEarlierAppearanceOfTheSuccessor()
    {
        using var db = NewDb();
        var incumbent = await Seed(db, PredecessorCik, "Navient Corp", active: true);
        var takeover = Today.AddDays(-1);
        db.AddRange(
            Span(SuccessorCik, Ticker, Today.AddDays(-60), Today.AddDays(-59)),
            Span(SuccessorCik, Ticker, takeover, Today)
        );
        await db.SaveChangesAsync();
        var (sut, edgar, log) = BuildSut();
        edgar.GetCompanyMetadata(SuccessorCik).Returns(Successor(Report(Today.AddDays(-3))));

        await Invoke(
            sut,
            "ReplaceObsoleteStock",
            SuccessorCompany(),
            BuildState(db, [incumbent], SuccessorCik)
        );

        log.Errors.Should().BeEmpty();
        var succession = await db.Set<EquityIssuerSuccession>().SingleAsync();
        succession.HandoverOn.Should().Be(takeover);
        succession.PredecessorCik.Should().Be(PredecessorCik);
        succession.SuccessorCik.Should().Be(SuccessorCik);
    }

    // Finding: a CUSIP another security also claims resolves to nobody; releasing it would leave the
    // other claim to win and route the predecessor's holdings to that issuer.
    [Fact]
    public async Task AnAdoption_KeepsACusipAnotherSecurityAlsoClaims()
    {
        using var db = NewDb();
        var incumbent = await Seed(db, PredecessorCik, "Navient Corp", active: true);
        incumbent.Presentation.Listing.Security.Cusip = "63938C108";
        var other = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "9999999",
            Ticker: "OTHR",
            Name: "Other",
            Cusip: "63938C108"
        );
        db.Add(other);
        await db.SaveChangesAsync();
        var repository = new EquityIssuerRepository(db);
        Dictionary<string, CusipTarget> Resolve() =>
            CusipResolution.Resolve(
                CusipResolution
                    .Load(repository, repository.GetAll(), ["63938C108"], default)
                    .GetAwaiter()
                    .GetResult(),
                []
            );
        Resolve().Should().NotContainKey("63938C108");
        var (sut, edgar, log) = BuildSut();
        edgar.GetCompanyMetadata(SuccessorCik).Returns(Successor(Report(Today.AddDays(-3))));

        await Invoke(
            sut,
            "ReplaceObsoleteStock",
            SuccessorCompany(),
            BuildState(db, [incumbent, other], SuccessorCik)
        );

        log.Errors.Should().BeEmpty();
        db.ChangeTracker.Clear();
        (await repository.GetAll().SingleAsync(issuer => issuer.Id == incumbent.Id))
            .Cik.Should()
            .Be(SuccessorCik);
        Resolve().Should().NotContainKey("63938C108", "a contested CUSIP resolves to nobody");
        (await db.Set<EquityIssuerSuccession>().SingleAsync()).ReleasedCusip.Should().BeNull();
    }

    private static Task Repair(CompanySyncService sut, object state, Cursors cursors)
    {
        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(BackfillStateRepository)).Returns(cursors);
        return (Task)
            typeof(CompanySyncService)
                .GetMethod(
                    "ReleaseAdoptedPredecessorIdentities",
                    BindingFlags.NonPublic | BindingFlags.Instance
                )
                .Invoke(sut, [state, services]);
    }

    // The cursor table lives in the SEC module, whose vector columns the in-memory provider cannot map.
    private sealed class Cursors(EquiblesFinancialDbContext db) : BackfillStateRepository(db)
    {
        private readonly Dictionary<string, BackfillState> _saved = [];
        private readonly List<BackfillState> _pending = [];

        public override Task<BackfillState> GetByName(string name) =>
            Task.FromResult(_saved.GetValueOrDefault(name));

        public override BackfillState Add(BackfillState entity)
        {
            _pending.Add(entity);
            return entity;
        }

        public override Task SaveChanges()
        {
            foreach (var state in _pending)
                _saved[state.Name] = state;
            _pending.Clear();
            return Task.CompletedTask;
        }
    }

    // An issuer continued under successorCik on the handover day, still holding the identity it held
    // before; the predecessor's span reappears once after the handover, as SEC's directory flaps.
    private static async Task<EquityIssuer> Adopted(
        EquiblesFinancialDbContext db,
        string ticker,
        string successorCik,
        string predecessorCik,
        DateOnly handover,
        string cusip,
        string isin
    )
    {
        var seed = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: successorCik,
            Ticker: ticker,
            Name: ticker,
            SecondaryCiks: [predecessorCik],
            Cusip: cusip,
            Isin: isin
        );
        seed.Presentation.Listing.Security.SecurityType = EquitySecurityKind.TrustUnit;
        db.Add(seed);
        db.AddRange(
            Span(predecessorCik, ticker, handover.AddDays(-30), handover),
            Span(predecessorCik, ticker, handover.AddDays(1), handover.AddDays(1)),
            Span(successorCik, ticker, handover, Today)
        );
        await db.SaveChangesAsync();
        return seed;
    }

    private static SecTickerDirectoryObservation Span(
        string cik,
        string ticker,
        DateOnly first,
        DateOnly last
    ) =>
        new()
        {
            Cik = cik,
            Ticker = ticker,
            Exchange = "NYSE",
            FirstObservedOn = first,
            LastObservedOn = last,
        };

    [Theory]
    [InlineData("unreadable")]
    [InlineData("http")]
    public async Task AnUnreadableEdgarIndex_KeepsTheIncumbentForTheNextCycle(string failure)
    {
        using var db = NewDb();
        var incumbent = await Seed(db, PredecessorCik, "Navient Corp", active: true);
        var (sut, edgar, log) = BuildSut();
        edgar
            .GetCompanyMetadata(SuccessorCik)
            .Returns(
                failure == "http"
                    ? Task.FromException<CompanyMetadata>(new HttpRequestException("429"))
                    : Task.FromResult<CompanyMetadata>(null)
            );
        var state = BuildState(db, [incumbent], SuccessorCik);

        await Invoke(sut, "ReplaceObsoleteStock", SuccessorCompany(), state);

        var issuer = (await new EquityIssuerRepository(db).GetAll().ToListAsync())
            .Should()
            .ContainSingle()
            .Subject;
        issuer.Cik.Should().Be(PredecessorCik);
        issuer
            .Presentation.Listing.Active.Should()
            .BeTrue("nothing is retired on an unknown answer");
        log.Warnings.Should().ContainSingle(warning => warning.Contains("until the next cycle"));
        log.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task AWithdrawnListing_DoesNotHoldItsTicker_SoTheUpdateSkipsWithAWarning()
    {
        using var db = NewDb();
        var predecessor = await Seed(db, PredecessorCik, "Navient Corp", active: false);
        var successor = await Seed(db, SuccessorCik, "Navient Holdings, Inc.", active: true);
        var (sut, _, log) = BuildSut();
        var state = BuildState(db, [predecessor, successor], PredecessorCik, SuccessorCik);

        await Invoke(
            sut,
            "UpdateExistingStock",
            new CompanyInfo
            {
                Cik = PredecessorCik,
                Name = "NAVIENT CORP",
                Tickers = [Ticker],
            },
            state
        );

        log.Errors.Should()
            .BeEmpty("the ticker belongs to the active issuer, which is a skip, not a failure");
        log.Warnings.Should().ContainSingle(warning => warning.Contains("already in use"));
        var issuers = await new EquityIssuerRepository(db).GetAll().ToListAsync();
        issuers
            .Single(issuer => issuer.Id == predecessor.Id)
            .Presentation.Listing.Active.Should()
            .BeFalse();
        var holder = issuers.Single(issuer => issuer.Id == successor.Id);
        holder.Presentation.Listing.Ticker.Should().Be(Ticker);
        holder.Presentation.Listing.Active.Should().BeTrue();
    }

    private sealed class CapturingLogger : ILogger<CompanySyncService>
    {
        public List<string> Warnings { get; } = [];
        public List<string> Errors { get; } = [];

        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception exception,
            Func<TState, Exception, string> formatter
        )
        {
            if (logLevel == LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
            if (logLevel >= LogLevel.Error)
                Errors.Add(formatter(state, exception));
        }
    }
}
