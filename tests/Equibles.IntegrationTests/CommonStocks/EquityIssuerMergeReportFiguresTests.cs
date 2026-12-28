using System.Text.Json;
using Equibles.CommonStocks.BusinessLogic.Merge;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Equibles.IntegrationTests.CommonStocks;

/// <summary>
/// A host's second table of report figures, without a foreign key to the issuer, takes part in an issuer merge as
/// FinancialFact does, and a host's guard checks its own policy inside the merge's transaction.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class EquityIssuerMergeReportFiguresTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    // Nothing but quoting makes this name safe in a statement.
    private const string Table = "MergeProbe\"{0}Figure";
    private const string Quoted = "\"MergeProbe\"\"{0}Figure\"";
    private const string HomeForm = "Home annual report";
    private const string FactTable = "FinancialFact";
    private static readonly DateOnly Covered = new(2024, 12, 31);
    private static readonly DateOnly Later = new(2025, 12, 31);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private Guid _retired;
    private Guid _survivor;
    private Guid _evidence;
    private Guid _concept;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await Execute(
            $"""
            DROP TABLE IF EXISTS {Quoted};
            CREATE TABLE {Quoted} ("Id" uuid PRIMARY KEY DEFAULT gen_random_uuid(),
                "EquityIssuerId" uuid NOT NULL, "Line" text NOT NULL, "PeriodEnd" date,
                "AccessionNumber" varchar(64), "Form" varchar(64), "Value" numeric NOT NULL,
                UNIQUE ("EquityIssuerId", "Line", "PeriodEnd"));
            """
        );
        var retired = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "OLD", Name: "Retired");
        var survivor = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "NEW", Name: "Kept");
        retired.FiscalYearEndMonth = 3;
        retired.FiscalYearEndDay = 31;
        var evidence = new EquityDirectorySourceRecord
        {
            Source = "gleif-isin",
            SourceRecordKey = "XS0000000001",
            PayloadHash = Guid.NewGuid().ToString("N"),
            PayloadJson = "{}",
        };
        var concept = new FinancialConcept { Taxonomy = FactTaxonomy.IfrsFull, Tag = "Revenue" };
        DbContext.AddRange(retired, survivor, evidence, concept);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        (_retired, _survivor) = (retired.Id, survivor.Id);
        (_evidence, _concept) = (evidence.Id, concept.Id);
    }

    public override async Task DisposeAsync()
    {
        await Execute($"DROP TABLE IF EXISTS {Quoted}");
        await base.DisposeAsync();
    }

    private EquityIssuerMergeManager Manager(
        IEquityIssuerMergeGuard guard = null,
        EquityReferenceRule rule = null
    ) =>
        new(
            DbContext,
            new EquityIssuerRepository(DbContext),
            [new HostRules(rule ?? new EquityReferenceRule(Table) { ReportFigures = true })],
            mergeGuards: guard == null ? null : [guard]
        );

    private sealed class HostRules(EquityReferenceRule rule) : IEquityReferenceRules
    {
        public IEnumerable<EquityReferenceRule> Rules { get; } = [rule];
    }

    private sealed class Guard(
        Func<
            EquiblesFinancialDbContext,
            EquityIssuerMergeRequest,
            int,
            CancellationToken,
            Task<IReadOnlyList<string>>
        > check
    ) : IEquityIssuerMergeGuard
    {
        public Task<IReadOnlyList<string>> Refusals(
            EquiblesFinancialDbContext context,
            EquityIssuerMergeRequest request,
            int withdrawnFigures,
            CancellationToken cancellationToken
        ) => check(context, request, withdrawnFigures, cancellationToken);
    }

    private EquityIssuerMergeRequest Request(
        bool execute = true,
        string[] prefixes = null,
        string[] forms = null,
        DateOnly? through = null,
        bool successorFold = false
    ) =>
        new()
        {
            RetiredIssuerId = _retired,
            SurvivingIssuerId = _survivor,
            EvidenceKind = "gleif-related-isin",
            EvidenceSourceRecordIds = [_evidence],
            MergedBy = "operator@example.org",
            WithdrawnFactPrefixes = prefixes ?? [],
            WithdrawnFactForms = forms ?? [],
            SurvivorFiguresGovernThrough = through,
            SuccessorFold = successorFold,
            Execute = execute,
        };

    private async Task Execute(string sql, params object[] values)
    {
        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values)
            command.Parameters.Add(new NpgsqlParameter { Value = value ?? DBNull.Value });
        await command.ExecuteNonQueryAsync();
    }

    private const string InsertFigure =
        $"INSERT INTO {Quoted} (\"EquityIssuerId\", \"AccessionNumber\", \"PeriodEnd\", \"Form\", \"Line\", \"Value\") VALUES ($1, $2, $3, $4, 'Revenue', 7)";

    private Task Figure(Guid issuer, string accession, DateOnly? end, string form = HomeForm) =>
        Execute(InsertFigure, issuer, accession, end, form);

    // Every figure as "owner accession", the second table's in the same form.
    private async Task<List<string>> Figures()
    {
        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT \"EquityIssuerId\", \"AccessionNumber\", \"Value\" FROM {Quoted}",
            connection
        );
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            reader.GetDecimal(2).Should().Be(7m, "a merge never changes a figure");
            rows.Add($"{Owner(reader.GetGuid(0))} {reader.GetString(1)}");
        }
        rows.Sort(StringComparer.Ordinal);
        return rows;
    }

    private string Owner(Guid issuer) =>
        issuer == _retired ? "retired"
        : issuer == _survivor ? "survivor"
        : "unknown";

    private async Task<List<string>> Facts()
    {
        await using var context = Fixture.CreateDbContext();
        return (await context.Set<FinancialFact>().ToListAsync())
            .Select(fact => $"{Owner(fact.EquityIssuerId)} {fact.AccessionNumber}")
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private async Task Fact(Guid issuer, string accession, DateOnly end)
    {
        await using var context = Fixture.CreateDbContext();
        context.Add(
            new FinancialFact
            {
                EquityIssuerId = issuer,
                FinancialConceptId = _concept,
                Unit = "EUR",
                Value = 1m,
                PeriodType = FactPeriodType.Duration,
                PeriodStart = end.AddYears(-1).AddDays(1),
                PeriodEnd = end,
                FiscalYear = end.Year,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                Form = DocumentType.EsefAnnualReport,
                FiledDate = end.AddDays(60),
                AccessionNumber = accession,
                DimensionsKey = "",
            }
        );
        await context.SaveChangesAsync();
    }

    private async Task<(bool RetiredExists, int? SurvivorYearEnd, bool Audited)> Issuers()
    {
        await using var context = Fixture.CreateDbContext();
        return (
            await context.Set<EquityIssuer>().AnyAsync(row => row.Id == _retired),
            await context
                .Set<EquityIssuer>()
                .Where(row => row.Id == _survivor)
                .Select(row => row.FiscalYearEndMonth)
                .SingleAsync(),
            await context.Set<EquityIssuerMerge>().AnyAsync()
        );
    }

    private static readonly (bool, int?, bool) Untouched = (true, null, false);

    [Fact]
    public async Task FiguresOnlyTheSecondTableHoldsFollowWithTheirFiscalCalendar()
    {
        await Figure(_retired, "HOME-1", Covered);
        await Figure(_retired, "HOME-2", Later);

        var report = await Manager().Merge(Request());

        report.Refusals.Should().BeEmpty();
        report.Executed.Should().BeTrue();
        report.WithdrawnFacts.Should().Be(0);
        report.Withdrawals.Should().BeEmpty();
        report.Changes.Should().ContainSingle(row => row.Table == Table).Which.Moved.Should().Be(2);
        (await Figures()).Should().Equal("survivor HOME-1", "survivor HOME-2");
        (await Issuers()).Should().Be((false, 3, true));
    }

    [Fact]
    public async Task AnEmptySecondTableChangesNothing()
    {
        await Fact(_survivor, "SURVIVOR-1", Later);

        var report = await Manager().Merge(Request());

        report.Refusals.Should().BeEmpty();
        report.Executed.Should().BeTrue();
        report.Withdrawals.Should().BeEmpty();
        report.Changes.Should().NotContain(row => row.Table == Table || row.Table == FactTable);
        (await Issuers()).Should().Be((false, null, true));
    }

    // One company keeps one governing source, whichever of the tables each side's figures are in.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task FiguresOnBothSidesInAnyTableAreTwoSources(
        bool retiredInSecondTable,
        bool survivorInSecondTable
    )
    {
        foreach (
            var (issuer, accession, end, secondTable) in new[]
            {
                (_retired, "HOME-1", Covered, retiredInSecondTable),
                (_survivor, "SURVIVOR-1", Later, survivorInSecondTable),
            }
        )
        {
            if (secondTable)
                await Figure(issuer, accession, end);
            else
                await Fact(issuer, accession, end);
        }
        var before = (await Figures()).Concat(await Facts()).ToList();

        var report = await Manager().Merge(Request());

        report
            .Refusals.Should()
            .ContainSingle()
            .Which.Should()
            .StartWith(retiredInSecondTable ? Table : FactTable)
            .And.Contain("never follow a merge");
        report.Executed.Should().BeFalse();
        (await Figures()).Concat(await Facts()).Should().Equal(before);
        (await Issuers()).Should().Be(Untouched);
    }

    // The survivor holds the keys of the withdrawn rows, so they would collide if they were compared first.
    [Fact]
    public async Task AWithdrawalCountsEachRowOnceAcrossTheTablesAndAPreviewKeepsThemAll()
    {
        await Fact(_retired, "VENUE-1", Covered);
        await Fact(_retired, "VENUE-2", Later);
        await Fact(_survivor, "SURVIVOR-1", Covered);
        await Figure(_retired, "VENUE-3", Covered);
        await Figure(_retired, "OTHER-4", Covered.AddYears(-1));
        await Figure(_retired, "VENUE-5", Covered.AddDays(1));
        await Figure(_survivor, "SURVIVOR-2", Covered);
        await Figure(_survivor, "SURVIVOR-3", Covered.AddYears(-1));
        var figures = await Figures();
        var facts = await Facts();
        // Both prefixes and the form name the same rows.
        EquityIssuerMergeRequest Bounded(bool execute) =>
            Request(execute, ["VENUE-", "VEN"], [HomeForm], Covered);

        var preview = await Manager().Merge(Bounded(execute: false));

        preview.Refusals.Should().BeEmpty();
        preview.Executed.Should().BeFalse();
        (await Figures()).Should().Equal(figures);
        (await Facts()).Should().Equal(facts);
        (await Issuers()).Should().Be(Untouched);

        var report = await Manager().Merge(Bounded(execute: true));

        report.Refusals.Should().BeEmpty();
        report.Executed.Should().BeTrue();
        report.WithdrawnFacts.Should().Be(3);
        report
            .Withdrawals.Should()
            .BeEquivalentTo([
                new EquityFigureWithdrawal(FactTable, 1),
                new EquityFigureWithdrawal(Table, 2),
            ]);
        preview.WithdrawnFacts.Should().Be(3);
        preview.Withdrawals.Should().Equal(report.Withdrawals);
        (await Facts()).Should().Equal("survivor SURVIVOR-1", "survivor VENUE-2");
        (await Figures())
            .Should()
            .Equal("survivor SURVIVOR-2", "survivor SURVIVOR-3", "survivor VENUE-5");
        await using var context = Fixture.CreateDbContext();
        var audit = JsonSerializer.Deserialize<EquityIssuerMergeReport>(
            (await context.Set<EquityIssuerMerge>().SingleAsync()).ReportJson
        );
        audit.WithdrawnFacts.Should().Be(3);
        audit.Withdrawals.Should().Equal(report.Withdrawals);
    }

    // An undated figure cannot be shown to lie after the governed range.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFigureLeftInTheGovernedRangeRefuses(bool dated)
    {
        await Fact(_survivor, "SURVIVOR-1", Covered);
        await Figure(_retired, "HOME-1", dated ? Covered : null);

        var report = await Manager().Merge(Request(prefixes: ["VENUE-"], through: Covered));

        report.Refusals.Should().ContainSingle().Which.Should().Contain("govern");
        (await Figures()).Should().Equal("retired HOME-1");
        (await Issuers()).Should().Be(Untouched);
    }

    [Fact]
    public async Task ACollisionTheWithdrawalsLeaveStillRefuses()
    {
        await Figure(_retired, "VENUE-1", Covered);
        await Figure(_retired, "VENUE-2", Later);
        await Figure(_survivor, "SURVIVOR-1", Covered);
        await Figure(_survivor, "SURVIVOR-2", Later);
        var before = await Figures();

        var report = await Manager().Merge(Request(prefixes: ["VENUE-"], through: Covered));

        report.WithdrawnFacts.Should().Be(1);
        report.Refusals.Should().ContainSingle().Which.Should().Contain("unique key");
        (await Figures()).Should().Equal(before);
        (await Issuers()).Should().Be(Untouched);
    }

    [Fact]
    public async Task ASuccessorFoldMovesTheSecondTablesFiguresBesideTheSurvivorsOwn()
    {
        var successor = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "NEW",
            Name: "Successor",
            Cik: "0000000002"
        );
        successor.Presentation.Listing.MarketIdentifierCode = "XNAS";
        successor.FiscalYearEndMonth = 3;
        DbContext.Add(successor);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        await Execute(
            "UPDATE \"EquityIssuer\" SET \"Cik\" = '0000000001', \"FiscalYearEndMonth\" = 12 WHERE \"Id\" = $1",
            _survivor
        );
        _retired = successor.Id;
        await Fact(_survivor, "PREDECESSOR-1", Covered);
        await Figure(_survivor, "PREDECESSOR-2", Covered);
        await Figure(_retired, "SUCCESSOR-1", Later);

        var report = await Manager().Merge(Request(successorFold: true));

        report.Refusals.Should().BeEmpty();
        report.Executed.Should().BeTrue();
        (await Figures()).Should().Equal("survivor PREDECESSOR-2", "survivor SUCCESSOR-1");
        (await Facts()).Should().Equal("survivor PREDECESSOR-1");
        (await Issuers()).Should().Be((false, 12, true), "a fold keeps the survivor's calendar");
    }

    [Theory]
    [InlineData("table")]
    [InlineData("Form")]
    [InlineData("PeriodEnd")]
    [InlineData("EquityIssuerId")]
    public async Task ADeclaredTableThatCannotBeCheckedRefusesTheMerge(string missing)
    {
        await Execute(
            missing switch
            {
                "table" => $"DROP TABLE {Quoted}",
                "Form" => $"ALTER TABLE {Quoted} DROP COLUMN \"Form\"",
                _ => $"ALTER TABLE {Quoted} ALTER COLUMN \"{missing}\" TYPE text",
            }
        );

        var report = await Manager().Merge(Request());

        report
            .Refusals.Should()
            .ContainSingle()
            .Which.Should()
            .Contain(Table)
            .And.Contain(missing);
        (await Issuers()).Should().Be(Untouched);
    }

    [Fact]
    public async Task ARuleCannotBothJudgeFiguresAndDropThem()
    {
        await Figure(_retired, "HOME-1", Later);
        var rule = new EquityReferenceRule(Table) { ReportFigures = true, DropRetired = true };

        var merge = () => Manager(rule: rule).Merge(Request());

        await merge.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{Table}*");
        (await Figures()).Should().Equal("retired HOME-1");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AGuardReadsTheWithdrawnStateBeforeAnyRowMoves(bool execute, bool refuses)
    {
        await Fact(_survivor, "SURVIVOR-1", Covered);
        await Fact(_retired, "VENUE-1", Covered);
        await Figure(_retired, "VENUE-2", Covered);
        await Figure(_retired, "VENUE-3", Later);
        var request = Request(execute, ["VENUE-"], through: Covered);
        var asked = 0;
        var guard = new Guard(
            async (context, asking, withdrawn, token) =>
            {
                asked++;
                context.Should().BeSameAs(DbContext);
                context.Database.CurrentTransaction.Should().NotBeNull();
                asking.Should().BeSameAs(request);
                withdrawn.Should().Be(2);
                (await context.Set<FinancialFact>().CountAsync(token)).Should().Be(1);
                // Tracked and changed: what a guard leaves in the context is never saved.
                var issuers = await context
                    .Set<EquityIssuer>()
                    .Include(row => row.Presentation)
                    .ToDictionaryAsync(row => row.Id, token);
                issuers[_retired].Presentation.Should().NotBeNull();
                issuers[_survivor].Website = "https://example.org/guard";
                return refuses ? ["Host policy changed; preview again."] : [];
            }
        );

        var report = await Manager(guard).Merge(request);

        asked.Should().Be(1);
        report.WithdrawnFacts.Should().Be(2);
        report.Executed.Should().Be(execute && !refuses);
        if (refuses)
            report.Refusals.Should().Equal("Host policy changed; preview again.");
        else
            report.Refusals.Should().BeEmpty();
        report.Held.Should().BeFalse();
        if (report.Executed)
        {
            (await Facts()).Should().Equal("survivor SURVIVOR-1");
            (await Figures()).Should().Equal("survivor VENUE-3");
        }
        else
        {
            (await Facts()).Should().Equal("retired VENUE-1", "survivor SURVIVOR-1");
            (await Figures()).Should().Equal("retired VENUE-2", "retired VENUE-3");
            (await Issuers()).Should().Be(Untouched);
        }
        await using var stored = Fixture.CreateDbContext();
        (await stored.Set<EquityIssuer>().SingleAsync(row => row.Id == _survivor))
            .Website.Should()
            .NotBe("https://example.org/guard");
    }

    // The request withdraws beside figures the survivor held at the preview. They are gone by the execution, so the
    // merge would leave the company without any, which only the host's own policy knows is wrong.
    [Fact]
    public async Task AGuardRefusesAWithdrawalItsLivePolicyNoLongerAsksFor()
    {
        await Fact(_survivor, "SURVIVOR-1", Later);
        await Figure(_retired, "VENUE-1", Later);
        var guard = new Guard(
            async (context, request, _, token) =>
            {
                var governs = await context
                    .Set<FinancialFact>()
                    .AnyAsync(fact => fact.EquityIssuerId == request.SurvivingIssuerId, token);
                string[] prefixes = governs ? ["VENUE-"] : [];
                return request.WithdrawnFactPrefixes.SequenceEqual(prefixes)
                    ? []
                    : ["The survivor's source changed; preview again."];
            }
        );
        (await Manager(guard).Merge(Request(execute: false, prefixes: ["VENUE-"])))
            .Refusals.Should()
            .BeEmpty();
        await Execute("DELETE FROM \"FinancialFact\"");

        var stale = await Manager(guard).Merge(Request(prefixes: ["VENUE-"]));

        stale.Refusals.Should().Equal("The survivor's source changed; preview again.");
        (await Figures()).Should().Equal("retired VENUE-1");
        (await Manager(guard).Merge(Request())).Executed.Should().BeTrue();
        (await Figures()).Should().Equal("survivor VENUE-1");
    }

    [Fact]
    public async Task ACancelledMergeKeepsTheWithdrawnFiguresAndReleasesTheIssuers()
    {
        await Fact(_survivor, "SURVIVOR-1", Later);
        await Figure(_retired, "VENUE-1", Later);
        using var cancellation = new CancellationTokenSource();
        var guard = new Guard(
            (_, _, _, _) =>
            {
                cancellation.Cancel();
                return Task.FromResult<IReadOnlyList<string>>([]);
            }
        );

        var merge = () => Manager(guard).Merge(Request(prefixes: ["VENUE-"]), cancellation.Token);

        await merge.Should().ThrowAsync<OperationCanceledException>();
        (await Figures()).Should().Equal("retired VENUE-1");
        (await Issuers()).Should().Be(Untouched);
        await Execute("SELECT 1 FROM \"EquityIssuer\" FOR UPDATE NOWAIT");
    }

    // The writer's obligation (docs/equity-identity.md): lock every issuer it writes for, then write only when each exists.
    private static async Task<List<Guid>> LockForWrite(
        NpgsqlTransaction transaction,
        Guid[] issuers
    )
    {
        await using var command = new NpgsqlCommand(
            "SELECT \"Id\" FROM \"EquityIssuer\" WHERE \"Id\" = ANY($1) ORDER BY \"Id\" FOR SHARE",
            transaction.Connection,
            transaction
        );
        command.Parameters.Add(new NpgsqlParameter { Value = issuers });
        var found = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            found.Add(reader.GetGuid(0));
        return found;
    }

    private static async Task WriteFigure(
        NpgsqlTransaction transaction,
        Guid issuer,
        string accession
    )
    {
        await using var command = new NpgsqlCommand(
            InsertFigure,
            transaction.Connection,
            transaction
        );
        foreach (var value in new object[] { issuer, accession, Later, HomeForm })
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        await command.ExecuteNonQueryAsync();
    }

    private async Task WaitUntilBlocked(int waiter, int blocker)
    {
        await using var observer = Fixture.CreateDbContext();
        var deadline = DateTime.UtcNow + Wait;
        while (DateTime.UtcNow < deadline)
        {
            var blocking = await observer
                .Database.SqlQuery<int>(
                    $"""SELECT unnest(pg_blocking_pids({waiter})) AS "Value" """
                )
                .ToListAsync();
            if (blocking.Contains(blocker))
                return;
            await Task.Delay(20);
        }
        throw new TimeoutException($"Backend {waiter} never waited for {blocker}.");
    }

    [Fact]
    public async Task AMergeWaitsForAWriterOnTheSurvivorAndCountsItsFigures()
    {
        await Fact(_retired, "HOME-1", Later);
        await DbContext.Database.OpenConnectionAsync();
        var mergePid = ((NpgsqlConnection)DbContext.Database.GetDbConnection()).ProcessID;
        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync();
        await using var writer = await connection.BeginTransactionAsync();
        (await LockForWrite(writer, [_survivor])).Should().Equal(_survivor);
        await WriteFigure(writer, _survivor, "SURVIVOR-1");

        var merging = Manager().Merge(Request());
        await WaitUntilBlocked(mergePid, connection.ProcessID);
        await writer.CommitAsync();
        var report = await merging.WaitAsync(Wait);

        report.Refusals.Should().ContainSingle().Which.Should().StartWith(FactTable);
        (await Figures()).Should().Equal("survivor SURVIVOR-1");
        (await Facts()).Should().Equal("retired HOME-1");
        (await Issuers()).Should().Be(Untouched);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWriterWaitsForAMergeAndWritesOnlyForAnIssuerThatStillExists(bool merges)
    {
        await Figure(_retired, "HOME-1", Covered);
        await DbContext.Database.OpenConnectionAsync();
        var mergePid = ((NpgsqlConnection)DbContext.Database.GetDbConnection()).ProcessID;
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var guard = new Guard(
            async (_, _, _, token) =>
            {
                reached.SetResult();
                await release.Task.WaitAsync(Wait, token);
                return merges ? [] : ["Not now."];
            }
        );
        var merging = Manager(guard).Merge(Request());
        await reached.Task.WaitAsync(Wait);
        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync();
        await using var writer = await connection.BeginTransactionAsync();

        var locking = LockForWrite(writer, [_retired]);
        await WaitUntilBlocked(connection.ProcessID, mergePid);
        release.SetResult();
        (await merging.WaitAsync(Wait)).Executed.Should().Be(merges);
        var found = await locking.WaitAsync(Wait);
        foreach (var issuer in found)
            await WriteFigure(writer, issuer, "HOME-2");
        await writer.CommitAsync();

        if (merges)
            (await Figures()).Should().Equal("survivor HOME-1");
        else
            (await Figures()).Should().Equal("retired HOME-1", "retired HOME-2");
    }
}
