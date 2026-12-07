using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace Equibles.UnitTests.CommonStocks;

/// <summary>
/// CUSIP writes on a line a successor registrant continued: evidence settled before the recorded
/// handover never re-proves the predecessor's CUSIP, and a line whose CUSIP the adoption released
/// can still take its presentation ticker's own listed claim.
/// </summary>
public class EquityIdentityManagerSuccessorEvidenceTests
{
    private static readonly DateOnly Handover = new(2026, 11, 20);

    private static EquiblesFinancialDbContext NewDb() =>
        new(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options,
            new IModuleConfiguration[] { new CommonStocksModuleConfiguration() }
        );

    private static async Task<(EquityIdentityManager Sut, EquityIssuer Stock)> Seed(
        EquiblesFinancialDbContext db,
        string cusip
    )
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "2155396",
            Ticker: "BIP",
            Name: "Brookfield Infrastructure",
            SecondaryCiks: ["1406234"],
            Cusip: cusip
        );
        db.Add(stock);
        await db.SaveChangesAsync();
        return (
            new EquityIdentityManager(new EquityIssuerRepository(db), Substitute.For<IBus>()),
            stock
        );
    }

    // Finding: the fails lane loaded the line before the adoption committed; the handover recorded
    // since still refuses its pre-handover row, because SetCusip reads it under the lock.
    [Fact]
    public async Task SetCusip_RefusesEvidenceSettledBeforeAHandoverRecordedAfterTheLineWasLoaded()
    {
        using var db = NewDb();
        var (sut, stock) = await Seed(db, null);
        db.Add(
            new EquityIssuerSuccession
            {
                EquityIssuerId = stock.Id,
                PredecessorCik = "1406234",
                SuccessorCik = "2155396",
                Ticker = "BIP",
                HandoverOn = Handover,
                ReleasedCusip = "G16252101",
            }
        );
        await db.SaveChangesAsync();

        (await sut.SetCusip(stock, "G16252101", evidenceSettledOn: Handover.AddDays(-1)))
            .Should()
            .BeFalse();
        stock.Presentation.Listing.Security.Cusip.Should().BeNull();

        (await sut.SetCusip(stock, "G1625A107", evidenceSettledOn: Handover)).Should().BeTrue();
        stock.Presentation.Listing.Security.Cusip.Should().Be("G1625A107");
    }

    // Finding: an adoption released the line's CUSIP, so the presentation ticker's own listed claim
    // displaces nothing and is promoted without naming a displaced sibling.
    [Fact]
    public async Task SetCusip_PromotesThePresentationTickersClaimOntoALineWithoutACusip()
    {
        using var db = NewDb();
        var (sut, stock) = await Seed(db, null);
        db.Add(
            new EquityListingCusipEvidence
            {
                EquityIssuerId = stock.Id,
                ListedTicker = "BIP",
                Cusip = "G1625A107",
            }
        );
        await db.SaveChangesAsync();

        (await sut.SetCusip(stock, "G1625A107", evidenceSettledOn: Handover)).Should().BeTrue();

        stock.Presentation.Listing.Security.Cusip.Should().Be("G1625A107");
        (await db.Set<EquityListingCusipEvidence>().AnyAsync()).Should().BeFalse();
        (await db.Set<EquityIssuerCusipAlias>().AnyAsync()).Should().BeFalse();
    }
}
