using Npgsql;

namespace Equibles.IntegrationTests.Helpers;

/// <summary>
/// Hands out databases that are some migrations behind the code. The migrations up to there run
/// once, into a template each test copies.
/// </summary>
public sealed class OutdatedDatabaseFixture(ParadeDbFixture server) : IAsyncLifetime
{
    // The migration after this one builds an index on Document concurrently, so a transaction
    // that has written to Document holds a migrator up for as long as a test needs.
    private const string LastApplied = "20261210115652_AddInsiderTradingPlans";
    public const string FirstPending = "20261210115757_AddDocumentTradingPlansReadIndex";

    private readonly List<string> _copies = [];
    private IsolatedMigrationDatabase _template;

    public async Task InitializeAsync() =>
        _template = await IsolatedMigrationDatabase.Create(server, LastApplied);

    public async Task<string> Copy()
    {
        var template = new NpgsqlConnectionStringBuilder(_template.ConnectionString).Database;
        var connectionString = NameOne();
        await Execute(
            server.ConnectionString,
            $"CREATE DATABASE {new NpgsqlConnectionStringBuilder(connectionString).Database} TEMPLATE {template}"
        );
        return connectionString;
    }

    /// <summary>A connection string for a database that does not exist, dropped at the end if a test creates it.</summary>
    public string NameOne()
    {
        var database = $"outdated_{Guid.NewGuid():N}";
        _copies.Add(database);
        return new NpgsqlConnectionStringBuilder(server.ConnectionString)
        {
            Database = database,
            Pooling = false,
        }.ConnectionString;
    }

    public static async Task Execute(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 60 };
        await command.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        foreach (var database in _copies)
        {
            await Execute(
                server.ConnectionString,
                $"DROP DATABASE IF EXISTS {database} WITH (FORCE)"
            );
        }
        if (_template != null)
            await _template.DisposeAsync();
    }
}
