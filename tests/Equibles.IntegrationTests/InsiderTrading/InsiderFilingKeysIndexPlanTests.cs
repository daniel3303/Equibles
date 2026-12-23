using System.Data.Common;
using Equibles.CommonStocks.Data.Models;
using Equibles.InsiderTrading.Data;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace Equibles.IntegrationTests.InsiderTrading;

/// <summary>
/// The insider lane of the holder list compares each insider's newest filing with the one before,
/// grouping the issuer's whole actual-share history by insider and filing. A large company has
/// thousands of such rows, and a heap visit per row cost a tenth of a second when its pages were
/// cold, so the read must come from its covering index alone; the exact command is re-run under
/// EXPLAIN against the migrated schema.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class InsiderFilingKeysIndexPlanTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const int Owners = 12;
    private const int Filings = 10;
    private static readonly DateOnly Newest = new(2026, 9, 1);

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task FilingKeys_AreReadFromTheirCoveringIndexOnly()
    {
        var issuer = await Seed();
        var capture = new CommandCapture();
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(capture)
        );

        var keys = await new InsiderTransactionRepository(context)
            .GetFilingKeys(issuer)
            .ToListAsync();

        // Derivative lines and other issuers' filings stay out.
        keys.Should().HaveCount(Owners * Filings);
        var command = capture.Commands.Single(c => c.Text.Contains("\"InsiderTransaction\""));
        var plan = await Explain(command);
        plan.Should()
            .Contain(
                $"Index Only Scan using \"{InsiderTradingModuleConfiguration.IssuerOwnerFilingsIndex}\"",
                plan
            );
    }

    // Twelve insiders with ten filings of two lines each at the issuer, a derivative line in each,
    // and as many filings at three other issuers, so the issuer's rows are a fraction of the table.
    private async Task<Guid> Seed()
    {
        var issuers = Enumerable
            .Range(0, 4)
            .Select(index =>
                Equibles.TestSupport.EquityIssuerSeed.Create(
                    Ticker: $"INS{index}",
                    Name: $"Insider Issuer {index}",
                    Cik: $"000000081{index}"
                )
            )
            .ToList();
        var owners = Enumerable
            .Range(0, Owners)
            .Select(index => new InsiderOwner
            {
                OwnerCik = $"00000009{index:D2}",
                Name = $"Insider {index}",
            })
            .ToList();
        await using (var seed = fixture.CreateDbContext())
        {
            seed.AddRange(issuers);
            seed.AddRange(owners);
            foreach (var issuer in issuers)
            {
                foreach (var (owner, ownerIndex) in owners.Select((owner, index) => (owner, index)))
                {
                    foreach (var filing in Enumerable.Range(0, Filings))
                    {
                        var accession = $"{issuer.Cik}-{ownerIndex:D2}-{filing:D3}";
                        var date = Newest.AddDays(-30 * filing);
                        seed.AddRange(
                            Row(
                                issuer,
                                owner,
                                date,
                                accession,
                                0,
                                InsiderSecurityKind.NonDerivative
                            ),
                            Row(
                                issuer,
                                owner,
                                date,
                                accession,
                                1,
                                InsiderSecurityKind.NonDerivative
                            ),
                            Row(issuer, owner, date, accession, 2, InsiderSecurityKind.Derivative)
                        );
                    }
                }
            }
            await seed.SaveChangesAsync();
        }
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        // Testcontainers runs Postgres with synchronous_commit off; the checkpoint flushes the
        // seed's commit record so VACUUM can mark the pages all-visible for an index-only scan.
        await using (var checkpoint = new NpgsqlCommand("CHECKPOINT;", connection))
            await checkpoint.ExecuteNonQueryAsync();
        await using var vacuum = new NpgsqlCommand(
            "VACUUM (ANALYZE) \"InsiderTransaction\";",
            connection
        );
        await vacuum.ExecuteNonQueryAsync();
        return issuers[0].Id;
    }

    private static InsiderTransaction Row(
        EquityIssuer issuer,
        InsiderOwner owner,
        DateOnly date,
        string accession,
        int order,
        InsiderSecurityKind kind
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            InsiderOwnerId = owner.Id,
            TransactionDate = date,
            FilingDate = date.AddDays(2),
            TransactionCode = TransactionCode.Sale,
            Shares = 100,
            PricePerShare = 50m,
            AcquiredDisposed = AcquiredDisposed.Disposed,
            SharesOwnedAfter = 1_000,
            OwnershipNature = OwnershipNature.Direct,
            SecurityTitle = "Common Stock",
            AccessionNumber = accession,
            TransactionOrder = order,
            SecurityKind = kind,
        };

    private async Task<string> Explain(CapturedCommand command)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using (
            var settings = new NpgsqlCommand(
                "SET enable_seqscan = off; SET enable_bitmapscan = off; "
                    + "SET max_parallel_workers_per_gather = 0;",
                connection
            )
        )
        {
            await settings.ExecuteNonQueryAsync();
        }
        await using var explain = new NpgsqlCommand("EXPLAIN " + command.Text, connection);
        foreach (var parameter in command.Parameters)
        {
            explain.Parameters.Add(parameter.Clone());
        }
        await using var reader = await explain.ExecuteReaderAsync();
        var lines = new List<string>();
        while (await reader.ReadAsync())
        {
            lines.Add(reader.GetString(0));
        }
        return string.Join('\n', lines);
    }

    private sealed record CapturedCommand(string Text, List<NpgsqlParameter> Parameters);

    private sealed class CommandCapture : DbCommandInterceptor
    {
        public List<CapturedCommand> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Commands.Add(
                new CapturedCommand(
                    command.CommandText,
                    command.Parameters.Cast<NpgsqlParameter>().Select(p => p.Clone()).ToList()
                )
            );
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
