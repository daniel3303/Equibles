using System.Data.Common;
using System.Reflection;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService;
using Equibles.Sec.FinancialFacts.HostedService.Configuration;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

// What one reading changes when another writer meets it: a deadlock or a serialization failure starts the whole write
// again in a new context, at most three times in all, and anything else ends it with nothing written.
public partial class XbrlFactExtractionServiceCombinedCoverTests
{
    private const string Lock = "FOR NO KEY UPDATE";
    private const string SendBack = "UPDATE \"Document\"";
    private const string Classify = "UPDATE \"EquitySecurity\"";

    [Fact]
    public async Task Write_TwoFilingsOfOneIssuerSendEachOtherBack_BothSettleAfterADeadlock()
    {
        EquityIssuer issuer = SeedStock("ACME", "0000000101");
        var first = await SeedCut(issuer, "0000000101-26-000001", "ONE");
        var second = await SeedCut(issuer, "0000000101-26-000002", "TWO");
        DbContext.AddRange(Evidence(issuer, first, "TWO"), Evidence(issuer, second, "ONE"));
        await DbContext.SaveChangesAsync();

        var commands = await AtOnce(first, second);

        commands.Conflicts.Should().Equal(PostgresErrorCodes.DeadlockDetected);
        commands.Count(Lock).Should().Be(3, "only the one PostgreSQL ended starts again");
        await using var reader = Fixture.CreateDbContext();
        (await reader.Set<IssuerSecurityRegistration>().AnyAsync()).Should().BeFalse();
        (await Versions(first, second))
            .Should()
            .AllBeEquivalentTo((XbrlFactExtractionService.CoverRestatementVersion, 0));
    }

    [Fact]
    public async Task Write_TwoCopiesOfOneFilingSendEachOtherBack_BothSettleAfterADeadlock()
    {
        EquityIssuer holder = SeedStock("HOLD", "101");
        EquityIssuer other = SeedStock("OTHER", "102");
        SeedDirectory(("101", "SHARE"));
        const string Accession = "0000000102-26-000001";
        var envelope = CombinedCoverEnvelope(
            "0000000102",
            [("soho:HolderMember", "0000000101")],
            ("Common", "Common Stock", "SHARE", null)
        );
        var filed = new DateOnly(2026, 6, 1);
        var holders = await SeedDocument(holder, Accession, filed, DocumentType.EightK, envelope);
        var others = await SeedDocument(other, Accession, filed, DocumentType.EightK, envelope);
        await SeedStaleRows(other, others, "SHARE");

        var commands = await AtOnce(holders, others);

        commands.Conflicts.Should().Equal(PostgresErrorCodes.DeadlockDetected);
        commands.Count(Lock).Should().Be(3);
        (await Owners("SHARE")).Should().Equal(holder.Id);
        await using var reader = Fixture.CreateDbContext();
        (await reader.Set<EquityIssuerTickerEvidence>().Select(e => e.EquityIssuerId).ToListAsync())
            .Should()
            .Equal(holder.Id);
    }

    // Another writer holds the older filing and sends it back to be read from nothing. This read waits for it and then
    // finds nothing left to send back.
    [Fact]
    public async Task Write_FilingResetWhileItIsSentBack_KeepsTheOtherWritersVersion()
    {
        var (_, cut, older) = await SeedWithdrawal();
        await using var competing = Fixture.CreateDbContext();
        await using var transaction = await competing.Database.BeginTransactionAsync();
        await competing
            .Set<Document>()
            .Where(row => row.Id == older.Id)
            .ExecuteUpdateAsync(set =>
                set.SetProperty(row => row.XbrlFactsVersion, 0)
                    .SetProperty(row => row.XbrlFactsAttempts, 2)
            );

        var read = Write(cut, new Commands());
        await WaitForABlockedWriter();
        await transaction.CommitAsync();
        await read;

        (await Versions(older)).Should().Equal((0, 2));
        (await Titles()).Should().BeEmpty();
    }

    // The recapture holds the filing first. The late read waits for its lock, sees the new capture, and stops.
    [Theory]
    [InlineData("whole title")]
    [InlineData("broken title")]
    [InlineData("content not loaded")]
    public async Task Write_RecaptureCommitsWhileALateReadWaits_NothingChanges(string late)
    {
        var (issuer, cut, older) = await SeedWithdrawal();
        var read = await Loaded(cut);
        if (late == "whole title")
            read.XbrlContent.FileContent.Bytes = Compressed(
                CombinedCoverEnvelope("0000000101", [], ("C", "Common Units", "ACME", null))
            );
        if (late == "content not loaded")
        {
            read.XbrlContent = null;
            await Prove(cut, Guid.NewGuid());
        }
        await using var recapture = Fixture.CreateDbContext();
        await using var transaction = await recapture.Database.BeginTransactionAsync();
        var replacement = await Replace(recapture, cut);
        if (late == "content not loaded")
            await Prove(cut, replacement, recapture);

        var reading =
            read.XbrlContent == null
                ? Service(Scopes(new Commands())).Extract(read, CancellationToken.None)
                : Write(read, new Commands());
        await WaitForABlockedWriter();
        await transaction.CommitAsync();
        await reading;

        (await Titles()).Should().Equal("Common");
        (await Versions(older)).Should().Equal((XbrlFactExtractionService.CurrentVersion, 1));
        (await RegistrationType(issuer)).Should().Be(ListedSecurityType.Other);
        if (late == "content not loaded")
        {
            await using var reader = Fixture.CreateDbContext();
            (await reader.Set<IssuerSecurityRegistration>().SingleAsync())
                .FullTitleXbrlContentId.Should()
                .Be(replacement);
        }
    }

    // The faults here are thrown by the test in place of PostgreSQL, on a plain command, on a save that EF wraps, and on
    // the commit.
    [Theory]
    [InlineData(PostgresErrorCodes.DeadlockDetected, SendBack, 1)]
    [InlineData(PostgresErrorCodes.SerializationFailure, SendBack, 2)]
    [InlineData(PostgresErrorCodes.DeadlockDetected, Classify, 2)]
    [InlineData(PostgresErrorCodes.SerializationFailure, Classify, 1)]
    [InlineData(PostgresErrorCodes.SerializationFailure, Commands.Commit, 2)]
    [InlineData(PostgresErrorCodes.SerializationFailure, Lock, 2)]
    public async Task Write_ConflictsBelowTheLimit_StartAgainInANewContext(
        string sqlState,
        string on,
        int faults
    )
    {
        var (issuer, document, older) = await SeedRestatement();
        var commands = new Commands
        {
            FailOn = on,
            SqlState = sqlState,
            Faults = faults,
        };

        await Write(document, commands);

        commands.Count(Lock).Should().Be(faults + 1);
        commands.WriteContexts.Should().Be(faults + 1);
        await AssertRestated(issuer, older);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Write_ConflictEveryTime_StopsAtThreeAndWritesNothing(bool hostRetries)
    {
        var (issuer, document, older) = await SeedRestatement();
        var before = (document.XbrlFactsVersion, document.XbrlFactsAttempts);
        var commands = new Commands
        {
            FailOn = Classify,
            SqlState = PostgresErrorCodes.DeadlockDetected,
            Faults = int.MaxValue,
        };

        var thrown = await Assert.ThrowsAnyAsync<Exception>(() =>
            Write(document, commands, hostRetries: hostRetries)
        );

        SqlStateOf(thrown).Should().Be(PostgresErrorCodes.DeadlockDetected);
        commands.Count(Lock).Should().Be(3);
        (document.XbrlFactsVersion, document.XbrlFactsAttempts).Should().Be(before);
        await AssertNotRestated(issuer, older);
    }

    [Theory]
    [InlineData(PostgresErrorCodes.UniqueViolation, SendBack)]
    [InlineData(PostgresErrorCodes.UniqueViolation, Classify)]
    [InlineData(PostgresErrorCodes.QueryCanceled, Classify)]
    [InlineData(null, Classify)]
    public async Task Write_AnotherFailure_IsNotRetriedAndWritesNothing(string sqlState, string on)
    {
        var (issuer, document, older) = await SeedRestatement();
        var commands = new Commands
        {
            FailOn = on,
            SqlState = sqlState,
            Faults = 1,
        };

        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => Write(document, commands));

        SqlStateOf(thrown).Should().Be(sqlState);
        commands.Count(Lock).Should().Be(1);
        await AssertNotRestated(issuer, older);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Write_CancelledDuringTheWrite_StopsAtOnceAndWritesNothing(bool withAConflict)
    {
        var (issuer, document, older) = await SeedRestatement();
        using var stop = new CancellationTokenSource();
        var commands = new Commands
        {
            FailOn = Classify,
            SqlState = withAConflict ? PostgresErrorCodes.DeadlockDetected : null,
            Faults = withAConflict ? int.MaxValue : 0,
            Before = command =>
            {
                if (command.Contains(Classify, StringComparison.Ordinal))
                    stop.Cancel();
                return Task.CompletedTask;
            },
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Write(document, commands, stop.Token)
        );

        commands.Count(Lock).Should().Be(1);
        await AssertNotRestated(issuer, older);
    }

    // Between two tries nothing is locked, so the second has to look again.
    [Theory]
    [InlineData("capture")]
    [InlineData("accession")]
    [InlineData("size")]
    public async Task Write_FilingChangedBetweenTries_TheNextTryWritesNothing(string change)
    {
        var (issuer, document, older) = await SeedRestatement();
        var locks = 0;
        var commands = new Commands
        {
            FailOn = Classify,
            SqlState = PostgresErrorCodes.DeadlockDetected,
            Faults = 1,
            Before = async command =>
            {
                if (!command.Contains(Lock, StringComparison.Ordinal) || ++locks != 2)
                    return;
                await using var writer = Fixture.CreateDbContext();
                var stored = await writer.Set<Document>().SingleAsync(d => d.Id == document.Id);
                if (change == "accession")
                    stored.AccessionNumber = "0000000101-26-000099";
                if (change == "size")
                    stored.XbrlUncompressedSize = Document.MaxParseableXbrlBytes + 1;
                await writer.SaveChangesAsync();
                if (change == "capture")
                    await Replace(writer, document);
            },
        };

        await Write(document, commands);

        commands.Count(Lock).Should().Be(2);
        await AssertNotRestated(issuer, older);
    }

    // The host may retry lost connections. A write it repeats starts from nothing as well.
    [Fact]
    public async Task Write_HostRetriesALostConnection_TheWriteStartsAgainInANewContext()
    {
        var (issuer, document, older) = await SeedRestatement();
        var commands = new Commands
        {
            FailOn = Classify,
            Lost = true,
            Faults = 1,
        };

        await Write(document, commands, hostRetries: true);

        commands.Count(Lock).Should().Be(2);
        commands.WriteContexts.Should().Be(2);
        await AssertRestated(issuer, older);
    }

    [Fact]
    public async Task Worker_ConflictEveryTime_CountsOneFailedAttempt()
    {
        var (issuer, document, older) = await SeedRestatement();
        await DbContext
            .Set<Document>()
            .Where(row => row.Id == document.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.XbrlFactsVersion, 0));
        var commands = new Commands
        {
            FailOn = Classify,
            SqlState = PostgresErrorCodes.DeadlockDetected,
            Faults = int.MaxValue,
        };

        await using (var context = Fixture.CreateDbContext())
        await using (var errors = Fixture.CreateDbContext())
        {
            var worker = new XbrlFactsExtractionWorker(
                NullLogger<XbrlFactsExtractionWorker>(),
                ServiceScopeSubstitute.Create(
                    (typeof(EquiblesFinancialDbContext), context),
                    (typeof(DocumentRepository), new DocumentRepository(context)),
                    (typeof(XbrlFactExtractionService), Service(Scopes(commands))),
                    (
                        typeof(BalanceSheetRefusalGate),
                        new BalanceSheetRefusalGate(
                            ServiceScopeSubstitute.Create(
                                (typeof(EquiblesFinancialDbContext), context)
                            ),
                            NullLogger<BalanceSheetRefusalGate>()
                        )
                    )
                ),
                new ErrorReporter(
                    ServiceScopeSubstitute.Create(
                        (typeof(ErrorManager), new ErrorManager(new ErrorRepository(errors)))
                    ),
                    NullLogger<ErrorReporter>()
                ),
                Options.Create(new XbrlFactsExtractionOptions())
            );
            await (Task)
                typeof(XbrlFactsExtractionWorker)
                    .GetMethod("DoWork", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(worker, [CancellationToken.None])!;
        }

        commands.Count(Lock).Should().Be(3);
        (await Versions(document)).Should().Equal((0, 1));
        await AssertNotRestated(issuer, older);
    }

    // ── What the readings start from ────────────────────────────────────────

    // A filing whose cover no longer reads the end of its title, with the "Common" row an earlier read stored from it.
    private async Task<Document> SeedCut(EquityIssuer issuer, string accession, string symbol)
    {
        var document = await SeedDocument(
            issuer,
            accession,
            new DateOnly(2026, 6, 1),
            DocumentType.EightK,
            CombinedCoverEnvelope("0000000101", [], ("C", "Common", symbol, null))
                .Replace(
                    "name=\"dei:Security12bTitle\"",
                    "name=\"dei:Security12bTitle\" continuedAt=\"gone\""
                )
        );
        document.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        document.XbrlFactsAttempts = 1;
        DbContext.Add(
            new IssuerSecurityRegistration
            {
                EquityIssuerId = issuer.Id,
                TradingSymbol = symbol,
                Title = "Common",
                AccessionNumber = accession,
                FiledDate = document.ReportingDate,
            }
        );
        await DbContext.SaveChangesAsync();
        return document;
    }

    // A cut title to withdraw, and an older filing that states the symbol too.
    private async Task<(EquityIssuer Issuer, Document Cut, Document Older)> SeedWithdrawal()
    {
        EquityIssuer issuer = SeedStock("ACME", "0000000101");
        issuer.Presentation.Listing.Security.RegistrationType = ListedSecurityType.Other;
        var cut = await SeedCut(issuer, "0000000101-26-000002", "ACME");
        return (issuer, cut, await SeedOlder(issuer, "ACME"));
    }

    // A filing that states ACME and no longer states GONE, which an older filing states too.
    private async Task<(EquityIssuer Issuer, Document Document, Document Older)> SeedRestatement()
    {
        EquityIssuer issuer = SeedStock("ACME", "0000000101");
        issuer.Presentation.Listing.Security.RegistrationType = ListedSecurityType.Other;
        var document = await SeedDocument(
            issuer,
            "0000000101-26-000002",
            new DateOnly(2026, 6, 1),
            DocumentType.EightK,
            CombinedCoverEnvelope("0000000101", [], ("C", "Common Units", "ACME", null))
        );
        await SeedStaleRows(issuer, document, "GONE");
        return (issuer, document, await SeedOlder(issuer, "GONE"));
    }

    private async Task<Document> SeedOlder(EquityIssuer issuer, string symbol)
    {
        var older = await SeedDocument(
            issuer,
            "0000000101-26-000001",
            new DateOnly(2026, 3, 1),
            DocumentType.EightK
        );
        older.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        older.XbrlFactsAttempts = 1;
        DbContext.Add(Evidence(issuer, older, symbol));
        await DbContext.SaveChangesAsync();
        return older;
    }

    private async Task AssertRestated(EquityIssuer issuer, Document older)
    {
        (await Titles()).Should().Equal("Common Units");
        (await Symbols()).Should().Equal("ACME", "GONE");
        (await RegistrationType(issuer)).Should().Be(ListedSecurityType.Units);
        (await Versions(older))
            .Should()
            .Equal((XbrlFactExtractionService.CoverRestatementVersion, 0));
    }

    private async Task AssertNotRestated(EquityIssuer issuer, Document older)
    {
        (await Titles()).Should().Equal("GONE security");
        (await Symbols()).Should().Equal("GONE", "GONE");
        (await RegistrationType(issuer)).Should().Be(ListedSecurityType.Other);
        (await Versions(older)).Should().Equal((XbrlFactExtractionService.CurrentVersion, 1));
    }

    private async Task<List<string>> Titles()
    {
        await using var reader = Fixture.CreateDbContext();
        return await reader
            .Set<IssuerSecurityRegistration>()
            .Select(row => row.Title)
            .ToListAsync();
    }

    private async Task<List<string>> Symbols()
    {
        await using var reader = Fixture.CreateDbContext();
        return await reader
            .Set<EquityIssuerTickerEvidence>()
            .Select(row => row.Ticker)
            .OrderBy(ticker => ticker)
            .ToListAsync();
    }

    private async Task<ListedSecurityType?> RegistrationType(EquityIssuer issuer)
    {
        await using var reader = Fixture.CreateDbContext();
        return (
            await reader.Set<EquitySecurity>().SingleAsync(row => row.EquityIssuerId == issuer.Id)
        ).RegistrationType;
    }

    private async Task<List<(int Version, int Attempts)>> Versions(params Document[] documents)
    {
        await using var reader = Fixture.CreateDbContext();
        var stored = new List<(int, int)>();
        foreach (var document in documents)
        {
            var row = await reader.Set<Document>().SingleAsync(d => d.Id == document.Id);
            stored.Add((row.XbrlFactsVersion, row.XbrlFactsAttempts));
        }
        return stored;
    }

    private async Task<Document> Loaded(Document document)
    {
        await using var reader = Fixture.CreateDbContext();
        return await reader
            .Set<Document>()
            .Include(d => d.XbrlContent)
                .ThenInclude(file => file.FileContent)
            .Include(d => d.Issuer)
            .SingleAsync(d => d.Id == document.Id);
    }

    private static byte[] Compressed(string envelope) =>
        GzipCompressor.Compress(System.Text.Encoding.UTF8.GetBytes(envelope));

    // What a recapture stores: another file for the same document, which has to be read again.
    private static async Task<Guid> Replace(EquiblesFinancialDbContext context, Document document)
    {
        var capture = new File
        {
            Name = "xbrl-envelope",
            Extension = "gz",
            ContentType = "application/gzip",
        };
        context.Add(capture);
        await context.SaveChangesAsync();
        await context
            .Set<Document>()
            .Where(row => row.Id == document.Id)
            .ExecuteUpdateAsync(set =>
                set.SetProperty(row => row.XbrlContentId, capture.Id)
                    .SetProperty(row => row.XbrlFactsVersion, 0)
            );
        return capture.Id;
    }

    private async Task Prove(
        Document document,
        Guid capture,
        EquiblesFinancialDbContext context = null
    ) =>
        await (context ?? DbContext)
            .Set<IssuerSecurityRegistration>()
            .Where(row => row.AccessionNumber == document.AccessionNumber)
            .ExecuteUpdateAsync(set =>
                set.SetProperty(row => row.FullTitleDocumentId, document.Id)
                    .SetProperty(row => row.FullTitleXbrlContentId, capture)
            );

    // ── Readings against each other ─────────────────────────────────────────

    // Holds both readings, each with its own filing locked, until both are about to send the other's back.
    private async Task<Commands> AtOnce(Document first, Document second)
    {
        using var meeting = new CountdownEvent(2);
        var commands = new Commands
        {
            Before = async command =>
            {
                if (!command.Contains(SendBack, StringComparison.Ordinal) || meeting.IsSet)
                    return;
                meeting.Signal();
                await Task.Run(() => meeting.Wait(TimeSpan.FromSeconds(20)));
            },
        };
        await Task.WhenAll(
            Write(await Loaded(first), commands),
            Write(await Loaded(second), commands)
        );
        meeting.IsSet.Should().BeTrue("both readings held their own filing at the same time");
        return commands;
    }

    private async Task WaitForABlockedWriter()
    {
        await using var watcher = Fixture.CreateDbContext();
        for (var look = 0; look < 200; look++)
        {
            var waiting = await watcher
                .Database.SqlQueryRaw<int>(
                    "SELECT count(*)::int AS \"Value\" FROM pg_stat_activity "
                        + "WHERE datname = current_database() AND wait_event_type = 'Lock'"
                )
                .SingleAsync();
            if (waiting > 0)
                return;
            await Task.Delay(50);
        }
        throw new TimeoutException("No writer waited for the lock.");
    }

    // Writes what the document's own envelope states, as its extraction does.
    private Task Write(
        Document document,
        Commands commands,
        CancellationToken cancellationToken = default,
        bool hostRetries = false
    )
    {
        var cover = new InlineXbrlParser().ParseEnvelope(
            System.Text.Encoding.UTF8.GetString(
                GzipCompressor.Decompress(document.XbrlContent.FileContent.Bytes)
            )
        );
        return Service(Scopes(commands, hostRetries))
            .PersistCoverListings(
                document,
                cover.CoverListings,
                cover.CoverRegistrants,
                cancellationToken
            );
    }

    private static XbrlFactExtractionService Service(IServiceScopeFactory scopes)
    {
        var files = Substitute.For<IFileManager>();
        files
            .OpenRead(Arg.Any<File>())
            .Returns(call => new MemoryStream(call.Arg<File>().FileContent.Bytes, writable: false));
        return new XbrlFactExtractionService(
            scopes,
            new InlineXbrlParser(),
            new StandaloneXbrlParser(),
            files,
            NullLogger<XbrlFactExtractionService>()
        );
    }

    // A context for each scope, as the host gives.
    private IServiceScopeFactory Scopes(Commands commands, bool hostRetries = false) =>
        new ServiceCollection()
            .AddScoped(_ =>
                Fixture.CreateDbContext(
                    options => options.AddInterceptors(commands, commands.Transactions),
                    npgsql =>
                    {
                        if (hostRetries)
                            npgsql.EnableRetryOnFailure(5, TimeSpan.FromMilliseconds(10), null);
                    }
                )
            )
            .AddScoped<FinancialConceptRepository>()
            .AddScoped<EquityIssuerRepository>()
            .AddScoped<EquityIssuerTickerEvidenceRepository>()
            .AddScoped<IssuerSecurityRegistrationRepository>()
            .AddScoped<SecTickerDirectoryObservationRepository>()
            .AddScoped<IssuerCoverStatementRepository>()
            .AddScoped<IssuerCoverNameChangeRepository>()
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();

    private static string SqlStateOf(Exception exception)
    {
        for (var cause = exception; cause != null; cause = cause.InnerException)
            if (cause is PostgresException postgres)
                return postgres.SqlState;
        return null;
    }

    // Records the commands of every context it is given to, and fails the chosen one as often as asked.
    private sealed class Commands : DbCommandInterceptor
    {
        public const string Commit = "commit";

        private readonly List<string> _run = [];
        private readonly List<string> _conflicts = [];
        private readonly HashSet<Guid> _writeContexts = [];
        private int _failed;

        public Commands() => Transactions = new CommitFaults(this);

        public string FailOn { get; init; }
        public string SqlState { get; init; }
        public bool Lost { get; init; }
        public int Faults { get; init; }
        public Func<string, Task> Before { get; init; }
        public DbTransactionInterceptor Transactions { get; }

        /// <summary>The conflicts PostgreSQL itself reported.</summary>
        public List<string> Conflicts => _conflicts;

        /// <summary>How many contexts locked a filing to write its cover.</summary>
        public int WriteContexts => _writeContexts.Count;

        public int Count(string part) =>
            _run.Count(command => command.Contains(part, StringComparison.Ordinal));

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            await Run(command.CommandText, eventData.Context);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            await Run(command.CommandText, eventData.Context);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }

        public override Task CommandFailedAsync(
            DbCommand command,
            CommandErrorEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            if (eventData.Exception is PostgresException postgres)
                lock (_run)
                    _conflicts.Add(postgres.SqlState);
            return Task.CompletedTask;
        }

        private async Task Run(string command, DbContext context)
        {
            lock (_run)
            {
                _run.Add(command);
                if (command.Contains(Lock, StringComparison.Ordinal))
                    _writeContexts.Add(context.ContextId.InstanceId);
            }
            if (Before != null)
                await Before(command);
            Fail(command);
        }

        private void Fail(string command)
        {
            if (FailOn == null || !command.Contains(FailOn, StringComparison.Ordinal))
                return;
            if (Interlocked.Increment(ref _failed) > Faults)
                return;
            throw Lost ? new NpgsqlException("lost", new IOException("The connection closed."))
            : SqlState == null ? new InvalidOperationException("Not a conflict.")
            : new PostgresException("A fault of the test.", "ERROR", "ERROR", SqlState);
        }

        private sealed class CommitFaults(Commands commands) : DbTransactionInterceptor
        {
            public override ValueTask<InterceptionResult> TransactionCommittingAsync(
                DbTransaction transaction,
                TransactionEventData eventData,
                InterceptionResult result,
                CancellationToken cancellationToken = default
            )
            {
                commands.Fail(Commit);
                return ValueTask.FromResult(result);
            }
        }
    }
}
