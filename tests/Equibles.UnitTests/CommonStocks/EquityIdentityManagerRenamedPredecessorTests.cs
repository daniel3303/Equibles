using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Messaging.Contracts.CommonStocks;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace Equibles.UnitTests.CommonStocks;

/// <summary>
/// A renamed stock's CUSIP stays on its retired former-ticker security until dated fails evidence
/// shows it trading under the new presentation ticker after the retirement; the write then moves
/// it to the CUSIP-less presentation, and every guard refuses anything short of that proof.
/// </summary>
public class EquityIdentityManagerRenamedPredecessorTests
{
    private const string Cusip = "48576U205";
    private const string PreSplitCusip = "48576U106";
    private static readonly DateOnly Retired = new(2026, 11, 11);
    private static readonly DateOnly Settled = new(2026, 11, 13);

    private static EquiblesFinancialDbContext NewDb() =>
        new(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options,
            new IModuleConfiguration[] { new CommonStocksModuleConfiguration() }
        );

    private sealed record Seeded(
        EquityIdentityManager Sut,
        IBus Bus,
        EquityIssuer Stock,
        EquitySecurity Predecessor
    );

    private static async Task<Seeded> Seed(
        EquiblesFinancialDbContext db,
        bool predecessorActive = false,
        DateOnly? predecessorDelistedOn = null,
        string presentationCusip = null,
        Action<EquityIssuer, EquitySecurity> configure = null
    )
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "1503802",
            Ticker: "KPTIQ",
            Name: "Karyopharm Therapeutics",
            Cusip: presentationCusip
        );
        var listing = UsEquityDirectory.GetOrAddListing(stock, "KPTI");
        listing.Active = predecessorActive;
        listing.DelistedOn = predecessorDelistedOn;
        listing.Security.Cusip = Cusip;
        configure?.Invoke(stock, listing.Security);
        db.Add(stock);
        db.Add(new EquityIssuerCusipAlias { EquityIssuerId = stock.Id, Cusip = PreSplitCusip });
        await db.SaveChangesAsync();
        var bus = Substitute.For<IBus>();
        return new Seeded(
            new EquityIdentityManager(new EquityIssuerRepository(db), bus),
            bus,
            stock,
            listing.Security
        );
    }

    private static async Task<Dictionary<string, CusipTarget>> Resolve(
        EquiblesFinancialDbContext db
    )
    {
        var repo = new EquityIssuerRepository(db);
        return CusipResolution.Resolve(
            await CusipResolution.Load(
                repo,
                repo.GetAll(),
                [Cusip, PreSplitCusip],
                CancellationToken.None
            ),
            contested: []
        );
    }

    [Fact]
    public async Task SetCusip_DatedEvidenceAfterTheRename_MovesTheCusipToThePresentation()
    {
        using var db = NewDb();
        var seeded = await Seed(db, predecessorDelistedOn: Retired);
        (await Resolve(db))[Cusip].Should().Be(new CusipTarget(seeded.Stock.Id, "KPTI"));

        var moved = await seeded.Sut.SetCusip(
            seeded.Stock,
            Cusip,
            evidenceSettledOn: Settled,
            renamedPredecessorTicker: "KPTI"
        );

        moved.Should().BeTrue();
        seeded.Predecessor.Cusip.Should().BeNull();
        seeded.Stock.Presentation.Listing.Security.Cusip.Should().Be(Cusip);
        await seeded
            .Bus.Received(1)
            .Publish<StockCusipChanged>(
                Arg.Is<StockCusipChanged>(changed =>
                    changed.Cusip == Cusip
                    && changed.PreviousCusip == null
                    && changed.ChangedCusips.Contains(Cusip)
                ),
                Arg.Any<CancellationToken>()
            );
        var resolved = await Resolve(db);
        resolved[Cusip].Should().Be(new CusipTarget(seeded.Stock.Id, null));
        resolved[PreSplitCusip].Should().Be(new CusipTarget(seeded.Stock.Id, null));
    }

    // A German quotation of the retired security says nothing about where the CUSIP trades in the US.
    [Fact]
    public async Task SetCusip_PredecessorStillHasASecondLineAbroad_MovesTheCusip()
    {
        using var db = NewDb();
        var seeded = await Seed(
            db,
            predecessorDelistedOn: Retired,
            configure: (_, predecessor) =>
                predecessor.Listings.Add(
                    new EquityListing
                    {
                        Security = predecessor,
                        EquitySecurityId = predecessor.Id,
                        Ticker = "K9X",
                        MarketIdentifierCode = "XETR",
                        MarketCountryCode = "DE",
                        IsDirectoryListed = true,
                        IsSecondLine = true,
                    }
                )
        );

        var moved = await seeded.Sut.SetCusip(
            seeded.Stock,
            Cusip,
            evidenceSettledOn: Settled,
            renamedPredecessorTicker: "KPTI"
        );

        moved.Should().BeTrue();
        seeded.Predecessor.Cusip.Should().BeNull();
        seeded.Stock.Presentation.Listing.Security.Cusip.Should().Be(Cusip);
    }

    // An OTC or depositary-receipt retirement can end a listing without a delisting date.
    [Fact]
    public async Task SetCusip_UndatedRetirement_MovesTheCusip()
    {
        using var db = NewDb();
        var seeded = await Seed(db, predecessorDelistedOn: null);

        (
            await seeded.Sut.SetCusip(
                seeded.Stock,
                Cusip,
                evidenceSettledOn: Settled,
                renamedPredecessorTicker: "KPTI"
            )
        )
            .Should()
            .BeTrue();
        seeded.Predecessor.Cusip.Should().BeNull();
        seeded.Stock.Presentation.Listing.Security.Cusip.Should().Be(Cusip);
    }

    public static TheoryData<string, Action<EquityIssuer, EquitySecurity>> Refusals() =>
        new()
        {
            { "evidence before the retirement", null },
            { "undated evidence", null },
            { "unnamed predecessor", null },
            { "live predecessor", null },
            { "presentation holds a CUSIP", null },
            {
                "reference-listed predecessor",
                (_, predecessor) => predecessor.Listings[0].IsReferenceListed = true
            },
            {
                "different registered kind",
                (_, predecessor) => predecessor.RegistrationType = ListedSecurityType.Warrants
            },
            {
                "presentation retired",
                (stock, _) => stock.Presentation.Listing.DelistedOn = Settled
            },
        };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task SetCusip_WithoutProofOfTheRename_LeavesThePredecessorsCusip(
        string reason,
        Action<EquityIssuer, EquitySecurity> configure
    )
    {
        using var db = NewDb();
        var seeded = await Seed(
            db,
            predecessorActive: reason == "live predecessor",
            predecessorDelistedOn: reason == "live predecessor" ? null : Retired,
            presentationCusip: reason == "presentation holds a CUSIP" ? "48576U999" : null,
            configure: configure
        );
        if (configure != null)
        {
            // Registration kinds are set on the predecessor; give the presentation a known one.
            seeded.Stock.Presentation.Listing.Security.RegistrationType =
                ListedSecurityType.CommonShares;
            await db.SaveChangesAsync();
        }

        var moved = await seeded.Sut.SetCusip(
            seeded.Stock,
            Cusip,
            evidenceSettledOn: reason switch
            {
                "evidence before the retirement" => Retired.AddDays(-2),
                "undated evidence" => null,
                _ => Settled,
            },
            renamedPredecessorTicker: reason == "unnamed predecessor" ? null : "KPTI"
        );

        moved.Should().BeFalse(reason);
        seeded.Predecessor.Cusip.Should().Be(Cusip, reason);
        await seeded
            .Bus.DidNotReceive()
            .Publish<StockCusipChanged>(Arg.Any<StockCusipChanged>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetCusip_AnotherIssuerHoldsTheCusip_Refuses()
    {
        using var db = NewDb();
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "1503802",
            Ticker: "KPTIQ",
            Name: "Karyopharm Therapeutics"
        );
        var other = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "9999999",
            Ticker: "KPTI",
            Name: "Another issuer",
            Active: false,
            DelistedOn: Retired,
            Cusip: Cusip
        );
        db.AddRange(stock, other);
        await db.SaveChangesAsync();
        var sut = new EquityIdentityManager(new EquityIssuerRepository(db), Substitute.For<IBus>());

        (
            await sut.SetCusip(
                stock,
                Cusip,
                evidenceSettledOn: Settled,
                renamedPredecessorTicker: "KPTI"
            )
        )
            .Should()
            .BeFalse();
        other.Presentation.Listing.Security.Cusip.Should().Be(Cusip);
        stock.Presentation.Listing.Security.Cusip.Should().BeNull();
    }
}
