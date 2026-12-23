using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace Equibles.IntegrationTests.CommonStocks;

/// <summary>
/// A retired CUSIP is stored with the security that carried it and the days the fails archive saw it
/// trade, whichever symbol it traded under. The issuer merge's own writer is covered by
/// <see cref="EquityIssuerSuccessorFoldTests"/>.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class RetiredCusipAliasEvidenceTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private const string OldCusip = "11259V106";
    private const string NewCusip = "113006100";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARetiredCusip_IsStoredWithItsSecurityAndSettlementDays(bool replaced)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "BBUC",
            Name: "Brookfield Business Corp",
            Cik: "1654795",
            Cusip: replaced ? OldCusip : NewCusip
        );
        DbContext.Add(issuer);
        DbContext.AddRange(
            Span("BBUC", new DateOnly(2022, 3, 16), new DateOnly(2025, 6, 2)),
            Span("BBUCXXXX", new DateOnly(2025, 6, 3), new DateOnly(2025, 6, 4))
        );
        await DbContext.SaveChangesAsync();
        var manager = new EquityIdentityManager(
            new EquityIssuerRepository(DbContext),
            Substitute.For<IBus>()
        );

        if (replaced)
            (await manager.SetCusip(issuer, NewCusip)).Should().BeTrue();
        else
            (await manager.RecordRetiredCusipAliases(issuer, [OldCusip])).Should().Be(1);

        DbContext.ChangeTracker.Clear();
        var alias = await DbContext.Set<EquityIssuerCusipAlias>().SingleAsync();
        alias.Cusip.Should().Be(OldCusip);
        alias.EquitySecurityId.Should().Be(issuer.Presentation.Listing.EquitySecurityId);
        alias.FirstSettledOn.Should().Be(new DateOnly(2022, 3, 16));
        alias.LastSettledOn.Should().Be(new DateOnly(2025, 6, 4));
        alias.ProofKind.Should().BeNull("this writer does not judge the number");
        alias.RuleVersion.Should().BeNull();
    }

    private static FailToDeliverCusipSpan Span(string symbol, DateOnly first, DateOnly last) =>
        new()
        {
            Cusip = OldCusip,
            Symbol = symbol,
            FirstSettledOn = first,
            LastSettledOn = last,
        };
}
