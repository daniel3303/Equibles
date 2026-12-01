using Equibles.IntegrationTests.Helpers;
using Equibles.Web;
using Npgsql;

namespace Equibles.IntegrationTests.Web;

[Collection(ParadeDbCollection.Name)]
public class ProgramFindSearchExtensionAheadOfImageTests
{
    private readonly ParadeDbFixture _fixture;

    public ProgramFindSearchExtensionAheadOfImageTests(ParadeDbFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task ExtensionNewerThanTheImage_NamesTheImageToRun()
    {
        // The installed version is per database, so a scratch one keeps the shared database as is.
        var database = $"image_check_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(_fixture.ConnectionString);
        await admin.OpenAsync();
        await Execute(admin, $"CREATE DATABASE {database}");
        try
        {
            var scratch = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
            {
                Database = database,
                Pooling = false,
            };
            await using var connection = new NpgsqlConnection(scratch.ToString());
            await connection.OpenAsync();

            await Execute(connection, "CREATE EXTENSION IF NOT EXISTS pg_search");
            (await Program.FindSearchExtensionAheadOfImage(connection)).Should().BeNull();

            await Execute(
                connection,
                "UPDATE pg_extension SET extversion = '99.0.0' WHERE extname = 'pg_search'"
            );
            (await Program.FindSearchExtensionAheadOfImage(connection))
                .Should()
                .Contain("PARADEDB_IMAGE=paradedb/paradedb:99.0.0-pg18");
        }
        finally
        {
            await Execute(admin, $"DROP DATABASE IF EXISTS {database} WITH (FORCE)");
        }
    }

    private static async Task Execute(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
