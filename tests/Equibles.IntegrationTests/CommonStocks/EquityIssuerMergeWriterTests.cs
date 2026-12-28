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
/// A host that approves filings one by one resets, inside the merge's transaction, exactly the approvals whose last
/// figure the merge withdrew.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class EquityIssuerMergeWriterTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    // Nothing but quoting makes this name safe in a statement.
    private const string Table = "WriterProbe\"{0}Figure";
    private const string Quoted = "\"WriterProbe\"\"{0}Figure\"";
    private const string FactTable = "FinancialFact";
    private const string HomeForm = "Home annual report";
    private const string Whole = "VENUE-WHOLE";
    private const string Partial = "VENUE-PARTIAL";
    private const string EmptyBefore = "VENUE-EMPTY-BEFORE";
    private const string SurvivorEmpty = "SURVIVOR-EMPTY";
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
            DROP TABLE IF EXISTS {Quoted}, "WriterProbeApproval";
            DROP COLLATION IF EXISTS writer_probe_caseless;
            CREATE TABLE {Quoted} ("Id" uuid PRIMARY KEY DEFAULT gen_random_uuid(),
                "EquityIssuerId" uuid NOT NULL, "PeriodEnd" date,
                "AccessionNumber" varchar(64), "Form" varchar(64));
            CREATE TABLE "WriterProbeApproval" ("AccessionNumber" text PRIMARY KEY, "Approved" boolean NOT NULL);
            """
        );
        var retired = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "OLD", Name: "Retired");
        var survivor = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "NEW", Name: "Kept");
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
        await Execute(
            $"DROP TABLE IF EXISTS {Quoted}, \"WriterProbeApproval\"; DROP COLLATION IF EXISTS writer_probe_caseless"
        );
        await base.DisposeAsync();
    }

    private sealed class HostRules : IEquityReferenceRules
    {
        public IEnumerable<EquityReferenceRule> Rules => [new(Table) { ReportFigures = true }];
    }

    private delegate Task WriteStep(
        EquiblesFinancialDbContext context,
        EquityIssuerMergeRequest request,
        IReadOnlyList<EquityWithdrawnAccession> withdrawn,
        CancellationToken cancellationToken
    );

    private sealed class Writer(WriteStep write) : IEquityIssuerMergeWriter
    {
        public Task Write(
            EquiblesFinancialDbContext context,
            EquityIssuerMergeRequest request,
            IReadOnlyList<EquityWithdrawnAccession> withdrawn,
            CancellationToken cancellationToken
        ) => write(context, request, withdrawn, cancellationToken);
    }

    // The host's decision: an approval ends when this merge withdrew figures of its filing and left none. Then an
    // optional step runs, for what can still go wrong after it.
    private sealed class ApprovalWriter(WriteStep then = null) : IEquityIssuerMergeWriter
    {
        public List<IReadOnlyList<EquityWithdrawnAccession>> Calls { get; } = [];

        public async Task Write(
            EquiblesFinancialDbContext context,
            EquityIssuerMergeRequest request,
            IReadOnlyList<EquityWithdrawnAccession> withdrawn,
            CancellationToken cancellationToken
        )
        {
            Calls.Add(withdrawn);
            var accessions = withdrawn
                .Where(row => row.Table == Table && row.AccessionNumber != null)
                .Select(row => row.AccessionNumber)
                .ToArray();
            await context.Database.ExecuteSqlRawAsync(
                """
                UPDATE "WriterProbeApproval" AS approval SET "Approved" = FALSE
                WHERE approval."AccessionNumber" = ANY({0}) AND NOT EXISTS (
                    SELECT 1 FROM "WriterProbe""{{0}}Figure" AS figure
                    WHERE figure."AccessionNumber" = approval."AccessionNumber"
                        AND figure."EquityIssuerId" = {1})
                """,
                // Of the retired issuer still: the step runs before any row changes issuer.
                [accessions, request.RetiredIssuerId],
                cancellationToken
            );
            if (then != null)
                await then(context, request, withdrawn, cancellationToken);
        }
    }

    private sealed class Guard(params string[] refusals) : IEquityIssuerMergeGuard
    {
        public Task<IReadOnlyList<string>> Refusals(
            EquiblesFinancialDbContext context,
            EquityIssuerMergeRequest request,
            int withdrawnFigures,
            CancellationToken cancellationToken
        ) => Task.FromResult<IReadOnlyList<string>>(refusals);
    }

    private sealed class FoldGuard(params string[] holds) : IEquityListingFoldGuard
    {
        public Task<IReadOnlyList<string>> Holds(
            IReadOnlyList<EquityListingFold> folds,
            CancellationToken cancellationToken
        ) => Task.FromResult<IReadOnlyList<string>>(holds);
    }

    private EquityIssuerMergeManager Manager(params IEquityIssuerMergeWriter[] writers) =>
        new(
            DbContext,
            new EquityIssuerRepository(DbContext),
            [new HostRules()],
            mergeWriters: writers
        );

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
            WithdrawnFactPrefixes = prefixes ?? ["VENUE-"],
            WithdrawnFactForms = forms ?? [],
            SurvivorFiguresGovernThrough = through,
            SuccessorFold = successorFold,
            Execute = execute,
        };

    private async Task Execute(string sql, params object[] values)
    {
        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync();
        await Execute(connection, sql, values);
    }

    private static async Task Execute(
        NpgsqlConnection connection,
        string sql,
        params object[] values
    )
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values)
            command.Parameters.Add(new NpgsqlParameter { Value = value ?? DBNull.Value });
        await command.ExecuteNonQueryAsync();
    }

    private const string InsertFigure =
        $"INSERT INTO {Quoted} (\"EquityIssuerId\", \"AccessionNumber\", \"PeriodEnd\", \"Form\") VALUES ($1, $2, $3, $4)";

    private Task Figure(Guid issuer, string accession, DateOnly end, string form = HomeForm) =>
        Execute(InsertFigure, issuer, accession, end, form);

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

    // One filing the bound empties, one it leaves a later period, one without figures and the survivor's own without any.
    private async Task SeedApprovals()
    {
        await Figure(_retired, Whole, Covered.AddYears(-1));
        await Figure(_retired, Whole, Covered);
        await Figure(_retired, Partial, Covered);
        await Figure(_retired, Partial, Later);
        foreach (var accession in new[] { Whole, Partial, EmptyBefore, SurvivorEmpty })
            await Execute("INSERT INTO \"WriterProbeApproval\" VALUES ($1, TRUE)", accession);
    }

    private async Task<List<string>> Read(string sql)
    {
        await using var context = Fixture.CreateDbContext();
        return await context.Database.SqlQueryRaw<string>(sql).ToListAsync();
    }

    private Task<List<string>> Reset() =>
        Read(
            "SELECT \"AccessionNumber\" AS \"Value\" FROM \"WriterProbeApproval\" WHERE NOT \"Approved\" ORDER BY 1"
        );

    private async Task<List<string>> Figures()
    {
        var rows = await Read(
            $"SELECT concat_ws(' ', \"EquityIssuerId\", \"AccessionNumber\", \"PeriodEnd\") AS \"Value\" FROM {Quoted.Replace("{0}", "{{0}}")}"
        );
        return rows.Select(row => row.Replace($"{_retired}", "retired"))
            .Select(row => row.Replace($"{_survivor}", "survivor"))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private static readonly string[] SeededFigures =
    [
        $"retired {Partial} 2024-12-31",
        $"retired {Partial} 2025-12-31",
        $"retired {Whole} 2023-12-31",
        $"retired {Whole} 2024-12-31",
    ];

    private async Task ShouldBeUntouched()
    {
        (await Figures()).Should().Equal(SeededFigures);
        (await Reset()).Should().BeEmpty();
        await using var context = Fixture.CreateDbContext();
        (await context.Set<EquityIssuer>().AnyAsync(row => row.Id == _retired)).Should().BeTrue();
        (await context.Set<EquityIssuerMerge>().AnyAsync()).Should().BeFalse();
        // Nobody holds the issuers any longer.
        await Execute("SELECT 1 FROM \"EquityIssuer\" FOR UPDATE NOWAIT");
    }

    [Fact]
    public async Task OnlyTheFilingTheMergeEmptiedIsResetAndOnlyWhenItCommits()
    {
        await SeedApprovals();
        await Fact(_survivor, "SURVIVOR-1", Covered);
        var writer = new ApprovalWriter();
        EquityWithdrawnAccession[] expected = [new(Table, Partial, 1), new(Table, Whole, 2)];

        var preview = await Manager(writer).Merge(Request(execute: false, through: Covered));

        preview.Refusals.Should().BeEmpty();
        preview.WithdrawnFacts.Should().Be(3);
        writer.Calls.Should().ContainSingle().Which.Should().Equal(expected);
        await ShouldBeUntouched();

        var report = await Manager(writer).Merge(Request(through: Covered));

        report.Refusals.Should().BeEmpty();
        report.Executed.Should().BeTrue();
        writer.Calls.Should().HaveCount(2);
        writer.Calls[1].Should().Equal(expected);
        (await Reset()).Should().Equal(Whole);
        (await Figures()).Should().Equal($"survivor {Partial} 2025-12-31");
        await using var context = Fixture.CreateDbContext();
        var audit = (await context.Set<EquityIssuerMerge>().SingleAsync()).ReportJson;
        audit.Should().NotContain(Whole).And.NotContain(Partial);
        JsonSerializer
            .Deserialize<EquityIssuerMergeReport>(audit)
            .Withdrawals.Should()
            .Equal(new EquityFigureWithdrawal(Table, 3));
    }

    [Fact]
    public async Task WithoutABoundEveryNamedFilingIsEmptied()
    {
        await SeedApprovals();
        await Fact(_survivor, "SURVIVOR-1", Covered);
        var writer = new ApprovalWriter();

        var report = await Manager(writer).Merge(Request());

        report.Executed.Should().BeTrue();
        writer
            .Calls.Should()
            .ContainSingle()
            .Which.Should()
            .Equal(
                new EquityWithdrawnAccession(Table, Partial, 2),
                new EquityWithdrawnAccession(Table, Whole, 2)
            );
        (await Reset()).Should().Equal(Partial, Whole);
        (await Figures()).Should().BeEmpty();
    }

    // A column may call two accessions equal that differ in case; the evidence still names both.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheEvidenceNamesEveryDeletedRowOnceByTableAndAccession(bool caseless)
    {
        if (caseless)
            await Execute(
                $"""
                CREATE COLLATION writer_probe_caseless (provider = icu, locale = 'und-u-ks-level2', deterministic = false);
                ALTER TABLE {Quoted} ALTER COLUMN "AccessionNumber" TYPE varchar(64) COLLATE writer_probe_caseless;
                """
            );
        await Fact(_retired, "VENUE-1", Covered);
        await Fact(_retired, "VENUE-1", Covered.AddYears(-1));
        await Figure(_retired, "VENUE-1", Covered);
        await Figure(_retired, "VENUE-a", Covered);
        await Figure(_retired, "VENUE-A", Covered);
        await Figure(_retired, "OTHER-1", Covered);
        await Figure(_retired, null, Covered);
        await Figure(_retired, null, Covered.AddYears(-1));
        await Figure(_survivor, "VENUE-1", Covered);
        // Prefixes and the form name the same rows; a caseless column cannot be searched by prefix.
        var forms = new[] { HomeForm, DocumentType.EsefAnnualReport.Value };
        EquityIssuerMergeRequest Asking(bool execute) =>
            Request(execute, caseless ? [] : ["VENUE-", "VEN"], forms);
        var writer = new ApprovalWriter();

        var without = await Manager().Merge(Asking(execute: false));
        var report = await Manager(writer).Merge(Asking(execute: true));

        report.Refusals.Should().BeEmpty();
        report.Executed.Should().BeTrue();
        writer
            .Calls.Should()
            .ContainSingle()
            .Which.Should()
            .BeEquivalentTo([
                new EquityWithdrawnAccession(FactTable, "VENUE-1", 2),
                new EquityWithdrawnAccession(Table, "VENUE-1", 1),
                new EquityWithdrawnAccession(Table, "VENUE-a", 1),
                new EquityWithdrawnAccession(Table, "VENUE-A", 1),
                new EquityWithdrawnAccession(Table, "OTHER-1", 1),
                new EquityWithdrawnAccession(Table, null, 2),
            ]);
        report.WithdrawnFacts.Should().Be(8);
        report
            .Withdrawals.Should()
            .Equal(new EquityFigureWithdrawal(FactTable, 2), new EquityFigureWithdrawal(Table, 6));
        without.WithdrawnFacts.Should().Be(8);
        without.Withdrawals.Should().Equal(report.Withdrawals);
        (await Figures()).Should().Equal("survivor VENUE-1 2024-12-31");
    }

    [Theory]
    [InlineData]
    [InlineData("ABSENT-")]
    public async Task AMergeThatWithdrawsNothingAsksNoWriter(params string[] prefixes)
    {
        await SeedApprovals();
        var writer = new ApprovalWriter();

        var report = await Manager(writer).Merge(Request(prefixes: prefixes));

        report.Executed.Should().BeTrue();
        report.Withdrawals.Should().BeEmpty();
        writer.Calls.Should().BeEmpty();
        (await Reset()).Should().BeEmpty();
        (await Figures()).Should().HaveCount(4).And.OnlyContain(row => row.StartsWith("survivor "));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARefusalBeforeTheWriteStepNeverReachesAWriter(bool byGuard)
    {
        await SeedApprovals();
        var writer = new ApprovalWriter();
        var manager = new EquityIssuerMergeManager(
            DbContext,
            new EquityIssuerRepository(DbContext),
            [new HostRules()],
            mergeGuards: [new Guard(), new Guard(byGuard ? ["Not now."] : [])],
            mergeWriters: [writer]
        );

        // Without the guard, a figure left in the governed range refuses.
        var report = await manager.Merge(
            Request(prefixes: [byGuard ? "VENUE-" : Whole], through: Covered)
        );

        report.Refusals.Should().ContainSingle();
        report.WithdrawnFacts.Should().BePositive();
        writer.Calls.Should().BeEmpty();
        await ShouldBeUntouched();
    }

    // The figures left on both sides are found only while the rows move, after the writer reset an approval.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARefusalAfterTheWriteStepRollsItBack(bool execute)
    {
        await SeedApprovals();
        await Fact(_survivor, "SURVIVOR-1", Covered);
        var writer = new ApprovalWriter();

        var report = await Manager(writer).Merge(Request(execute, [Whole]));

        report.Refusals.Should().ContainSingle().Which.Should().Contain("never follow a merge");
        report.Executed.Should().BeFalse();
        writer
            .Calls.Should()
            .ContainSingle()
            .Which.Should()
            .Equal(new EquityWithdrawnAccession(Table, Whole, 2));
        await ShouldBeUntouched();
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("failed")]
    [InlineData("statement")]
    public async Task AWriteStepThatStopsTheMergeLeavesNothingBehind(string stop)
    {
        await SeedApprovals();
        await Fact(_survivor, "SURVIVOR-1", Covered);
        using var cancellation = new CancellationTokenSource();
        var writer = new ApprovalWriter(
            (context, _, _, token) =>
            {
                if (stop == "failed")
                    throw new InvalidOperationException("The host cannot decide.");
                if (stop == "statement")
                    return context.Database.ExecuteSqlRawAsync("SELECT 1 / 0", token);
                // The writer itself returns normally, so the merge has to notice.
                cancellation.Cancel();
                return Task.CompletedTask;
            }
        );

        var merge = () => Manager(writer).Merge(Request(through: Covered), cancellation.Token);

        if (stop == "statement")
            (await merge()).Refusals.Should().ContainSingle().Which.Should().Contain("division");
        else if (stop == "failed")
            await merge.Should().ThrowAsync<InvalidOperationException>().WithMessage("*decide*");
        else
            await merge.Should().ThrowAsync<OperationCanceledException>();
        writer.Calls.Should().ContainSingle();
        DbContext.ChangeTracker.Entries().Should().BeEmpty();
        await ShouldBeUntouched();
    }

    // A retried transaction withdraws again, so what the first attempt deleted is neither kept nor counted.
    [Fact]
    public async Task ARetriedMergeBringsOnlyTheEvidenceOfItsOwnAttempt()
    {
        await SeedApprovals();
        await Fact(_survivor, "SURVIVOR-1", Covered);
        var attempts = 0;
        var writer = new ApprovalWriter(
            async (_, _, _, _) =>
            {
                if (++attempts > 1)
                    return;
                await Execute("INSERT INTO \"WriterProbeApproval\" VALUES ('VENUE-NEW', TRUE)");
                await Figure(_retired, "VENUE-NEW", Covered);
                throw new TimeoutException();
            }
        );
        await using var context = Fixture.CreateDbContext(
            null,
            npgsql => npgsql.EnableRetryOnFailure(2, TimeSpan.FromMilliseconds(10), null)
        );
        var manager = new EquityIssuerMergeManager(
            context,
            new EquityIssuerRepository(context),
            [new HostRules()],
            mergeWriters: [writer]
        );

        var report = await manager.Merge(Request(through: Covered));

        report.Executed.Should().BeTrue();
        report.WithdrawnFacts.Should().Be(4);
        writer.Calls.Should().HaveCount(2);
        writer
            .Calls[0]
            .Should()
            .Equal(
                new EquityWithdrawnAccession(Table, Partial, 1),
                new EquityWithdrawnAccession(Table, Whole, 2)
            );
        writer
            .Calls[1]
            .Should()
            .Equal(
                new EquityWithdrawnAccession(Table, "VENUE-NEW", 1),
                new EquityWithdrawnAccession(Table, Partial, 1),
                new EquityWithdrawnAccession(Table, Whole, 2)
            );
        (await Reset()).Should().Equal("VENUE-NEW", Whole);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWriterCommitsWhatItSavedAndNothingItOnlyTracked(bool execute)
    {
        await SeedApprovals();
        await Fact(_survivor, "SURVIVOR-1", Covered);
        var request = Request(execute, through: Covered);
        static FinancialConcept Concept(string tag) =>
            new() { Taxonomy = FactTaxonomy.IfrsFull, Tag = tag };
        var saving = new Writer(
            async (context, asking, _, token) =>
            {
                context.Should().BeSameAs(DbContext);
                context.Database.CurrentTransaction.Should().NotBeNull();
                asking.Should().BeSameAs(request);
                context.Add(Concept("Saved"));
                await context.SaveChangesAsync(token);
                context.Add(Concept("Tracked"));
                (
                    await context.Set<EquityIssuer>().SingleAsync(row => row.Id == _survivor, token)
                ).Website = "https://example.org/writer";
            }
        );
        var following = new Writer(
            async (context, _, _, token) =>
            {
                context.ChangeTracker.Entries().Should().BeEmpty();
                (await context.Set<FinancialConcept>().AnyAsync(row => row.Tag == "Saved", token))
                    .Should()
                    .BeTrue("writers share one transaction");
                context.Add(Concept("TrackedToo"));
            }
        );

        var report = await Manager(saving, following).Merge(request);

        report.Refusals.Should().BeEmpty();
        report.Executed.Should().Be(execute);
        await using var stored = Fixture.CreateDbContext();
        (await stored.Set<FinancialConcept>().Select(row => row.Tag).Order().ToListAsync())
            .Should()
            .Equal(execute ? ["Revenue", "Saved"] : ["Revenue"]);
        (await stored.Set<EquityIssuer>().SingleAsync(row => row.Id == _survivor))
            .Website.Should()
            .NotBe("https://example.org/writer");
    }

    // The survivor becomes the predecessor registrant, and the retired issuer the shell that lists its ticker now. Its
    // listings fold after the write step, so a fold guard can still hold the merge.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASuccessorFoldRunsTheWriteStepAndAHeldFoldRollsItBack(bool held)
    {
        var successor = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "NEW",
            Name: "Successor",
            Cik: "0000000002"
        );
        successor.Presentation.Listing.MarketIdentifierCode = "XNAS";
        DbContext.Add(successor);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        await Execute(
            "UPDATE \"EquityIssuer\" SET \"Cik\" = '0000000001' WHERE \"Id\" = $1",
            _survivor
        );
        _retired = successor.Id;
        await SeedApprovals();
        var writer = new ApprovalWriter();
        var manager = new EquityIssuerMergeManager(
            DbContext,
            new EquityIssuerRepository(DbContext),
            [new HostRules()],
            foldGuards: [new FoldGuard(held ? ["Prices are still loading."] : [])],
            mergeWriters: [writer]
        );

        var report = await manager.Merge(Request(prefixes: [Whole], successorFold: true));

        writer.Calls.Should().ContainSingle();
        report.Held.Should().Be(held);
        report.Executed.Should().Be(!held);
        if (held)
        {
            await ShouldBeUntouched();
            return;
        }
        (await Reset()).Should().Equal(Whole);
        (await Figures())
            .Should()
            .Equal($"survivor {Partial} 2024-12-31", $"survivor {Partial} 2025-12-31");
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

    private const string LockRetired = "SELECT 1 FROM \"EquityIssuer\" WHERE \"Id\" = $1 FOR SHARE";

    // The publisher follows the documented protocol, so its figure is there when the merge decides.
    [Fact]
    public async Task AFigurePublishedBeforeTheMergeGetsTheLockKeepsItsApproval()
    {
        await SeedApprovals();
        await DbContext.Database.OpenConnectionAsync();
        var mergePid = ((NpgsqlConnection)DbContext.Database.GetDbConnection()).ProcessID;
        await using var publisher = new NpgsqlConnection(Fixture.ConnectionString);
        await publisher.OpenAsync();
        await using var publication = await publisher.BeginTransactionAsync();
        await Execute(publisher, LockRetired, _retired);
        await Execute(publisher, InsertFigure, _retired, Whole, Later, HomeForm);
        var writer = new ApprovalWriter();

        var merging = Manager(writer).Merge(Request(through: Covered));
        await WaitUntilBlocked(mergePid, publisher.ProcessID);
        await publication.CommitAsync();

        (await merging.WaitAsync(Wait)).Executed.Should().BeTrue();
        writer.Calls.Should().ContainSingle();
        (await Reset()).Should().BeEmpty("both filings kept a later period");
        (await Figures())
            .Should()
            .Equal($"survivor {Partial} 2025-12-31", $"survivor {Whole} 2025-12-31");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APublisherWaitsForTheWriteStepsOutcome(bool execute)
    {
        await SeedApprovals();
        await DbContext.Database.OpenConnectionAsync();
        var mergePid = ((NpgsqlConnection)DbContext.Database.GetDbConnection()).ProcessID;
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new ApprovalWriter(
            async (_, _, _, token) =>
            {
                reached.SetResult();
                await release.Task.WaitAsync(Wait, token);
            }
        );
        var merging = Manager(writer).Merge(Request(execute, through: Covered));
        await reached.Task.WaitAsync(Wait);
        (await Reset()).Should().BeEmpty("another session sees the reset only once it commits");
        await using var publisher = new NpgsqlConnection(Fixture.ConnectionString);
        await publisher.OpenAsync();
        await using var publication = await publisher.BeginTransactionAsync();

        await using var locking = new NpgsqlCommand(LockRetired, publisher);
        locking.Parameters.Add(new NpgsqlParameter { Value = _retired });
        var locked = locking.ExecuteScalarAsync();
        await WaitUntilBlocked(publisher.ProcessID, mergePid);
        release.SetResult();
        (await merging.WaitAsync(Wait)).Executed.Should().Be(execute);

        (await locked.WaitAsync(Wait) is null).Should().Be(execute, "a merge ends the issuer");
        await publication.CommitAsync();
        if (execute)
            (await Reset()).Should().Equal(Whole);
        else
            await ShouldBeUntouched();
    }
}
