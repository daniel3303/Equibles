using System.Data.Common;
using Equibles.Data;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.BusinessLogic.Models;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// Quarters' 13F filers shared between requests, on a database whose triggers keep the change log.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public sealed class QuarterFilersReaderPostgresTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private static readonly DateOnly Q1 = new(2026, 3, 31);
    private static readonly DateOnly Q2 = new(2026, 6, 30);
    private static readonly DateOnly Q3 = new(2026, 9, 30);
    private static readonly DateOnly SixYearsBack = new(2020, 9, 30);

    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly FilingReads _reads = new();
    private readonly InstitutionalHolder _early = new() { Cik = "1", Name = "Early filer" };
    private readonly InstitutionalHolder _late = new() { Cik = "2", Name = "Late filer" };

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        await using var db = fixture.CreateDbContext();
        db.AddRange(_early, _late);
        db.AddRange(new[] { SixYearsBack, Q1, Q2, Q3 }.Select(quarter => Filing(_early, quarter)));
        await db.SaveChangesAsync();
        // The holdings worker's beat that lets the change log vouch for a shared read.
        await new HolderListChangeRepository(db).Heartbeat();
    }

    public Task DisposeAsync()
    {
        _cache.Dispose();
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData("stored")]
    [InlineData("amended")]
    [InlineData("deleted")]
    public async Task Read_SharesAQuarterUntilOneOfItsFilingsIsWritten(string change)
    {
        await using var write = fixture.CreateDbContext();
        var filing = Filing(_late, Q2, positions: change == "amended" ? 0 : 5);
        if (change != "stored")
        {
            write.Add(filing);
            await write.SaveChangesAsync();
        }
        async Task<bool> LateHasFiled()
        {
            await using var db = Context();
            return (await Reader(db).Read([Q2]))[Q2].HasFiledEvidence(_late.Id);
        }

        var before = await LateHasFiled();
        (await LateHasFiled()).Should().Be(before);
        _reads.Quarters.Should().HaveCount(1, "the second request takes the shared quarter");

        if (change == "stored")
            write.Add(filing);
        else if (change == "amended")
            filing.PositionCount = 5;
        else
            write.Remove(filing);
        await write.SaveChangesAsync();

        before.Should().Be(change == "deleted");
        (await LateHasFiled()).Should().Be(change != "deleted");
    }

    // The filing is in the rows the first reader gets but not in the revision it read before them. Under that revision
    // the older snapshot would count the filer as reporting without the positions it cannot see yet.
    [Fact]
    public async Task Read_AFilingCommittedDuringTheRead_IsNotSharedWithAnOlderSnapshot()
    {
        await using var older = fixture.CreateDbContext();
        var changes = new HolderListChangeRepository(older);
        await changes.ReadInOneSnapshot(
            async (_, token) =>
            {
                var digests = await changes.GetDigests([HolderListChangeKeys.Filings], token);
                _reads.BeforeNext = async () =>
                {
                    await using var write = fixture.CreateDbContext();
                    write.Add(Filing(_late, Q2));
                    await write.SaveChangesAsync(token);
                };
                await using (var db = Context())
                    (await Reader(db).Read([Q2], token))[Q2].HasFiled(_late.Id).Should().BeTrue();

                var snapshot = await Reader(older).ReadInSnapshot(digests, [Q2], token);

                snapshot[Q2].HasFiled(_early.Id).Should().BeTrue();
                snapshot[Q2].HasFiled(_late.Id).Should().BeFalse();
                return true;
            }
        );
    }

    [Theory]
    [InlineData("""DELETE FROM "HolderListChange" WHERE "Key" = 'writer'""")]
    [InlineData("""ALTER TABLE "InstitutionalFiling" DISABLE TRIGGER USER""")]
    [InlineData(
        """ALTER TABLE "InstitutionalHolding" ENABLE TRIGGER "HolderListChange_InstitutionalHoldingUpdate" """
    )]
    public async Task Read_OnceTheChangeLogCannotVouch_ReadsEveryTime(string loss)
    {
        await using var db = Context();
        await Reader(db).Read([Q2]);
        // Rolled back at the end, so the triggers stay on for the other tests.
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync(loss);
        db.Add(Filing(_late, Q2));
        await db.SaveChangesAsync();

        (await Reader(db).Read([Q2]))[Q2].HasFiled(_late.Id).Should().BeTrue();
        await Reader(db).Read([Q2]);

        _reads.Quarters.Should().HaveCount(3);
    }

    [Fact]
    public async Task Read_OverlappingRequests_ReadOnlyTheQuartersStillMissing()
    {
        await using var db = Context();
        await Reader(db).Read([Q1, Q2]);
        var filers = await Reader(db).Read([Q2, Q3]);
        await Reader(db).Read([Q1, Q2, Q3]);

        filers.Keys.Should().BeEquivalentTo([Q2, Q3]);
        filers.Values.Should().OnlyContain(quarter => quarter.HasFiled(_early.Id));
        _reads
            .Quarters.Should()
            .BeEquivalentTo(
                new[] { new[] { Q1, Q2 }, new[] { Q3 } },
                options => options.WithStrictOrdering()
            );
    }

    [Fact]
    public async Task Read_AnOlderHistoricalQuarter_IsSharedUntilAFilingIsWritten()
    {
        async Task<IReadOnlyDictionary<DateOnly, QuarterFilers>> ReadQuarters(
            params DateOnly[] quarters
        )
        {
            await using var db = Context();
            return await Reader(db).Read(quarters);
        }

        var first = await ReadQuarters(SixYearsBack, Q3);
        var second = await ReadQuarters(SixYearsBack, Q3);

        first.Values.Should().OnlyContain(quarter => quarter.HasFiled(_early.Id));
        first[SixYearsBack].HasFiledEvidence(_late.Id).Should().BeFalse();
        second[SixYearsBack].HasFiledEvidence(_late.Id).Should().BeFalse();
        _reads
            .Quarters.Should()
            .BeEquivalentTo(
                new[] { new[] { SixYearsBack, Q3 } },
                options => options.WithStrictOrdering()
            );

        await using var write = fixture.CreateDbContext();
        write.Add(Filing(_late, SixYearsBack));
        await write.SaveChangesAsync();

        var refreshed = await ReadQuarters(SixYearsBack, Q3);
        var reshared = await ReadQuarters(SixYearsBack);

        refreshed[SixYearsBack].HasFiledEvidence(_late.Id).Should().BeTrue();
        reshared[SixYearsBack].HasFiledEvidence(_late.Id).Should().BeTrue();
        _reads
            .Quarters.Should()
            .BeEquivalentTo(
                new[] { new[] { SixYearsBack, Q3 }, new[] { SixYearsBack, Q3 } },
                options => options.WithStrictOrdering()
            );
    }

    private EquiblesFinancialDbContext Context() =>
        fixture.CreateDbContext(options => options.AddInterceptors(_reads));

    private QuarterFilersReader Reader(EquiblesFinancialDbContext db) =>
        new(new(db), new(db), _cache);

    private static InstitutionalFiling Filing(
        InstitutionalHolder holder,
        DateOnly quarter,
        int positions = 5
    ) =>
        new()
        {
            AccessionNumber = $"{holder.Cik}-{quarter:yyyyMMdd}",
            InstitutionalHolderId = holder.Id,
            ReportDate = quarter,
            FilingDate = quarter.AddDays(40),
            FilingType = FilingType.Form13F,
            PositionCount = positions,
        };

    // The quarters of each statement that reads the filings, and a write to commit right before the next one.
    private sealed class FilingReads : DbCommandInterceptor
    {
        public List<DateOnly[]> Quarters { get; } = [];

        public Func<Task> BeforeNext { get; set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (command.CommandText.Contains("FROM \"InstitutionalFiling\""))
            {
                Quarters.Add((DateOnly[])command.Parameters.Cast<DbParameter>().Single().Value);
                var write = BeforeNext;
                BeforeNext = null;
                if (write != null)
                    await write();
            }
            return result;
        }
    }
}
