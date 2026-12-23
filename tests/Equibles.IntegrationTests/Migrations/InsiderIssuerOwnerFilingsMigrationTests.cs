using Equibles.IntegrationTests.Helpers;
using Equibles.Migrations.Migrations;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace Equibles.IntegrationTests.Migrations;

[Collection(ParadeDbCollection.Name)]
public class InsiderIssuerOwnerFilingsMigrationTests(ParadeDbFixture fixture)
{
    private const string Index = "IX_InsiderTransaction_IssuerOwnerFilings";
    private const string Aside = Index + "_inv";

    [Fact]
    public async Task ARetryRepairsBothInvalidNamesAndPreservesAValidIndex()
    {
        await using var db = fixture.CreateDbContext();
        var generator = db.GetService<IMigrationsSqlGenerator>();
        var migration = new IndexInsiderIssuerOwnerFilings();
        var up = generator.Generate(migration.UpOperations);
        var down = generator.Generate(migration.DownOperations);
        Assert.All(up.Concat(down), command => Assert.True(command.TransactionSuppressed));

        await using var admin = new NpgsqlConnection(fixture.ConnectionString);
        await admin.OpenAsync();
        var schema = "insider_index_" + Guid.NewGuid().ToString("N");
        await Execute(admin, $"CREATE SCHEMA {schema}");
        try
        {
            var isolated = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
            {
                SearchPath = schema,
            }.ToString();
            await using var worker = new NpgsqlConnection(isolated);
            await using var writer = new NpgsqlConnection(isolated);
            await worker.OpenAsync();
            await writer.OpenAsync();
            await Execute(
                worker,
                """
                CREATE TABLE "InsiderTransaction" (
                    "EquityIssuerId" uuid, "InsiderOwnerId" uuid, "TransactionDate" date,
                    "FilingDate" date, "AccessionNumber" text, "SecurityKind" int
                )
                """
            );
            await using (var held = await writer.BeginTransactionAsync())
            {
                await Execute(writer, """INSERT INTO "InsiderTransaction" ("SecurityKind") VALUES (1)""");
                await Execute(worker, "SET lock_timeout = '150ms'");
                foreach (var name in new[] { Aside, Index })
                {
                    var cancelled = await Assert.ThrowsAsync<PostgresException>(() =>
                        Execute(worker, $"CREATE INDEX CONCURRENTLY \"{name}\" ON \"InsiderTransaction\" (\"TransactionDate\")")
                    );
                    Assert.Equal(PostgresErrorCodes.LockNotAvailable, cancelled.SqlState);
                    Assert.False(await IsValid(worker, name));
                }
                await held.CommitAsync();
            }
            await Execute(worker, "RESET lock_timeout");

            foreach (var command in up)
                await Execute(worker, command.CommandText);
            Assert.True(await IsValid(worker, Index));
            Assert.Null(await IndexOid(worker, Aside));

            var existing = await IndexOid(worker, Index);
            foreach (var command in up)
                await Execute(worker, command.CommandText);
            Assert.Equal(existing, await IndexOid(worker, Index));

            foreach (var command in down)
                await Execute(worker, command.CommandText);
            Assert.Null(await IndexOid(worker, Index));
            Assert.Equal("0", await Scalar(worker, "SHOW lock_timeout"));
        }
        finally
        {
            await Execute(admin, $"DROP SCHEMA {schema} CASCADE");
        }
    }

    private static async Task Execute(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<object> Scalar(NpgsqlConnection connection, string sql, string name = null)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        if (name != null)
            command.Parameters.AddWithValue("name", name);
        var result = await command.ExecuteScalarAsync();
        return result == DBNull.Value ? null : result;
    }

    private static async Task<bool> IsValid(NpgsqlConnection connection, string name) =>
        (bool)await Scalar(
            connection,
            "SELECT indisvalid FROM pg_index WHERE indexrelid = to_regclass(quote_ident(@name))",
            name
        );

    private static Task<object> IndexOid(NpgsqlConnection connection, string name) =>
        Scalar(connection, "SELECT to_regclass(quote_ident(@name))::oid", name);
}
