using Equibles.InsiderTrading.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Equibles.IntegrationTests.InsiderTrading;

// The schema step behind repeated insider reports.
[Collection(ParadeDbCollection.Name)]
public class InsiderRepeatedReportMigrationTests(ParadeDbFixture fixture)
{
    private const string BeforeColumn = "20261207081447_AddIssuerCoverStatementFileNumberIndex";
    private const string WithColumn = "20261207115054_MarkRepeatedInsiderReports";

    private static readonly string[] CoveringIndexes =
    [
        "IX_InsiderTransaction_TransactionDate_Covering",
        "IX_InsiderTransaction_EquityIssuerId_TransactionDate_Covering",
    ];

    [Fact]
    public async Task MarkRepeatedInsiderReports_RebuildsBothCoveringIndexesAsTheModelDeclaresThem()
    {
        await using var database = await IsolatedMigrationDatabase.Create(fixture, BeforeColumn);
        var context = database.Context;
        var migrator = context.GetService<IMigrator>();

        await migrator.MigrateAsync(WithColumn);

        // Index includes are a design-time annotation the read-optimized runtime model drops.
        var entity = context
            .GetService<IDesignTimeModel>()
            .Model.FindEntityType(typeof(InsiderTransaction))!;
        foreach (var name in CoveringIndexes)
        {
            var includes = entity
                .GetIndexes()
                .Single(index => index.GetDatabaseName() == name)
                .GetIncludeProperties()!;
            includes.Should().Contain(nameof(InsiderTransaction.RepeatOfAccessionNumber));
            (await IndexDefinition(database, name))
                .Should()
                .EndWith(
                    "INCLUDE ("
                        + string.Join(", ", includes.Select(column => $"\"{column}\""))
                        + ")"
                );
        }
        (await IndexNames(database))
            .Should()
            .NotContain(name => name.EndsWith("_CoveringBuild"), "each build was renamed in");

        await migrator.MigrateAsync(BeforeColumn);

        foreach (var name in CoveringIndexes)
            (await IndexDefinition(database, name)).Should().NotContain("RepeatOfAccessionNumber");
    }

    private static async Task<string> IndexDefinition(
        IsolatedMigrationDatabase database,
        string name
    )
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT indexdef FROM pg_indexes WHERE indexname = @name",
            connection
        );
        command.Parameters.AddWithValue("name", name);
        return (string)await command.ExecuteScalarAsync();
    }

    private static async Task<List<string>> IndexNames(IsolatedMigrationDatabase database)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT indexname FROM pg_indexes WHERE tablename = 'InsiderTransaction'",
            connection
        );
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            names.Add(reader.GetString(0));
        return names;
    }
}
