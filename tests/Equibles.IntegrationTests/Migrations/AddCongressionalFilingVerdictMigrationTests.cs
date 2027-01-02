using Equibles.Congress.Data.Models;
using Equibles.Congress.HostedService.Services;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Equibles.IntegrationTests.Migrations;

[Collection(ParadeDbCollection.Name)]
public class AddCongressionalFilingVerdictMigrationTests(ParadeDbFixture fixture)
{
    private const string BeforeMigration = "20270101220541_IndexLegacyCombinedStatementEvidence";
    private const CongressionalFilingKind House =
        CongressionalFilingKind.HousePeriodicTransactionReport;
    private const CongressionalFilingKind Senate =
        CongressionalFilingKind.SenatePeriodicTransactionReport;

    [Fact]
    public async Task Up_LegacyRowsAndInsertsDefaultToUnknown_AndLedgerReplayUpdatesSameRow()
    {
        await using var database = await IsolatedMigrationDatabase.Create(fixture, BeforeMigration);
        var context = database.Context;
        var filedOn = new DateOnly(2024, 1, 15);
        var existingId = Guid.NewGuid();
        var legacyWriterId = Guid.NewGuid();
        await InsertLegacyFiling(context, existingId, "existing", filedOn);

        await context.GetService<IMigrator>().MigrateAsync();
        await InsertLegacyFiling(context, legacyWriterId, "legacy-writer", filedOn);

        var rows = context.Set<CongressionalFilingRecord>().AsNoTracking();
        var initial = await rows.ToDictionaryAsync(row => row.Id, row => row.Verdict);
        initial.Should().BeEquivalentTo(
            new Dictionary<Guid, CongressionalFilingVerdict>
            {
                [existingId] = CongressionalFilingVerdict.Unknown,
                [legacyWriterId] = CongressionalFilingVerdict.Unknown,
            }
        );

        var scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(EquiblesFinancialDbContext), context)
        );
        var ledger = new CongressionalFilingLedger(scopeFactory);
        await ledger.RecordProcessed(
            House,
            [
                new("existing", filedOn, 0, Verdict: CongressionalFilingVerdict.UnreadablePaper),
                new("readable-zero", filedOn, 0, Verdict: CongressionalFilingVerdict.Parsed),
            ],
            CancellationToken.None,
            parserVersion: 11
        );
        await ledger.RecordProcessed(
            Senate,
            [new("existing", filedOn, 0)],
            CancellationToken.None,
            parserVersion: 7
        );

        var replayed = await rows.SingleAsync(row => row.Id == existingId);
        replayed.SourceId.Should().Be("existing");
        replayed.Kind.Should().Be(House);
        replayed.Verdict.Should().Be(CongressionalFilingVerdict.UnreadablePaper);
        replayed.ParserVersion.Should().Be(11);
        replayed.ItemCount.Should().Be(0);
        var zero = await rows.SingleAsync(row =>
            row.Kind == House && row.SourceId == "readable-zero"
        );
        zero.Verdict.Should().Be(CongressionalFilingVerdict.Parsed);
        zero.ItemCount.Should().Be(0);
        var senate = await rows.SingleAsync(row => row.Kind == Senate && row.SourceId == "existing");
        senate.Verdict.Should().Be(CongressionalFilingVerdict.Unknown);
    }

    private static Task InsertLegacyFiling(
        EquiblesFinancialDbContext context,
        Guid id,
        string sourceId,
        DateOnly filedOn
    ) =>
        context.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "CongressionalFilingRecord"
                ("Id", "Kind", "SourceId", "FilingDate", "ItemCount", "ParserVersion", "CreationTime")
            VALUES ({id}, {(int)House}, {sourceId}, {filedOn}, 0, 10, now())
            """
        );
}
