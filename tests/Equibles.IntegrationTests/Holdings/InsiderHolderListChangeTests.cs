using Equibles.CommonStocks.Data.Models;
using Equibles.Holdings.Data.Models;
using Equibles.InsiderTrading.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// The holder list's insider lane is versioned by its issuer's change key alone, so the triggers on
/// the insider tables must move that key on every committed write that reaches the issuer's rows,
/// whichever writer sends it (EF, raw SQL, a bulk update or COPY), and leave other issuers' keys.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class InsiderHolderListChangeTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private static readonly DateOnly Day = new(2026, 9, 2);

    private EquityIssuer _land;
    private EquityIssuer _sea;
    private EquityIssuer _quiet;
    private InsiderOwner _director;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        _land = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "LAND",
            Name: "Land Corp.",
            Cik: "0000000801"
        );
        _sea = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "SEA",
            Name: "Sea Corp.",
            Cik: "0000000802"
        );
        _quiet = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "QUIET",
            Name: "Quiet Corp.",
            Cik: "0000000803"
        );
        // The director reports at two issuers; another insider alone at the third.
        _director = new InsiderOwner { OwnerCik = "0000000901", Name = "Board Director" };
        var bystander = new InsiderOwner { OwnerCik = "0000000902", Name = "Bystander" };
        await using var seed = fixture.CreateDbContext();
        seed.AddRange(_land, _sea, _quiet, _director, bystander);
        seed.AddRange(
            Row(_land, _director, "f4-land-1"),
            Row(_sea, _director, "f4-sea-1"),
            Row(_quiet, bystander, "f4-quiet-1")
        );
        await seed.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task AnInsertMovesOnlyTheIssuersWhoseRowsItAdded()
    {
        var moved = await Moved(async write =>
        {
            write.Add(Row(_land, _director, "f4-land-2"));
            await write.SaveChangesAsync();
        });

        moved.Should().Equal("LAND");
    }

    [Fact]
    public async Task AnUpdateMovesTheIssuerOfEachChangedRowAndNoneForRowsLeftAsTheyWere()
    {
        var unchanged = await Moved(write =>
            write
                .Set<InsiderTransaction>()
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Shares, row => row.Shares))
        );
        var changed = await Moved(write =>
            write
                .Set<InsiderTransaction>()
                .Where(row => row.EquityIssuerId == _sea.Id)
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(row => row.SharesOwnedAfter, row => row.SharesOwnedAfter + 1)
                )
        );

        unchanged.Should().BeEmpty();
        changed.Should().Equal("SEA");
    }

    // A row moved to another issuer leaves the first issuer's list and joins the second's.
    [Fact]
    public async Task ARowMovedToAnotherIssuerMovesBoth()
    {
        var moved = await Moved(write =>
            write.Database.ExecuteSqlAsync(
                $"""
                UPDATE "InsiderTransaction" SET "EquityIssuerId" = {_quiet.Id}
                WHERE "AccessionNumber" = 'f4-land-1'
                """
            )
        );

        moved.Should().Equal("LAND", "QUIET");
    }

    [Fact]
    public async Task ADeleteMovesTheIssuerWhoseRowsItRemoved()
    {
        var moved = await Moved(write =>
            write
                .Set<InsiderTransaction>()
                .Where(row => row.AccessionNumber == "f4-sea-1")
                .ExecuteDeleteAsync()
        );

        moved.Should().Equal("SEA");
    }

    // An owner's name, role or address shows on every issuer's list it reports at.
    [Fact]
    public async Task AChangedOwnerMovesEveryIssuerItReportsAtAndAnUnchangedOneNone()
    {
        var changed = await Moved(async write =>
        {
            var director = await write.Set<InsiderOwner>().SingleAsync(o => o.Id == _director.Id);
            director.Name = "Board Chair";
            await write.SaveChangesAsync();
        });
        var unchanged = await Moved(write =>
            write.Database.ExecuteSqlRawAsync("""UPDATE "InsiderOwner" SET "Name" = "Name" """)
        );

        changed.Should().Equal("LAND", "SEA");
        unchanged.Should().BeEmpty();
    }

    // The owner's rows go with it through the foreign key's cascade, whose deletes fire the
    // transaction table's own trigger.
    [Fact]
    public async Task ADeletedOwnerMovesTheIssuersItsRowsLeft()
    {
        var moved = await Moved(write =>
            write.Set<InsiderOwner>().Where(o => o.Id == _director.Id).ExecuteDeleteAsync()
        );

        moved.Should().Equal("LAND", "SEA");
    }

    // COPY fires the statement's insert trigger with every row it loaded.
    [Fact]
    public async Task ACopyMovesTheIssuersOfTheRowsItLoaded()
    {
        var moved = await Moved(async write =>
        {
            var connection = (NpgsqlConnection)write.Database.GetDbConnection();
            await write.Database.OpenConnectionAsync();
            await using (
                var stage = new NpgsqlCommand(
                    """
                    CREATE TEMP TABLE staged AS
                    SELECT * FROM "InsiderTransaction" WHERE "AccessionNumber" IN ('f4-sea-1', 'f4-quiet-1');
                    UPDATE staged SET "Id" = gen_random_uuid(), "AccessionNumber" = "AccessionNumber" || '-copy';
                    """,
                    connection
                )
            )
                await stage.ExecuteNonQueryAsync();
            string rows;
            using (var export = await connection.BeginTextExportAsync("COPY staged TO STDOUT"))
                rows = await export.ReadToEndAsync();
            await using (
                var import = await connection.BeginTextImportAsync(
                    "COPY \"InsiderTransaction\" FROM STDIN"
                )
            )
                await import.WriteAsync(rows);
        });

        moved.Should().Equal("QUIET", "SEA");
    }

    // TRUNCATE names no rows, so it moves the table-wide key every issuer's version reads.
    [Theory]
    [InlineData("""TRUNCATE "InsiderTransaction" """)]
    [InlineData("""TRUNCATE "InsiderOwner" CASCADE""")]
    public async Task ATruncateMovesTheTableWideKey(string truncate)
    {
        var before = await HolderListChangeLog.DigestOf(fixture, HolderListChangeKeys.Insider);
        await using (var write = fixture.CreateDbContext())
            await write.Database.ExecuteSqlRawAsync(truncate);

        var after = await HolderListChangeLog.DigestOf(fixture, HolderListChangeKeys.Insider);

        after.Should().BeGreaterThan(before);
    }

    // The tickers of the issuers whose key the write moved, in order.
    private async Task<List<string>> Moved(
        Func<Equibles.Data.EquiblesFinancialDbContext, Task> write
    )
    {
        var issuers = new[] { _land, _sea, _quiet };
        var before = await Digests(issuers);
        await using (var context = fixture.CreateDbContext())
            await write(context);
        var after = await Digests(issuers);
        return issuers
            .Where(issuer => after[issuer] != before[issuer])
            .Select(issuer => issuer.Presentation.Listing.Ticker)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private async Task<Dictionary<EquityIssuer, long>> Digests(IEnumerable<EquityIssuer> issuers)
    {
        var digests = new Dictionary<EquityIssuer, long>();
        foreach (var issuer in issuers)
            digests[issuer] = await HolderListChangeLog.DigestOf(
                fixture,
                HolderListChangeKeys.InsiderIssuer(issuer.Id)
            );
        return digests;
    }

    private static InsiderTransaction Row(
        EquityIssuer issuer,
        InsiderOwner owner,
        string accession
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            InsiderOwnerId = owner.Id,
            TransactionDate = Day,
            FilingDate = Day.AddDays(2),
            TransactionCode = TransactionCode.Sale,
            Shares = 100,
            PricePerShare = 50m,
            AcquiredDisposed = AcquiredDisposed.Disposed,
            SharesOwnedAfter = 1_000,
            OwnershipNature = OwnershipNature.Direct,
            SecurityTitle = "Common Stock",
            AccessionNumber = accession,
            SecurityKind = InsiderSecurityKind.NonDerivative,
        };
}
