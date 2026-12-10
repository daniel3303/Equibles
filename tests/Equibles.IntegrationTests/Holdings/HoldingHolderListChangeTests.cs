using Equibles.CommonStocks.Data.Models;
using Equibles.Holdings.Data.Models;
using Equibles.IntegrationTests.Helpers;
using FlexLabs.EntityFrameworkCore.Upsert;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// The holder list's 13F lane is versioned by change keys alone, so the triggers on
/// InstitutionalHolding must move the issuer's and the stored label's key of every report date
/// whose 13F common-share rows a committed write added, removed or changed in a column the list
/// reads, whichever writer sends it, and leave every other key, so re-imports keep cached lists.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class HoldingHolderListChangeTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private static readonly DateOnly Q2 = new(2026, 6, 30);
    private static readonly DateOnly Q3 = new(2026, 9, 30);
    private const string SecondClass = "SEAB";

    private EquityIssuer _land;
    private EquityIssuer _sea;
    private EquityIssuer _quiet;
    private InstitutionalHolder _first;
    private InstitutionalHolder _second;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        _land = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "LAND",
            Name: "Land Corp.",
            Cik: "0000000811"
        );
        _sea = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "SEA",
            Name: "Sea Corp.",
            Cik: "0000000812"
        );
        _quiet = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "QUIET",
            Name: "Quiet Corp.",
            Cik: "0000000813"
        );
        _first = new InstitutionalHolder { Cik = "0000000911", Name = "First Capital" };
        _second = new InstitutionalHolder { Cik = "0000000912", Name = "Second Capital" };
        await using var seed = fixture.CreateDbContext();
        seed.AddRange(_land, _sea, _quiet, _first, _second);
        // Sea's second holder files the second class under its own label.
        seed.AddRange(
            Row(_land, _first, Q3),
            Row(_sea, _first, Q3),
            Row(_sea, _second, Q3, label: SecondClass),
            Row(_quiet, _second, Q3)
        );
        await seed.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // A 13D, an option leg and a principal amount are rows the 13F lane never reads.
    [Fact]
    public async Task AnInsertMovesTheKeysOfTheCommonShareRowsItAddedAndNoOthers()
    {
        var moved = await Moved(async write =>
        {
            write.AddRange(
                Row(_land, _second, Q2),
                Row(_sea, _second, Q3, filingType: FilingType.Schedule13D),
                Row(_quiet, _first, Q3, optionType: OptionType.Call),
                Row(_quiet, _first, Q3, shareType: ShareType.Principal)
            );
            await write.SaveChangesAsync();
        });

        moved.Should().Equal("LAND@06-30", "LAND@06-30/");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnInsertAtADateOnlyBoundMovesTheReadersIssuerAndListingKeys(bool maximum)
    {
        var date = maximum ? DateOnly.MaxValue : DateOnly.MinValue;
        var keys = new[]
        {
            HolderListChangeKeys.PositionsAt(_land.Id, date),
            HolderListChangeKeys.ListingPositionsAt(_land.Id, date, SecondClass),
        };
        var before = await Digests(keys);
        await using var write = fixture.CreateDbContext();
        var row = Row(_land, _second, Q3, label: SecondClass);
        row.ReportDate = date;
        write.Add(row);
        await write.SaveChangesAsync();

        var after = await Digests(keys);
        foreach (var key in keys)
            after[key].Should().Be(before[key] + 1);
    }

    [Fact]
    public async Task AnUpdateMovesTheKeysOfRowsChangedInAColumnTheListReadsAndNoneOtherwise()
    {
        var unread = await Moved(write =>
            write
                .Set<InstitutionalHolding>()
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(row => row.ValueRetryCount, row => row.ValueRetryCount + 1)
                        .SetProperty(row => row.VotingAuthSole, row => row.VotingAuthSole + 1)
                )
        );
        var read = await Moved(write =>
            write
                .Set<InstitutionalHolding>()
                .Where(row => row.EquityIssuerId == _sea.Id)
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(row => row.Shares, row => row.Shares + 1)
                )
        );

        unread.Should().BeEmpty();
        read.Should().Equal("SEA@09-30", "SEA@09-30/", $"SEA@09-30/{SecondClass}");
    }

    // A relabelled row leaves one label's list and joins the other's.
    [Fact]
    public async Task ARelabelledRowMovesBothLabels()
    {
        var moved = await Moved(write =>
            write
                .Set<InstitutionalHolding>()
                .Where(row => row.EquityIssuerId == _sea.Id && row.ListedTicker == null)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.ListedTicker, SecondClass))
        );

        moved.Should().Equal("SEA@09-30", "SEA@09-30/", $"SEA@09-30/{SecondClass}");
    }

    // A re-dated filing leaves one quarter and joins another.
    [Fact]
    public async Task ARowMovedToAnotherQuarterMovesBoth()
    {
        var moved = await Moved(write =>
            write
                .Set<InstitutionalHolding>()
                .Where(row => row.EquityIssuerId == _land.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.ReportDate, Q2))
        );

        moved.Should().Equal("LAND@06-30", "LAND@06-30/", "LAND@09-30", "LAND@09-30/");
    }

    // The importer's own write: one upsert per filing, whose matched rows update. A re-import of
    // an unchanged book resets its value retries and moves nothing; a restated position moves its
    // keys alone.
    [Fact]
    public async Task AnUpsertMovesOnlyTheRowsItRestated()
    {
        await using (var retried = fixture.CreateDbContext())
            await retried
                .Set<InstitutionalHolding>()
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.ValueRetryCount, 3));
        var unchanged = await Moved(write => Upsert(write, Row(_sea, _first, Q3)));
        var restated = await Moved(write =>
            Upsert(write, Row(_sea, _first, Q3), Row(_land, _first, Q3, shares: 2_000))
        );

        unchanged.Should().BeEmpty();
        restated.Should().Equal("LAND@09-30", "LAND@09-30/");
    }

    [Fact]
    public async Task ADeleteMovesTheKeysOfTheRowsItRemoved()
    {
        var moved = await Moved(write =>
            write
                .Set<InstitutionalHolding>()
                .Where(row => row.ListedTicker == SecondClass)
                .ExecuteDeleteAsync()
        );

        moved.Should().Equal("SEA@09-30", $"SEA@09-30/{SecondClass}");
    }

    // TRUNCATE names no rows, so it moves the table-wide key every 13F version reads.
    [Fact]
    public async Task ATruncateMovesTheTableWideKey()
    {
        var before = await HolderListChangeLog.DigestOf(fixture, HolderListChangeKeys.Positions);
        await using (var write = fixture.CreateDbContext())
            await write.Database.ExecuteSqlRawAsync("""TRUNCATE "InstitutionalHolding" CASCADE""");

        var after = await HolderListChangeLog.DigestOf(fixture, HolderListChangeKeys.Positions);

        after.Should().BeGreaterThan(before);
    }

    private static Task<int> Upsert(
        Equibles.Data.EquiblesFinancialDbContext write,
        params InstitutionalHolding[] rows
    ) =>
        write
            .Set<InstitutionalHolding>()
            .UpsertRange(rows)
            .On(h => new
            {
                h.EquityIssuerId,
                h.InstitutionalHolderId,
                h.ReportDate,
                h.ShareType,
                h.OptionType,
                h.FilingType,
                h.ListedTicker,
            })
            .WhenMatched(
                (existing, incoming) =>
                    new InstitutionalHolding
                    {
                        Value = incoming.Value,
                        Shares = incoming.Shares,
                        FilingDate = incoming.FilingDate,
                        ValueRetryCount = incoming.ValueRetryCount,
                        AccessionNumber = incoming.AccessionNumber,
                    }
            )
            .RunAsync();

    // The keys the write moved, each issuer's and label's at both quarters, in order: an issuer's
    // as TICKER@MM-dd, a label's as TICKER@MM-dd/LABEL, the unlabelled rows' with an empty label.
    private async Task<List<string>> Moved(
        Func<Equibles.Data.EquiblesFinancialDbContext, Task> write
    )
    {
        var keys = (
            from issuer in new[] { _land, _sea, _quiet }
            from date in new[] { Q2, Q3 }
            let name = $"{issuer.Presentation.Listing.Ticker}@{date:MM-dd}"
            from key in new[]
            {
                (name, HolderListChangeKeys.PositionsAt(issuer.Id, date)),
                (name + "/", HolderListChangeKeys.ListingPositionsAt(issuer.Id, date, "")),
                (
                    $"{name}/{SecondClass}",
                    HolderListChangeKeys.ListingPositionsAt(issuer.Id, date, SecondClass)
                ),
            }
            select key
        ).ToList();
        var before = await Digests(keys.Select(key => key.Item2));
        await using (var context = fixture.CreateDbContext())
            await write(context);
        var after = await Digests(keys.Select(key => key.Item2));
        return keys.Where(key => after[key.Item2] != before[key.Item2])
            .Select(key => key.Item1)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private async Task<Dictionary<string, long>> Digests(IEnumerable<string> keys)
    {
        var digests = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var key in keys)
            digests[key] = await HolderListChangeLog.DigestOf(fixture, key);
        return digests;
    }

    private static InstitutionalHolding Row(
        EquityIssuer issuer,
        InstitutionalHolder holder,
        DateOnly reportDate,
        string label = null,
        FilingType filingType = FilingType.Form13F,
        ShareType shareType = ShareType.Shares,
        OptionType? optionType = null,
        long shares = 1_000
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            InstitutionalHolderId = holder.Id,
            ReportDate = reportDate,
            FilingDate = reportDate.AddDays(40),
            FilingType = filingType,
            Shares = shares,
            Value = 50 * shares,
            FiledValue = 50 * shares,
            ShareType = shareType,
            OptionType = optionType,
            ListedTicker = label,
            InvestmentDiscretion = InvestmentDiscretion.Sole,
            AccessionNumber = $"13f-{holder.Cik}-{reportDate:yyyyMMdd}",
        };
}
