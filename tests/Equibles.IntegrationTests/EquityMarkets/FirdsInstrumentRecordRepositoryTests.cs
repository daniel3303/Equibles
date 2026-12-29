using System.Data.Common;
using Equibles.EquityMarkets.Data.Models;
using Equibles.EquityMarkets.Repositories;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Equibles.IntegrationTests.EquityMarkets;

[Collection(ParadeDbCollection.Name)]
public class FirdsInstrumentRecordRepositoryTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private static readonly DateTime First = new(2026, 12, 1, 6, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Later = First.AddDays(7);

    private FirdsInstrumentRecordRepository Records => new(DbContext);

    private static FirdsInstrumentRecord Line(DateTime observedAt, DateTime? removedAt = null) =>
        new()
        {
            Authority = "ESMA",
            Isin = "PTSLB0AM0010",
            Mic = "XLIS",
            IssuerRequested = true,
            Lei = "213800EDIKU4Z4I1R529",
            Cfi = "ESRTFR",
            Currency = "EUR",
            FullName = "Benfica SAD",
            ShortName = "SLB BENFICA SAD/AC 5",
            FirstTradeDate = new DateTime(2007, 5, 22, 0, 1, 0, DateTimeKind.Utc),
            RelevantCompetentAuthority = "PT",
            RelevantTradingVenue = "XLIS",
            ObservedAt = observedAt,
            RemovedAt = removedAt,
        };

    private Task<FirdsInstrumentRecord> Stored() =>
        DbContext.Set<FirdsInstrumentRecord>().AsNoTracking().SingleAsync();

    // A column added to the entity and not to the list would never be stored, or its changes never noticed.
    [Fact]
    public void ColumnList_NamesEveryMappedColumnOnce()
    {
        var mapped = DbContext
            .Model.FindEntityType(typeof(FirdsInstrumentRecord))
            .GetProperties()
            .Select(property => property.GetColumnName());

        FirdsInstrumentColumns
            .All.Select(column => column.Name)
            .Should()
            .BeEquivalentTo(mapped)
            .And.OnlyHaveUniqueItems();
    }

    public static TheoryData<string, object> PayloadChanges() =>
        new()
        {
            { nameof(FirdsInstrumentRecord.IssuerRequested), null },
            { nameof(FirdsInstrumentRecord.Lei), "7V6Z97IO7R1SEAO84Q32" },
            { nameof(FirdsInstrumentRecord.Cfi), "ESVUFR" },
            { nameof(FirdsInstrumentRecord.Currency), null },
            { nameof(FirdsInstrumentRecord.FullName), "Renamed SAD" },
            { nameof(FirdsInstrumentRecord.ShortName), null },
            { nameof(FirdsInstrumentRecord.FirstTradeDate), First },
            { nameof(FirdsInstrumentRecord.TerminationDate), Later },
            { nameof(FirdsInstrumentRecord.RelevantCompetentAuthority), "ES" },
            { nameof(FirdsInstrumentRecord.RelevantTradingVenue), "XMAD" },
        };

    [Theory]
    [MemberData(nameof(PayloadChanges))]
    public async Task UpsertRange_AnyOneChangedColumn_IsStoredWithItsObservation(
        string column,
        object value
    )
    {
        (await Records.UpsertRange([Line(First)])).Should().Be(1);
        (await Stored()).Should().BeEquivalentTo(Line(First));
        (await Records.UpsertRange([Line(Later)])).Should().Be(0);
        (await Stored()).ObservedAt.Should().Be(First);
        var changed = Line(Later);
        typeof(FirdsInstrumentRecord).GetProperty(column).SetValue(changed, value);

        (await Records.UpsertRange([changed])).Should().Be(1);

        (await Stored()).Should().BeEquivalentTo(changed);
    }

    [Fact]
    public async Task UpsertRange_AnUndatedEnd_KeepsItsFirstMomentUntilTheLineIsLiveOrDated()
    {
        await Records.UpsertRange([Line(First)]);
        (await Records.UpsertRange([Line(Later, removedAt: Later)])).Should().Be(1);
        (await Stored()).Should().BeEquivalentTo(Line(Later, removedAt: Later));

        var replayedAt = Later.AddDays(1);
        (await Records.UpsertRange([Line(replayedAt, removedAt: replayedAt)])).Should().Be(0);
        (await Stored()).Should().BeEquivalentTo(Line(Later, removedAt: Later));

        var dated = Line(replayedAt);
        dated.TerminationDate = First.AddDays(3);
        (await Records.UpsertRange([dated])).Should().Be(1);
        (await Stored())
            .Should()
            .BeEquivalentTo(dated, "its own end date replaces the observed one");

        (await Records.UpsertRange([Line(replayedAt)])).Should().Be(1);
        (await Stored()).Should().BeEquivalentTo(Line(replayedAt));
    }

    [Fact]
    public async Task RetireAbsent_KeysThatNeverReachedTheDatabase_RetireNothing()
    {
        await Records.UpsertRange([Line(First)]);
        await using var context = Fixture.CreateDbContext(options =>
            options.AddInterceptors(new LosesStagedKeys())
        );

        var retire = () =>
            new FirdsInstrumentRecordRepository(context).RetireAbsent(
                "ESMA",
                'E',
                new HashSet<(string Isin, string Mic)> { ("PTSLB0AM0010", "XLIS") },
                Later
            );

        await retire
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("0 of the 1 lines*no line is retired*");
        (await Stored()).RemovedAt.Should().BeNull();
    }

    [Fact]
    public async Task TryHoldRegister_KeepsOthersOffThatAuthorityUntilReleased()
    {
        await using var context = Fixture.CreateDbContext();
        var other = new FirdsInstrumentRecordRepository(context);

        await using (await Records.TryHoldRegister("ESMA"))
        {
            (await other.TryHoldRegister("ESMA")).Should().BeNull();
            await using var british = await other.TryHoldRegister("FCA");
            british.Should().NotBeNull();
        }

        await using var released = await other.TryHoldRegister("ESMA");
        released.Should().NotBeNull();
    }

    // The context reopens a dropped connection by itself, as a session that holds no lock.
    [Fact]
    public async Task AHolderWhoseSessionEnded_WritesNothingMore()
    {
        await Records.UpsertRange([Line(First)]);
        await using var context = Fixture.CreateDbContext();
        var holder = new FirdsInstrumentRecordRepository(context);
        await using var hold = await holder.TryHoldRegister("ESMA");
        var session = ((NpgsqlConnection)context.Database.GetDbConnection()).ProcessID;
        await DbContext.Database.ExecuteSqlAsync($"SELECT pg_terminate_backend({session}, 5000)");
        var retire = () =>
            holder.RetireAbsent("ESMA", 'E', new HashSet<(string Isin, string Mic)>(), Later);

        await retire.Should().ThrowAsync<Exception>("the connection dropped");
        await retire.Should().ThrowAsync<InvalidOperationException>().WithMessage("*lock ended*");
        (await Stored()).RemovedAt.Should().BeNull();
    }

    private sealed class LosesStagedKeys : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        ) =>
            ValueTask.FromResult(
                command.CommandText.StartsWith("INSERT INTO firds_stated")
                    ? InterceptionResult<int>.SuppressWithResult(0)
                    : result
            );
    }
}
