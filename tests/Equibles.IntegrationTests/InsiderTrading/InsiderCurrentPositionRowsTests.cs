using System.Data.Common;
using Equibles.CommonStocks.Data.Models;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace Equibles.IntegrationTests.InsiderTrading;

/// <summary>
/// The rows of each insider's newest filing at an issuer, read on PostgreSQL, where the newest
/// row is ranked in SQL: a row without an accession number sorts ahead of one with it, which an
/// in-memory provider does not reproduce. The commands are re-run under EXPLAIN to prove the two
/// reads stay keyed: ranking every row of the issuer, or joining its rows back on the insider
/// alone, re-read whole histories and took a fifth of a second on a large company.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class InsiderCurrentPositionRowsTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private static readonly DateOnly Newest = new(2026, 3, 10);

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task GetCurrentPositionRows_ReturnsEachInsidersNewestFilingAtThisIssuerOnly()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "LAND",
            Name: "Land Corp.",
            Cik: "0000000801"
        );
        var other = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "OTHR",
            Name: "Other Corp.",
            Cik: "0000000802"
        );
        var fund = Owner("0000000901", "Joint Fund");
        var manager = Owner("0000000902", "Joint Manager");
        var paper = Owner("0000000903", "Paper Filer");
        var busy = Owner("0000000904", "Busy Holder");
        var optionee = Owner("0000000905", "Optionee");
        await using (var seed = fixture.CreateDbContext())
        {
            seed.AddRange(issuer, other, fund, manager, paper, busy, optionee);
            seed.AddRange(
                // One filing reported by two owners: each keeps only their own lines of it.
                Row(issuer, fund, Newest, "0000000901-26-000002", 0),
                Row(issuer, fund, Newest, "0000000901-26-000002", 1),
                Row(issuer, manager, Newest, "0000000901-26-000002", 2),
                // The manager filed alone since: their line of the joint filing is history, while
                // the fund's lines of it are still the fund's position.
                Row(issuer, manager, Newest.AddDays(5), "0000000902-26-000005", 0),
                Row(issuer, fund, Newest.AddMonths(-3), "0000000901-25-000009", 0),
                // The same day filed twice, once on paper: the row without an accession number
                // ranks first, and it alone is the position.
                Row(issuer, paper, Newest, null, 0),
                Row(issuer, paper, Newest, "0000000903-26-000001", 0),
                // Later filings at another issuer never displace this issuer's newest one.
                Row(issuer, busy, Newest.AddMonths(-6), "0000000904-25-000004", 0),
                Row(issuer, busy, Newest.AddMonths(-6), "0000000904-25-000004", 1),
                Row(issuer, busy, Newest.AddMonths(-9), "0000000904-25-000001", 0),
                Row(other, busy, Newest, "0000000904-26-000007", 0),
                Row(other, busy, Newest, "0000000904-26-000007", 1),
                // A later option grant is another balance, never the share position.
                Row(issuer, optionee, Newest.AddMonths(-1), "0000000905-26-000001", 0),
                Row(
                    issuer,
                    optionee,
                    Newest,
                    "0000000905-26-000003",
                    0,
                    InsiderSecurityKind.Derivative
                )
            );
            await seed.SaveChangesAsync();
        }

        var capture = new CommandCapture();
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(capture)
        );
        var rows = await new InsiderOwnershipPositionCalculator(
            new InsiderTransactionRepository(context)
        ).GetCurrentPositionRows(issuer);

        rows.Select(row => (row.InsiderOwner.Name, row.AccessionNumber, row.TransactionOrder))
            .Should()
            .BeEquivalentTo(
                new[]
                {
                    ("Joint Fund", "0000000901-26-000002", 0),
                    ("Joint Fund", "0000000901-26-000002", 1),
                    ("Joint Manager", "0000000902-26-000005", 0),
                    ("Paper Filer", (string)null, 0),
                    ("Busy Holder", "0000000904-25-000004", 0),
                    ("Busy Holder", "0000000904-25-000004", 1),
                    ("Optionee", "0000000905-26-000001", 0),
                }
            );
        var commands = capture
            .Commands.Where(c => c.Text.Contains("\"InsiderTransaction\""))
            .ToList();
        commands
            .Should()
            .HaveCount(3, "the newest days, the families of those filings, their rows");
        var newestDays = await Explain(commands[0]);
        newestDays.Should().NotContain("WindowAgg", newestDays);
        JoinConditions(newestDays)
            .Should()
            .NotBeEmpty(newestDays)
            .And.OnlyContain(condition => condition.Contains("\"TransactionDate\""), newestDays);
        var filingRows = await Explain(commands[2]);
        Scans(filingRows).Should().Be(1, filingRows);
    }

    // The two reads share one snapshot, as the single statement they replaced did: a filing
    // replayed between them still answers both, and its insider stays on the list.
    [Fact]
    public async Task GetCurrentPositionRows_AFilingReplacedBetweenTheTwoReads_KeepsItsInsider()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "LAND",
            Name: "Land Corp.",
            Cik: "0000000801"
        );
        var holder = Owner("0000000906", "Replayed Holder");
        await using (var seed = fixture.CreateDbContext())
        {
            seed.AddRange(issuer, holder);
            seed.AddRange(
                Row(issuer, holder, Newest, null, 0),
                Row(issuer, holder, Newest.AddMonths(-3), "0000000906-25-000001", 0)
            );
            await seed.SaveChangesAsync();
        }

        var replay = new ReplayBeforeSecondRead(fixture.ConnectionString);
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(replay)
        );
        var rows = await new InsiderOwnershipPositionCalculator(
            new InsiderTransactionRepository(context)
        ).GetCurrentPositionRows(issuer);

        replay.Deleted.Should().Be(1);
        rows.Should().ContainSingle().Which.AccessionNumber.Should().BeNull();
    }

    // Deletes the paper-filed row from another connection just before the second read runs.
    private sealed class ReplayBeforeSecondRead(string connectionString) : DbCommandInterceptor
    {
        private int _reads;

        public int Deleted { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (command.CommandText.Contains("\"InsiderTransaction\"") && ++_reads == 2)
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(cancellationToken);
                await using var delete = new NpgsqlCommand(
                    "DELETE FROM \"InsiderTransaction\" WHERE \"AccessionNumber\" IS NULL",
                    connection
                );
                Deleted = await delete.ExecuteNonQueryAsync(cancellationToken);
            }
            return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    // The conditions joining the insider-transaction rows to each insider's newest day.
    private static List<string> JoinConditions(string plan) =>
        plan.Split('\n')
            .Select(line => line.Trim())
            .Where(line =>
                (
                    line.StartsWith("Hash Cond:")
                    || line.StartsWith("Merge Cond:")
                    || line.StartsWith("Join Filter:")
                    || line.StartsWith("Index Cond:")
                ) && line.Contains("\"InsiderOwnerId\"")
            )
            .ToList();

    private static int Scans(string plan) =>
        plan.Split('\n').Count(line => line.Contains(" on \"InsiderTransaction\""));

    private static InsiderOwner Owner(string cik, string name) =>
        new() { OwnerCik = cik, Name = name };

    private static InsiderTransaction Row(
        EquityIssuer issuer,
        InsiderOwner owner,
        DateOnly date,
        string accession,
        int order,
        InsiderSecurityKind kind = InsiderSecurityKind.NonDerivative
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
