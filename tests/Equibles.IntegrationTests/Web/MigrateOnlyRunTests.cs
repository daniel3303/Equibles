using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Equibles.IntegrationTests.Helpers;
using Npgsql;

namespace Equibles.IntegrationTests.Web;

/// <summary>
/// The web host's three ways to start: migrate and exit, serve a database another process
/// migrated, and migrate before serving. Run as real processes, since exit codes, ports and a
/// killed client are what the Compose file relies on.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class MigrateOnlyRunTests(OutdatedDatabaseFixture databases)
    : IClassFixture<OutdatedDatabaseFixture>
{
    private const string LaterPending = "20261213144835_IndexNportPositionsByIsinWithoutCusip";
    private const string FirstPendingIndex = "IX_Document_TradingPlansRead";
    private const string BuildFirstPendingIndex =
        $"CREATE INDEX CONCURRENTLY \"{FirstPendingIndex}\" ON \"Document\" "
        + "(\"DocumentType\", \"TradingPlansVersion\", \"ReportingDate\")";
    private const string Waiting = "Another migrator is working on this database";
    private const string NothingPending = "The database has no pending migrations.";

    private static readonly Dictionary<string, string> DoNotMigrate = new()
    {
        ["DatabaseMigrations__ApplyOnStartup"] = "false",
    };

    [Fact]
    public async Task Migrate_PendingMigrations_AppliesThemAndExitsWithoutBindingItsPort()
    {
        var database = await databases.Copy();
        // Held for the whole run: a host that tried to serve would fail on it.
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();

        await using var migrator = WebHostProcess.Migrate(
            database,
            ((IPEndPoint)port.LocalEndpoint).Port
        );

        (await migrator.WaitForExit()).Should().Be(0, migrator.Output);
        migrator
            .Output.Should()
            .MatchRegex(
                $@"Applying migration 1 of \d+: \W?{OutdatedDatabaseFixture.FirstPending}\W"
            );
        var applied = await AppliedMigrations(database);
        applied.Should().Contain(OutdatedDatabaseFixture.FirstPending);
        ReportedAsApplied(migrator).Should().OnlyHaveUniqueItems().And.BeSubsetOf(applied);
        await AssertUpToDate(database);
    }

    [Fact]
    public async Task Migrate_DatabaseThatDoesNotExist_CreatesIt()
    {
        var database = databases.NameOne();

        await using var migrator = WebHostProcess.Migrate(database, FreePort());

        (await migrator.WaitForExit()).Should().Be(0, migrator.Output);
        (await AppliedMigrations(database)).Should().Contain(OutdatedDatabaseFixture.FirstPending);
    }

    [Fact]
    public async Task Migrate_FailingMigration_ExitsNonZeroAndNamesIt()
    {
        var database = await databases.Copy();
        await OnFirstNewTable(database, "RAISE EXCEPTION 'refused by the test';");

        await using var migrator = WebHostProcess.Migrate(database, FreePort());

        (await migrator.WaitForExit()).Should().Be(1, migrator.Output);
        migrator.Output.Should().Contain("refused by the test");
        var failed = Regex.Match(
            migrator.Output,
            @"Migration \W?(?<id>\d{14}_\w+)\W? failed after"
        );
        failed.Success.Should().BeTrue(migrator.Output);
        var applied = await AppliedMigrations(database);
        applied.Should().NotContain(failed.Groups["id"].Value);
        ReportedAsApplied(migrator).Should().NotBeEmpty().And.BeSubsetOf(applied);
    }

    [Fact]
    public async Task Migrate_TwoAtOnce_OneWaitsAndEachMigrationIsAppliedOnce()
    {
        var database = await databases.Copy();
        await using var writer = await HoldUpIndexBuilds(database);

        // The first is inside CREATE INDEX CONCURRENTLY, which waits for every older snapshot: a
        // second one waiting inside the server for the lock would hold one, and neither would end.
        await using var first = WebHostProcess.Migrate(database, FreePort());
        await first.WaitForOutput("Applying migration 1 of");
        await using var second = WebHostProcess.Migrate(database, FreePort());
        await second.WaitForOutput(Waiting);
        await writer.DisposeAsync();

        (await first.WaitForExit()).Should().Be(0, first.Output);
        (await second.WaitForExit()).Should().Be(0, second.Output);
        second.Output.Should().Contain(NothingPending).And.NotContain("Applying migration");
        ReportedAsApplied(first).Should().OnlyHaveUniqueItems();
        await AssertUpToDate(database);
    }

    [Fact]
    public async Task Migrate_AfterOneWasKilledMidIndexBuild_EndsItsSessionAndFinishes()
    {
        var database = await databases.Copy();
        await using var writer = await HoldUpIndexBuilds(database);
        await using var killed = WebHostProcess.Migrate(database, FreePort());
        await killed.WaitForOutput("Applying migration 1 of");
        await WaitForInvalidIndex(database);
        await killed.Kill();
        // PostgreSQL does not notice: the statement goes on without its client.
        (await RunningIndexBuilds(database))
            .Should()
            .Be(1);

        await using var retry = WebHostProcess.Migrate(database, FreePort());
        await retry.WaitForOutput("Dropping index");
        (await RunningIndexBuilds(database)).Should().Be(0);
        await writer.DisposeAsync();

        (await retry.WaitForExit()).Should().Be(0, retry.Output);
        retry.Output.Should().Contain("that an interrupted migrator left running");
        (await InvalidIndexes(database)).Should().Be(0);
        (await ValidIndexes(database, FirstPendingIndex)).Should().Be(1);
        await AssertUpToDate(database);
    }

    [Fact]
    public async Task Migrate_WhileAReleaseWithoutTheLockBuildsTheIndex_StopsAndTheIndexSurvives()
    {
        var database = await databases.Copy();
        await using var writer = await HoldUpIndexBuilds(database);
        var olderRelease = OutdatedDatabaseFixture.Execute(database, BuildFirstPendingIndex);
        await WaitForInvalidIndex(database);

        await using var early = WebHostProcess.Migrate(database, FreePort());
        (await early.WaitForExit()).Should().Be(1, early.Output);
        early
            .Output.Should()
            .Contain($"Another session is building index {FirstPendingIndex}")
            .And.NotContain("Dropping index");
        (await RunningIndexBuilds(database)).Should().Be(1);
        await writer.DisposeAsync();
        await olderRelease;
        (await ValidIndexes(database, FirstPendingIndex)).Should().Be(1);

        // The older release records its migration, and the next run leaves both alone.
        await OutdatedDatabaseFixture.Execute(
            database,
            $"INSERT INTO \"__EFMigrationsHistory\" VALUES ('{OutdatedDatabaseFixture.FirstPending}', '10.0.0')"
        );
        await using var later = WebHostProcess.Migrate(database, FreePort());
        (await later.WaitForExit()).Should().Be(0, later.Output);
        later.Output.Should().NotContain("Dropping index");
        (await ValidIndexes(database, FirstPendingIndex)).Should().Be(1);
    }

    [Fact]
    public async Task Migrate_ValidIndexOfAnUnrecordedMigration_StopsAndKeepsIt()
    {
        var database = await databases.Copy();
        await OutdatedDatabaseFixture.Execute(database, BuildFirstPendingIndex);

        await using var migrator = WebHostProcess.Migrate(database, FreePort());

        (await migrator.WaitForExit()).Should().Be(1, migrator.Output);
        migrator
            .Output.Should()
            .Contain($"Index {FirstPendingIndex} is complete")
            .And.Contain(
                $"migration {OutdatedDatabaseFixture.FirstPending}, which creates it, is not recorded"
            )
            .And.Contain($"DROP INDEX CONCURRENTLY \"{FirstPendingIndex}\";");
        (await ValidIndexes(database, FirstPendingIndex)).Should().Be(1);
        (await AppliedMigrations(database))
            .Should()
            .NotContain(OutdatedDatabaseFixture.FirstPending);
    }

    [Fact]
    public async Task Migrate_IndexThatTurnsValidWhileItWaitsForTheTable_StopsAndKeepsIt()
    {
        var database = await databases.Copy();
        await OutdatedDatabaseFixture.Execute(database, BuildFirstPendingIndex);
        await SetValid(database, FirstPendingIndex, false);
        // What a build holds on its table, without showing up as one in the progress view.
        await using var builder = new NpgsqlConnection(database);
        await builder.OpenAsync();
        await using var hold = new NpgsqlCommand(
            "BEGIN; LOCK TABLE \"Document\" IN SHARE UPDATE EXCLUSIVE MODE;",
            builder
        );
        await hold.ExecuteNonQueryAsync();

        await using var migrator = WebHostProcess.Migrate(database, FreePort());
        await migrator.WaitForOutput("Waiting for another session to finish");
        await SetValid(database, FirstPendingIndex, true);
        await builder.DisposeAsync();

        (await migrator.WaitForExit()).Should().Be(1, migrator.Output);
        migrator.Output.Should().Contain($"Index {FirstPendingIndex} is complete");
        (await ValidIndexes(database, FirstPendingIndex)).Should().Be(1);
    }

    [Fact]
    public async Task Migrate_LeftoverARunSetAsideAndDidNotDrop_IsDropped()
    {
        var database = await databases.Copy();
        await OutdatedDatabaseFixture.Execute(database, BuildFirstPendingIndex);
        await SetValid(database, FirstPendingIndex, false);
        await OutdatedDatabaseFixture.Execute(
            database,
            $"ALTER INDEX \"{FirstPendingIndex}\" RENAME TO \"{FirstPendingIndex}_inv\""
        );

        await using var migrator = WebHostProcess.Migrate(database, FreePort());

        (await migrator.WaitForExit()).Should().Be(0, migrator.Output);
        (await InvalidIndexes(database)).Should().Be(0);
        (await ValidIndexes(database, FirstPendingIndex)).Should().Be(1);
    }

    [Fact]
    public async Task Migrate_StatementLongerThanTheClientsTimeout_Finishes()
    {
        var database = await databases.Copy();
        await OnFirstNewTable(database, "PERFORM pg_sleep(5);");
        var impatient = new NpgsqlConnectionStringBuilder(database) { CommandTimeout = 2 };

        await using var migrator = WebHostProcess.Migrate(impatient.ConnectionString, FreePort());

        (await migrator.WaitForExit()).Should().Be(0, migrator.Output);
        await AssertUpToDate(database);
    }

    [Fact]
    public async Task Migrate_StatementLongerThanTheConfiguredTimeout_ExitsNonZero()
    {
        var database = await databases.Copy();
        await OnFirstNewTable(database, "PERFORM pg_sleep(30);");

        await using var migrator = WebHostProcess.Migrate(
            database,
            FreePort(),
            new() { ["DatabaseMigrations__CommandTimeoutSeconds"] = "2" }
        );

        (await migrator.WaitForExit()).Should().Be(1, migrator.Output);
        migrator.Output.Should().Contain("failed after").And.Contain("Timeout");
    }

    [Fact]
    public async Task Serve_SetNotToMigrateWithMigrationsPending_ExitsNamingThem()
    {
        var database = await databases.Copy();

        await using var web = WebHostProcess.Serve(database, FreePort(), DoNotMigrate);

        (await web.WaitForExit()).Should().Be(1, web.Output);
        web.Output.Should()
            .Contain("migration(s) behind this build")
            .And.Contain(OutdatedDatabaseFixture.FirstPending)
            .And.Contain(LaterPending)
            .And.Contain("docker compose up -d --build");
        (await AppliedMigrations(database))
            .Should()
            .NotContain(OutdatedDatabaseFixture.FirstPending);
    }

    [Fact]
    public async Task Serve_SetNotToMigrateWithNothingPending_Serves()
    {
        var database = await databases.Copy();
        await using var migrator = WebHostProcess.Migrate(database, FreePort());
        (await migrator.WaitForExit()).Should().Be(0, migrator.Output);

        await using var web = WebHostProcess.Serve(database, FreePort(), DoNotMigrate);

        await web.WaitUntilHealthy();
    }

    [Fact]
    public async Task Serve_ByDefault_MigratesBeforeItServes()
    {
        var database = await databases.Copy();

        await using var web = WebHostProcess.Serve(database, FreePort());

        await web.WaitUntilHealthy();
        await AssertUpToDate(database);
    }

    private static async Task AssertUpToDate(string database)
    {
        await using var check = WebHostProcess.Migrate(database, FreePort());
        (await check.WaitForExit()).Should().Be(0, check.Output);
        check.Output.Should().Contain(NothingPending);
    }

    private static List<string> ReportedAsApplied(WebHostProcess migrator) =>
        Regex
            .Matches(migrator.Output, @"Applied migration \W?(?<id>\d{14}_\w+)\W? in")
            .Select(match => match.Groups["id"].Value)
            .ToList();

    private static async Task<List<string>> AppliedMigrations(string database)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\"",
            connection
        );
        await using var reader = await command.ExecuteReaderAsync();
        var applied = new List<string>();
        while (await reader.ReadAsync())
        {
            applied.Add(reader.GetString(0));
        }
        return applied;
    }

    // Runs a statement inside whichever pending migration first creates a table, the second table
    // of the run: Entity Framework begins by asking for its history table.
    private static Task OnFirstNewTable(string database, string statement) =>
        OutdatedDatabaseFixture.Execute(
            database,
            $"""
            CREATE SEQUENCE test_tables_created;
            CREATE FUNCTION test_on_table_created() RETURNS event_trigger LANGUAGE plpgsql AS $body$
            BEGIN
                IF nextval('public.test_tables_created') = 2 THEN
                    {statement}
                END IF;
            END $body$;
            CREATE EVENT TRIGGER test_table_created ON ddl_command_start
                WHEN TAG IN ('CREATE TABLE') EXECUTE FUNCTION test_on_table_created();
            """
        );

    // An open transaction that has written to the table, which a concurrent build on it waits for.
    private static async Task<NpgsqlConnection> HoldUpIndexBuilds(string database)
    {
        var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "BEGIN; LOCK TABLE \"Document\" IN ROW EXCLUSIVE MODE;",
            connection
        );
        await command.ExecuteNonQueryAsync();
        return connection;
    }

    private static async Task WaitForInvalidIndex(string database)
    {
        for (var attempt = 0; await InvalidIndexes(database) == 0; attempt++)
        {
            attempt.Should().BeLessThan(600, "the index build should have begun");
            await Task.Delay(200);
        }
    }

    private static Task<long> InvalidIndexes(string database) =>
        Count(database, "SELECT count(*) FROM pg_index WHERE NOT indisvalid");

    private static Task<long> ValidIndexes(string database, string name) =>
        Count(
            database,
            $"SELECT count(*) FROM pg_index WHERE indexrelid = to_regclass('\"{name}\"') AND indisvalid"
        );

    private static Task SetValid(string database, string name, bool valid) =>
        OutdatedDatabaseFixture.Execute(
            database,
            $"UPDATE pg_index SET indisvalid = {valid} WHERE indexrelid = to_regclass('\"{name}\"')"
        );

    private static Task<long> RunningIndexBuilds(string database) =>
        Count(
            database,
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() "
                + "AND state = 'active' AND query LIKE 'CREATE INDEX CONCURRENTLY%'"
        );

    private static async Task<long> Count(string database, string sql)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)await command.ExecuteScalarAsync();
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
