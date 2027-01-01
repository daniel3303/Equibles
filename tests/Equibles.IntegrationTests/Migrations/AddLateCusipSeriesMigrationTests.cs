using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Migrations.Migrations;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Equibles.IntegrationTests.Migrations;

[Collection(ParadeDbCollection.Name)]
public class AddLateCusipSeriesMigrationTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private static readonly DateOnly Quarter = new(2024, 6, 30);

    // The quarter-ends were keyed by candidate, and are by series since. An alias has no candidate to
    // give its own back to.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownThenUp_StoredQuarterEnds_StayWithTheCandidatesNumber(bool isClosed)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "CO", Name: "Company");
        var candidate = new CusipHandoverCandidate
        {
            EquityIssuerId = issuer.Id,
            Cusip = "000001100",
            Symbol = "CO",
            LastSettledOn = new(2024, 2, 15),
            QuarterBefore = new(2023, 12, 31),
            QuarterAfter = new(2024, 3, 31),
            ChainCusips = ["000009100"],
            ChainStartsOn = [new(2024, 2, 16)],
            ClosedOn = isClosed ? new DateOnly(2025, 6, 1) : null,
        };
        var series = Series(issuer, candidate.Cusip);
        var alias = Series(issuer, "000005100");
        DbContext.AddRange(
            issuer,
            candidate,
            series,
            alias,
            new LateCusipQuarter
            {
                SeriesId = series.Id,
                ReportDate = Quarter,
                LateFilers = 7,
                LivePrice = 12.5m,
                IsHeld = true,
            },
            new LateCusipQuarter { SeriesId = alias.Id, ReportDate = Quarter }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        // Rolled back, so the other tests keep the migrated table.
        await using var transaction = await DbContext.Database.BeginTransactionAsync();
        var migration = new AddLateCusipSeries();

        await Run(migration.DownOperations);
        var keys = await DbContext
            .Database.SqlQuery<Guid>($"""SELECT "CandidateId" AS "Value" FROM "LateCusipQuarter" """)
            .ToListAsync();
        keys.Should().Equal(candidate.Id);

        await Run(migration.UpOperations);
        var row = await DbContext.Set<LateCusipSeries>().AsNoTracking().SingleAsync();
        (row.EquityIssuerId, row.Cusip).Should().Be((issuer.Id, candidate.Cusip));
        (row.IsActive, row.IsConverted, row.DecisionVersion).Should().Be((!isClosed, false, 1L));
        (row.LastSettledOn, row.QuarterBefore, row.QuarterAfter)
            .Should()
            .Be((candidate.LastSettledOn, candidate.QuarterBefore, candidate.QuarterAfter));
        row.ChainCusips.Should().Equal(candidate.ChainCusips);
        row.ChainStartsOn.Should().Equal(candidate.ChainStartsOn);
        row.ChainStatus.Should().Be(LateCusipChainStatus.Complete);
        row.StopsBefore.Should().Be(new DateOnly(2024, 3, 31), "no pass has confirmed the reads");
        var quarter = await DbContext.Set<LateCusipQuarter>().AsNoTracking().SingleAsync();
        (quarter.SeriesId, quarter.ReportDate).Should().Be((row.Id, Quarter));
        (quarter.LateFilers, quarter.LivePrice, quarter.IsHeld).Should().Be((7, 12.5m, true));
    }

    private static LateCusipSeries Series(EquityIssuer issuer, string cusip) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            Cusip = cusip,
            IsActive = true,
            ChainStatus = LateCusipChainStatus.Complete,
        };

    private async Task Run(IReadOnlyList<MigrationOperation> operations)
    {
        var commands = DbContext.GetService<IMigrationsSqlGenerator>().Generate(operations);
        foreach (var command in commands)
            await DbContext.Database.ExecuteSqlRawAsync(command.CommandText);
    }
}
