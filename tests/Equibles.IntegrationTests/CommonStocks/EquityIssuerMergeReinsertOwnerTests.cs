using Equibles.CommonStocks.BusinessLogic.Merge;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Equibles.IntegrationTests.CommonStocks;

/// <summary>
/// A row a merge lifts out and inserts again must take the key it moves to. The table's one owner column holds an
/// issuer key, which a merge moves, or a listing key, which a successor fold moves.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class EquityIssuerMergeReinsertOwnerTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private const string Table = "MergeProbeOwner";
    private const string DefaultOwner = "00000000-0000-0000-0000-000000000001";

    private bool _listing;
    private Guid _retired;
    private Guid _survivor;
    private Guid _evidence;
    private Guid _from;
    private Guid _to;

    private string Owner => _listing ? "EquityListingId" : "EquityIssuerId";

    public override async Task DisposeAsync()
    {
        await Execute($"DROP TABLE IF EXISTS \"{Table}\"");
        await base.DisposeAsync();
    }

    // The retired owner holds codes a and b, and the survivor a, so a is a duplicate and b moves.
    private async Task Seed(bool listing, string owner, bool rows = true)
    {
        _listing = listing;
        var retired = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: listing ? "NEW" : "OLD",
            Name: "Retired",
            Cik: listing ? "0000000002" : null
        );
        retired.Presentation.Listing.MarketIdentifierCode = "XNAS";
        var survivor = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "NEW",
            Name: "Kept",
            Cik: "0000000001"
        );
        var evidence = new EquityDirectorySourceRecord
        {
            Source = "gleif-isin",
            SourceRecordKey = "XS0000000001",
            PayloadHash = Guid.NewGuid().ToString("N"),
            PayloadJson = "{}",
        };
        DbContext.AddRange(retired, survivor, evidence);
        await DbContext.SaveChangesAsync();
        (_retired, _survivor, _evidence) = (retired.Id, survivor.Id, evidence.Id);
        (_from, _to) = listing
            ? (retired.Presentation.EquityListingId, survivor.Presentation.EquityListingId)
            : (retired.Id, survivor.Id);
        DbContext.ChangeTracker.Clear();
        await Execute(
            $"""
            DROP TABLE IF EXISTS "{Table}";
            CREATE TABLE "{Table}" ("Id" uuid PRIMARY KEY DEFAULT gen_random_uuid(), "HeldBy" uuid,
                "Code" text NOT NULL, "Note" text, "Verdict" text DEFAULT 'unjudged',
                "{Owner}" {owner}, UNIQUE ("{Owner}", "Code"));
            """
        );
        if (!rows)
            return;
        var written = owner.Contains("GENERATED") ? "HeldBy" : Owner;
        await Execute(
            $"""
            INSERT INTO "{Table}" ("{written}", "Code", "Note", "Verdict")
            VALUES ('{_from}', 'a', 'old', 'confirmed'), ('{_from}', 'b', 'old', 'confirmed'),
                ('{_to}', 'a', 'new', 'confirmed');
            """
        );
    }

    private async Task Execute(string sql)
    {
        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<List<string>> Rows()
    {
        await using var context = Fixture.CreateDbContext();
        var rows = await context
            .Database.SqlQueryRaw<string>(
                $"SELECT concat_ws(' ', coalesce(\"{Owner}\"::text, 'nobody'), \"Code\", \"Note\", \"Verdict\") AS \"Value\" FROM \"{Table}\""
            )
            .ToListAsync();
        var named = new List<string>();
        foreach (var row in rows)
            named.Add(row.Replace(_from.ToString(), "retired").Replace(_to.ToString(), "survivor"));
        named.Sort(StringComparer.Ordinal);
        return named;
    }

    private async Task<(bool RetiredExists, bool Audited)> Merged()
    {
        await using var context = Fixture.CreateDbContext();
        return (
            await context.Set<EquityIssuer>().AnyAsync(row => row.Id == _retired),
            await context.Set<EquityIssuerMerge>().AnyAsync()
        );
    }

    private sealed class HostRules(EquityReferenceRule rule, bool listing) : IEquityReferenceRules
    {
        public IEnumerable<EquityReferenceRule> Rules => listing ? [] : [rule];
        public IEnumerable<EquityReferenceRule> ListingRules => listing ? [rule] : [];
    }

    private Task<EquityIssuerMergeReport> Merge(bool execute, bool reinsert, params string[] resets)
    {
        var rule = new EquityReferenceRule(Table)
        {
            OnCollision = EquityReferenceCollision.KeepSurvivor,
            Reinsert = reinsert,
            ReinsertResets = resets,
        };
        var manager = new EquityIssuerMergeManager(
            DbContext,
            new EquityIssuerRepository(DbContext),
            [new HostRules(rule, _listing)]
        );
        return manager.Merge(
            new EquityIssuerMergeRequest
            {
                RetiredIssuerId = _retired,
                SurvivingIssuerId = _survivor,
                EvidenceKind = "gleif-related-isin",
                EvidenceSourceRecordIds = [_evidence],
                MergedBy = "operator@example.org",
                SuccessorFold = _listing,
                Execute = execute,
            }
        );
    }

    [Theory]
    [InlineData("uuid", true, false)]
    [InlineData("uuid", true, true)]
    [InlineData("uuid DEFAULT '" + DefaultOwner + "'", true, false)]
    [InlineData("uuid DEFAULT '" + DefaultOwner + "'", true, true)]
    [InlineData("uuid GENERATED ALWAYS AS (\"HeldBy\") STORED", false, false)]
    [InlineData("uuid GENERATED ALWAYS AS (\"HeldBy\") STORED", false, true)]
    public async Task AnOwnerTheReinsertionCannotAssignRefusesTheMerge(
        string owner,
        bool reset,
        bool listing
    )
    {
        await Seed(listing, owner);
        var before = await Rows();

        foreach (var execute in new[] { true, false })
        {
            var report = await Merge(execute, reinsert: true, reset ? [Owner] : []);

            (await Rows()).Should().Equal(before);
            (await Merged()).Should().Be((true, false));
            report.Executed.Should().BeFalse();
            report
                .Refusals.Should()
                .ContainSingle()
                .Which.Should()
                .Contain($"{Table}.{Owner}")
                .And.Contain("re-inserted");
            report.Changes.Should().NotContain(change => change.Table == Table);
            report.Remaps.Should().NotContain(remap => remap.Table == Table);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AResetOfAnotherColumnTakesItsDefaultAndTheRowItsNewOwner(bool listing)
    {
        await Seed(listing, "uuid");
        var before = await Rows();

        var preview = await Merge(execute: false, reinsert: true, "Verdict");
        preview.Refusals.Should().BeEmpty();
        (await Rows()).Should().Equal(before);

        var report = await Merge(execute: true, reinsert: true, "Verdict");

        report.Refusals.Should().BeEmpty();
        report.Executed.Should().BeTrue();
        foreach (var each in new[] { preview, report })
        {
            var change = each.Changes.Should().ContainSingle(row => row.Table == Table).Subject;
            change.Moved.Should().Be(1);
            change.DroppedDuplicates.Should().Be(1);
        }
        (await Rows()).Should().Equal("survivor a new confirmed", "survivor b old unjudged");
        (await Merged()).Should().Be((false, true));
    }

    // Resets belong to a re-insertion, so a rule that only updates its rows moves them whatever it names.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUpdatedOwnerMovesWhateverTheResetsName(bool listing)
    {
        await Seed(listing, "uuid");

        var report = await Merge(execute: true, reinsert: false, Owner, "Verdict");

        report.Refusals.Should().BeEmpty();
        (await Rows()).Should().Equal("survivor a new confirmed", "survivor b old confirmed");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATableWithoutRetiredRowsIsNotAsked(bool listing)
    {
        await Seed(listing, "uuid", rows: false);

        var report = await Merge(execute: true, reinsert: true, Owner);

        report.Refusals.Should().BeEmpty();
        report.Executed.Should().BeTrue();
    }
}
