using System.Data.Common;
using System.Reflection;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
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
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// End-to-end pin of the dimensional-fact extraction path (#877): a captured
/// gzipped inline-XBRL envelope goes in, dimensional FinancialFact rows with
/// their dimension set come out, and the consolidated fact in the
/// same envelope is left to the Company Facts API (not persisted) once the API
/// carries the accession; until then a 10-Q fills it. Also pins
/// idempotency — re-extracting the same document must not duplicate rows,
/// which exercises the DimensionsKey conflict target end to end against real
/// Postgres.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class XbrlFactExtractionServiceExtractTests : ParadeDbMcpTestBase
{
    private const string Accession = "0000320193-25-000001";

    public XbrlFactExtractionServiceExtractTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task Extract_CapturedInlineEnvelope_PersistsDimensionalFactWithChildAndSkipsConsolidated()
    {
        var document = await SeedDocument(
            InlineEnvelope().Replace("scheme=\"cik\"", "scheme=\"http://www.sec.gov/CIK\"")
        );
        await SeedCompanyFactsCoverage(document);
        var sut = BuildSut();

        var persisted = await sut.Extract(document, CancellationToken.None);

        persisted.Should().Be(1);

        var facts = await DbContext
            .Set<FinancialFact>()
            .Include(f => f.FinancialConcept)
            .Where(f => f.DocumentId == document.Id)
            .ToListAsync(CancellationToken.None);

        var fact = facts.Should().ContainSingle().Subject;
        fact.FinancialConcept.Taxonomy.Should().Be(FactTaxonomy.UsGaap);
        fact.FinancialConcept.Tag.Should()
            .Be("RevenueFromContractWithCustomerExcludingAssessedTax");
        fact.Unit.Should().Be("USD");
        fact.Value.Should().Be(46_222_000_000m);
        fact.AccessionNumber.Should().Be(Accession);
        // Dec-31 FYE + Jan–Mar duration resolves to Q1 2025.
        fact.FiscalYear.Should().Be(2025);
        fact.FiscalPeriod.Should().Be(SecFiscalPeriod.Q1);
        fact.DimensionsKey.Should().MatchRegex("^[0-9a-f]{64}$");

        // The combination is stored once as a set, under the key the fact carries.
        var member = (
            await DbContext
                .Set<FinancialDimensionSetMember>()
                .Where(m => m.DimensionSetKey == fact.DimensionsKey)
                .ToListAsync(CancellationToken.None)
        )
            .Should()
            .ContainSingle()
            .Subject;
        member.Axis.Should().Be("srt:ProductOrServiceAxis");
        member.Member.Should().Be("aapl:IPhoneMember");

        // A version replay repairs derived labels without duplicating facts or dimensions.
        var factId = fact.Id;
        fact.FiscalYear = 2024;
        fact.FiscalPeriod = SecFiscalPeriod.Q4;
        await DbContext.SaveChangesAsync();
        var secondRun = await sut.Extract(document, CancellationToken.None);
        secondRun.Should().Be(1);
        await DbContext.Entry(fact).ReloadAsync();
        fact.Id.Should().Be(factId);
        fact.FiscalYear.Should().Be(2025);
        fact.FiscalPeriod.Should().Be(SecFiscalPeriod.Q1);
        (
            await DbContext
                .Set<FinancialFact>()
                .CountAsync(f => f.DocumentId == document.Id, CancellationToken.None)
        )
            .Should()
            .Be(1);
        (await DbContext.Set<FinancialDimensionSetMember>().CountAsync(CancellationToken.None))
            .Should()
            .Be(1);
    }

    [Theory]
    [InlineData("decimals=\"-6\"", -6)]
    [InlineData("decimals=\"INF\"", int.MaxValue)]
    [InlineData("", null)]
    public async Task Extract_ReportedDecimals_AreStoredAndRewrittenWithTheValue(
        string attribute,
        int? expected
    )
    {
        var envelope = InlineEnvelope()
            .Replace("scheme=\"cik\"", "scheme=\"http://www.sec.gov/CIK\"")
            .Replace(
                "contextRef=\"IPhone\" unitRef=\"usd\" decimals=\"-6\"",
                $"contextRef=\"IPhone\" unitRef=\"usd\" {attribute}"
            );
        var document = await SeedDocument(envelope);
        await SeedCompanyFactsCoverage(document);
        var sut = BuildSut();

        await sut.Extract(document, CancellationToken.None);

        var fact = await DbContext
            .Set<FinancialFact>()
            .SingleAsync(f => f.DocumentId == document.Id && f.DimensionsKey != "");
        fact.Decimals.Should().Be(expected);

        // An update of the stored value writes the precision of the fact it came from.
        fact.Value = 1m;
        fact.Decimals = 2;
        await DbContext.SaveChangesAsync();
        await sut.Extract(document, CancellationToken.None);
        await DbContext.Entry(fact).ReloadAsync();
        fact.Value.Should().Be(46_222_000_000m);
        fact.Decimals.Should().Be(expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Extract_CalendarChange_RepairsLabelsUsingTheCapturedHistoricalCalendar(
        bool offPeriodFact
    )
    {
        var envelope = InlineEnvelope()
            .Replace("<html ", "<html xmlns:dei=\"http://xbrl.sec.gov/dei/2025\" ")
            .Replace("scheme=\"cik\"", "scheme=\"http://www.sec.gov/CIK\"")
            .Replace(
                "</body>",
                "<ix:nonNumeric name=\"dei:CurrentFiscalYearEndDate\" contextRef=\"Consolidated\">--12-31</ix:nonNumeric></body>"
            );
        if (offPeriodFact)
            envelope = envelope.Replace(
                "</body>",
                """
                <xbrli:context id="Future"><xbrli:entity><xbrli:identifier scheme="http://www.sec.gov/CIK">0000320193</xbrli:identifier>
                <xbrli:segment><xbrldi:explicitMember dimension="srt:ProductOrServiceAxis">aapl:IPhoneMember</xbrldi:explicitMember></xbrli:segment>
                </xbrli:entity><xbrli:period><xbrli:instant>2025-04-01</xbrli:instant></xbrli:period></xbrli:context>
                <ix:nonFraction name="us-gaap:RevenueFromContractWithCustomerExcludingAssessedTax" contextRef="Future" unitRef="usd">123</ix:nonFraction>
                </body>
                """
            );
        var document = await SeedDocument(envelope);
        await SeedCompanyFactsCoverage(document);
        await BuildSut().Extract(document, CancellationToken.None);
        var fact = await DbContext
            .Set<FinancialFact>()
            .SingleAsync(f =>
                f.DocumentId == document.Id && f.PeriodEnd == document.ReportingForDate
            );
        var originalId = fact.Id;
        var originalValue = fact.Value;
        var originalUnresolvedPeriod = offPeriodFact
            ? (
                await DbContext
                    .Set<FinancialFact>()
                    .SingleAsync(f =>
                        f.DocumentId == document.Id && f.PeriodEnd == new DateOnly(2025, 4, 1)
                    )
            ).FiscalPeriod
            : default;
        fact.FiscalPeriod = SecFiscalPeriod.Q3;
        document.Issuer.FiscalYearEndMonth = 6;
        document.Issuer.FiscalYearEndDay = 30;
        var annual = new Document
        {
            Issuer = document.Issuer,
            Content = document.Content,
            DocumentType = DocumentType.TenK,
            ReportingForDate = new(2024, 12, 31),
            ReportingDate = new(2025, 2, 1),
            AccessionNumber = "0000320193-25-000000",
        };
        DbContext.Add(annual);
        DbContext.Add(
            new FinancialFact
            {
                EquityIssuerId = document.EquityIssuerId,
                FinancialConceptId = fact.FinancialConceptId,
                Document = annual,
                Unit = "USD",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = new(2024, 1, 1),
                PeriodEnd = new(2024, 12, 31),
                FiscalYear = 2024,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                Value = 100m,
                Form = DocumentType.TenK,
                FiledDate = annual.ReportingDate,
                AccessionNumber = annual.AccessionNumber,
                DimensionsKey = "",
            }
        );
        await DbContext.SaveChangesAsync();
        if (offPeriodFact)
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var pending = await Assert.ThrowsAsync<FiscalCalendarEvidencePendingException>(() =>
                    BuildSut(true).Extract(document, CancellationToken.None)
                );
                pending.PersistedCount.Should().Be(1);
                pending.DeferredCount.Should().Be(1);
            }
            (await DbContext.Set<FinancialFact>().CountAsync(f => f.DocumentId == document.Id))
                .Should()
                .Be(2);
            (
                await DbContext
                    .Set<FinancialFact>()
                    .CountAsync(f =>
                        f.DocumentId == document.Id
                        && DbContext
                            .Set<FinancialDimensionSet>()
                            .Any(set => set.Key == f.DimensionsKey)
                    )
            )
                .Should()
                .Be(2);
            var unresolved = await DbContext
                .Set<FinancialFact>()
                .AsNoTracking()
                .SingleAsync(f =>
                    f.DocumentId == document.Id && f.PeriodEnd == new DateOnly(2025, 4, 1)
                );
            unresolved.Value.Should().Be(123m);
            unresolved.FiscalPeriod.Should().Be(originalUnresolvedPeriod);

            var scopes = ServiceScopeSubstitute.Create(
                (typeof(EquiblesFinancialDbContext), DbContext),
                (typeof(DocumentRepository), new DocumentRepository(DbContext)),
                (typeof(XbrlFactExtractionService), BuildSut(true)),
                (
                    typeof(BalanceSheetRefusalGate),
                    new BalanceSheetRefusalGate(
                        ServiceScopeSubstitute.Create(
                            (typeof(EquiblesFinancialDbContext), DbContext)
                        ),
                        NullLogger<BalanceSheetRefusalGate>()
                    )
                )
            );
            var worker = new XbrlFactsExtractionWorker(
                NullLogger<XbrlFactsExtractionWorker>(),
                scopes,
                new ErrorReporter(scopes, NullLogger<ErrorReporter>()),
                Options.Create(new XbrlFactsExtractionOptions { BatchSize = 1 })
            );
            await (Task)
                typeof(XbrlFactsExtractionWorker)
                    .GetMethod("DoWork", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(worker, [CancellationToken.None])!;
            document.XbrlFactsAttempts.Should().Be(Document.MaxXbrlFactsAttempts);
            document.XbrlFactsVersion.Should().BeLessThan(XbrlFactExtractionService.CurrentVersion);
            (await DbContext.Set<Error>().CountAsync()).Should().Be(0);
            (
                await XbrlFactsExtractionWorker
                    .SelectDueDocuments(
                        DbContext
                            .Set<Document>()
                            .Where(d => d.XbrlStatus == XbrlCaptureStatus.Captured),
                        DbContext.Set<FinancialFactsSyncStatus>(),
                        DbContext.Set<IssuerSecurityRegistration>(),
                        DbContext.Set<FinancialFact>()
                    )
                    .CountAsync()
            )
                .Should()
                .Be(0);
        }
        else
            (await BuildSut(true).Extract(document, CancellationToken.None)).Should().Be(1);
        await DbContext.Entry(fact).ReloadAsync();
        fact.Id.Should().Be(originalId);
        fact.Value.Should().Be(originalValue);
        fact.FiscalYear.Should().Be(2025);
        fact.FiscalPeriod.Should().Be(SecFiscalPeriod.Q1);
        document.Issuer.FiscalYearEndMonth.Should().Be(6);
    }

    private ServiceProvider Writers(
        IFinancialFactWritePolicy observer,
        params IInterceptor[] interceptors
    ) =>
        new ServiceCollection()
            .AddSingleton(observer)
            .AddScoped(_ =>
                Fixture.CreateDbContext(
                    options => options.AddInterceptors(interceptors),
                    npgsql => npgsql.EnableRetryOnFailure(1, TimeSpan.Zero, null)
                )
            )
            .AddScoped<FinancialConceptRepository>()
            .BuildServiceProvider(validateScopes: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Extract_ObserverFailure_RollsBackCapturedProfit(bool cancel)
    {
        var document = await SeedEuropeanReport(false, true);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var observer = new FactWriteObserver(
            async (db, token) =>
            {
                var profit = await db.Set<FinancialFact>()
                    .SingleAsync(f => f.FinancialConcept.Tag == "ProfitLoss", token);
                profit.Value.Should().Be(1_054_000_000m);
                await db.Set<EquityIssuer>()
                    .Where(i => i.Id == document.EquityIssuerId)
                    .ExecuteUpdateAsync(set => set.SetProperty(i => i.Name, "Dependent"), token);
                if (cancel)
                    limit.Cancel();
                else
                    throw new InvalidOperationException("Reconciliation failed");
            }
        );
        await using var services = Writers(observer);
        var service = BuildSut(factory: services.GetRequiredService<IServiceScopeFactory>());
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                service.Extract(document, limit.Token)
            );
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.Extract(document, limit.Token)
            );

        observer.Publications.Should().Be(1);
        observer.Locks.Should().Equal(document.EquityIssuerId);
        (await DbContext.Set<FinancialFact>().AnyAsync()).Should().BeFalse();
        (await DbContext.Set<EquityIssuer>().AsNoTracking().SingleAsync())
            .Name.Should()
            .Be(document.Issuer.Name);
    }

    [Fact]
    public async Task Extract_WaitsForFirstBindingBeforeLockingTheCheckedReportAndRetriesAsAUnit()
    {
        var document = await SeedEuropeanReport(false, true);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = limit.Token;
        var attempts = new List<EquiblesFinancialDbContext>();
        var observer = new FactWriteObserver(
            async (db, ct) =>
            {
                attempts.Add(db);
                var issuer = await db.Set<EquityIssuer>().SingleAsync(ct);
                issuer.Name.Should().Be("First binding");
                (
                    await db.Set<FinancialFact>()
                        .CountAsync(f => f.FinancialConcept.Tag == "ProfitLoss", ct)
                )
                    .Should()
                    .Be(1);
                issuer.Name = "Reconciled";
                await db.SaveChangesAsync(ct);
                if (attempts.Count == 1)
                    throw new TimeoutException();
            }
        );
        await using var services = Writers(observer);
        var service = BuildSut(factory: services.GetRequiredService<IServiceScopeFactory>());
        await using var other = Fixture.CreateDbContext();
        await using var binding = await other.Database.BeginTransactionAsync(token);
        await FactWriteObserver.Lock(other, document.EquityIssuerId, token);
        var extraction = service.Extract(document, token);
        await observer.Waiting.Task.WaitAsync(token);
        // A separate FOR SHARE taken before waiting for this lock would block the binding.
        await other.Database.ExecuteSqlInterpolatedAsync(
            $"""SELECT 1 FROM "Document" WHERE "Id" = {document.Id} FOR UPDATE NOWAIT""",
            token
        );
        await other
            .Set<EquityIssuer>()
            .Where(i => i.Id == document.EquityIssuerId)
            .ExecuteUpdateAsync(set => set.SetProperty(i => i.Name, "First binding"), token);
        await binding.CommitAsync(token);
        await extraction.WaitAsync(token);

        attempts.Should().HaveCount(2);
        attempts[0].Should().NotBeSameAs(attempts[1]);
        (await DbContext.Set<EquityIssuer>().AsNoTracking().SingleAsync(token))
            .Name.Should()
            .Be("Reconciled");
        (
            await DbContext
                .Set<FinancialFact>()
                .CountAsync(f => f.FinancialConcept.Tag == "ProfitLoss", token)
        )
            .Should()
            .Be(1);
    }

    [Theory]
    [InlineData("1,234,56", true)]
    [InlineData("1234,56", false)]
    public async Task Extract_UnreadableOrCorrectedProfitRollsBackWithTheFiling(
        string printed,
        bool withdrawn
    )
    {
        var document = await SeedEuropeanReport(false, true, printed);
        var profit = new FinancialConcept { Taxonomy = FactTaxonomy.IfrsFull, Tag = "ProfitLoss" };
        DbContext.Add(
            new FinancialFact
            {
                FinancialConcept = profit,
                EquityIssuerId = document.EquityIssuerId,
                DocumentId = document.Id,
                Form = document.DocumentType,
                AccessionNumber = document.AccessionNumber,
                FiledDate = document.ReportingDate,
                Unit = "GBP",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = new DateOnly(2022, 1, 1),
                PeriodEnd = new DateOnly(2022, 12, 31),
                Value = 123_456_000_000m,
            }
        );
        await DbContext.SaveChangesAsync();
        var observer = new FactWriteObserver(
            async (db, token) =>
            {
                var row = await db.Set<FinancialFact>()
                    .SingleOrDefaultAsync(f => f.FinancialConceptId == profit.Id, token);
                if (withdrawn)
                    row.Should().BeNull();
                else
                    row.Value.Should().Be(1_234_560_000m);
                var refused = await db.Set<FinancialFactRefusal>()
                    .AnyAsync(f => f.FinancialConceptId == profit.Id, token);
                refused.Should().Be(withdrawn);
                throw new InvalidOperationException("Reconciliation failed");
            }
        );
        await using var services = Writers(observer);
        var service = BuildSut(factory: services.GetRequiredService<IServiceScopeFactory>());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.Extract(document, CancellationToken.None)
        );
        observer.Publications.Should().Be(1);
        (await DbContext.Set<FinancialFact>().AsNoTracking().SingleAsync())
            .Value.Should()
            .Be(123_456_000_000m);
        (await DbContext.Set<FinancialFactRefusal>().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Extract_FailedCommitRollsBackCoveredPrecisionAndSegmentTogether()
    {
        var document = await SeedSyntheticCoveredQuarter();
        var total = await SeedCompanyFactsTotal(document, "NetIncomeLoss", 12_000_000m);
        var observer = new FactWriteObserver(
            async (db, token) =>
            {
                (await db.Set<FinancialFact>().SingleAsync(f => f.Id == total.Id, token))
                    .Decimals.Should()
                    .Be(-6);
                (await db.Set<FinancialFact>().AnyAsync(f => f.DimensionsKey != "", token))
                    .Should()
                    .BeTrue();
            }
        );
        await using var services = Writers(
            observer,
            new FailedCommit(() => observer.Publications > 0)
        );
        var service = BuildSut(factory: services.GetRequiredService<IServiceScopeFactory>());
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.Extract(document, CancellationToken.None)
        );
        error.Message.Should().Be("Commit refused");
        observer.Publications.Should().Be(1);
        await DbContext.Entry(total).ReloadAsync();
        total.Decimals.Should().BeNull();
        (await DbContext.Set<FinancialFact>().AnyAsync(f => f.DimensionsKey != ""))
            .Should()
            .BeFalse();
    }

    // The cover's evidence commits on its own before the figures are published.
    private sealed class FailedCommit(Func<bool> published) : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        ) =>
            published()
                ? throw new InvalidOperationException("Commit refused")
                : ValueTask.FromResult(result);
    }

    [Fact]
    public async Task Extract_UnrelatedConsolidatedFigures_KeepTheirOrdinaryWrites()
    {
        var document = await SeedEuropeanReport(true, false);
        var observer = new FactWriteObserver((_, _) => throw new InvalidOperationException());
        await using var services = Writers(observer);
        await BuildSut(factory: services.GetRequiredService<IServiceScopeFactory>())
            .Extract(document, CancellationToken.None);
        observer.Locks.Should().BeEmpty();
        (await DbContext.Set<FinancialFact>().AnyAsync()).Should().BeTrue();
    }

    private XbrlFactExtractionService BuildSut(
        bool historicalCalendar = false,
        IOptions<FinancialFactsPersistenceOptions> persistenceOptions = null,
        EquiblesFinancialDbContext context = null,
        IServiceScopeFactory factory = null
    )
    {
        context ??= DbContext;
        var scopeFactory =
            factory
            ?? ServiceScopeSubstitute.Create(
                (typeof(EquiblesFinancialDbContext), context),
                (typeof(FinancialConceptRepository), new FinancialConceptRepository(context)),
                (typeof(EquityListingRepository), new EquityListingRepository(context))
            );
        var fileManager = Substitute.For<IFileManager>();
        fileManager.GetContent(Arg.Any<File>()).Returns(ci => ((File)ci[0]).FileContent.Bytes);
        return new XbrlFactExtractionService(
            scopeFactory,
            new InlineXbrlParser(),
            new StandaloneXbrlParser(),
            fileManager,
            NullLogger<XbrlFactExtractionService>(),
            historicalCalendar
                ? new FiscalCalendarEvidenceReader(
                    scopeFactory,
                    fileManager,
                    new InlineXbrlParser()
                )
                : null,
            persistenceOptions,
            trackingContext: DbContext
        );
    }

    [Theory]
    [InlineData(null, new[] { 3 })]
    [InlineData(1, new[] { 1, 1, 1 })]
    [InlineData(2, new[] { 2, 1 })]
    [InlineData(0, new[] { 3 })]
    [InlineData(-5, new[] { 3 })]
    public async Task Extract_ConfiguredBatchSize_PersistsDimensionalAndConsolidatedFacts(
        int? batchSize,
        int[] expectedBatches
    )
    {
        const string tag = "RevenueFromContractWithCustomerExcludingAssessedTax";
        var envelope = InlineEnvelope()
            .Replace("scheme=\"cik\"", "scheme=\"http://www.sec.gov/CIK\"");
        var bodyStart = envelope.IndexOf("<ix:nonFraction", StringComparison.Ordinal);
        var facts = envelope[bodyStart..envelope.IndexOf("</body>", StringComparison.Ordinal)];
        envelope = envelope.Replace(
            "</body>",
            facts.Replace(tag, "Revenues") + facts.Replace(tag, "NetIncomeLoss") + "</body>"
        );
        var document = await SeedDocument(envelope);
        document.DocumentType = DocumentType.SixK;
        await DbContext.SaveChangesAsync();
        var batches = new FinancialFactBatchInterceptor();
        await using var context = Fixture.CreateDbContext(options =>
            options.AddInterceptors(batches)
        );
        var sut = BuildSut(
            persistenceOptions: batchSize.HasValue
                ? Options.Create(
                    new FinancialFactsPersistenceOptions { InsertBatchSize = batchSize.Value }
                )
                : null,
            context: context
        );

        (await sut.Extract(document, CancellationToken.None)).Should().Be(6);

        batches.FactBatchSizes.Should().Equal(expectedBatches.Concat(expectedBatches));
        // A fact is never stored before the set its key names.
        batches
            .InsertedTables.IndexOf(nameof(FinancialDimensionSetMember))
            .Should()
            .BeInRange(0, batches.InsertedTables.IndexOf(nameof(FinancialFact)) - 1);
        (await DbContext.Set<FinancialFact>().CountAsync(f => f.DocumentId == document.Id))
            .Should()
            .Be(6);
        (await DbContext.Set<FinancialDimensionSetMember>().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Extract_ForeignReport_FillsMissingConsolidatedFactWithoutOverwritingExistingRow()
    {
        var document = await SeedDocument(
            InlineEnvelope().Replace("scheme=\"cik\"", "scheme=\"http://www.sec.gov/CIK\"")
        );
        document.DocumentType = DocumentType.SixK;
        await DbContext.SaveChangesAsync();
        var sut = BuildSut();

        (await sut.Extract(document, CancellationToken.None)).Should().Be(2);
        var consolidated = await DbContext
            .Set<FinancialFact>()
            .SingleAsync(f => f.DocumentId == document.Id && f.DimensionsKey == "");
        consolidated.Form.Should().Be(DocumentType.SixK);
        consolidated.PeriodStart.Should().Be(new DateOnly(2025, 1, 1));
        consolidated.PeriodEnd.Should().Be(new DateOnly(2025, 3, 31));
        var id = consolidated.Id;

        // Model an authoritative API row occupying this exact natural key.
        consolidated.Value = 999m;
        consolidated.FiscalYear = 2024;
        consolidated.FiscalPeriod = SecFiscalPeriod.Q4;
        consolidated.DocumentId = null;
        consolidated.Frame = "CY2025Q1";
        await DbContext.SaveChangesAsync();
        await sut.Extract(document, CancellationToken.None);
        await DbContext.Entry(consolidated).ReloadAsync();

        consolidated.Id.Should().Be(id);
        consolidated.Value.Should().Be(999m);
        consolidated.FiscalYear.Should().Be(2025);
        consolidated.FiscalPeriod.Should().Be(SecFiscalPeriod.Q1);
        consolidated.DocumentId.Should().BeNull();
        consolidated.Frame.Should().Be("CY2025Q1");
        (
            await DbContext
                .Set<FinancialFact>()
                .CountAsync(f => f.EquityIssuerId == document.EquityIssuerId)
        )
            .Should()
            .Be(2);
    }

    // Both fill branches: a resolvable period refreshes fiscal labels, one without a fiscal year
    // end updates nothing else. Either way only the same reported value takes the precision.
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Extract_ConsolidatedFillOverAnApiRow_TakesThePrecisionOnlyForTheSameValue(
        bool withoutFiscalYearEnd,
        bool sameValue
    )
    {
        var document = await SeedDocument(
            InlineEnvelope().Replace("scheme=\"cik\"", "scheme=\"http://www.sec.gov/CIK\"")
        );
        document.DocumentType = DocumentType.SixK;
        if (withoutFiscalYearEnd)
        {
            document.Issuer.FiscalYearEndMonth = null;
            document.Issuer.FiscalYearEndDay = null;
        }
        await DbContext.SaveChangesAsync();
        var sut = BuildSut();
        await sut.Extract(document, CancellationToken.None);
        var consolidated = await DbContext
            .Set<FinancialFact>()
            .SingleAsync(f => f.DocumentId == document.Id && f.DimensionsKey == "");
        consolidated.Decimals.Should().Be(-6);

        // Model the API row under this natural key: no precision, its own provenance.
        var value = sameValue ? consolidated.Value : 999m;
        consolidated.Value = value;
        consolidated.Decimals = null;
        consolidated.Source = FinancialFactSource.CompanyFacts;
        consolidated.DocumentId = null;
        consolidated.FiscalYear = 2000;
        await DbContext.SaveChangesAsync();
        await sut.Extract(document, CancellationToken.None);
        await DbContext.Entry(consolidated).ReloadAsync();

        // Pins which branch ran: only the resolvable period refreshes the labels.
        consolidated.FiscalYear.Should().Be(withoutFiscalYearEnd ? 2000 : 2025);
        consolidated.Decimals.Should().Be(sameValue ? -6 : null);
        consolidated.Value.Should().Be(value);
        consolidated.Source.Should().Be(FinancialFactSource.CompanyFacts);
        consolidated.DocumentId.Should().BeNull();
    }

    [Fact]
    public async Task Extract_ForeignInstantWithoutFye_PreservesExistingAnnualIdentity()
    {
        var envelope = InlineEnvelope()
            .Replace("scheme=\"cik\"", "scheme=\"http://www.sec.gov/CIK\"")
            .Replace(
                "<xbrli:startDate>2025-01-01</xbrli:startDate><xbrli:endDate>2025-03-31</xbrli:endDate>",
                "<xbrli:instant>2025-12-31</xbrli:instant>"
            );
        var document = await SeedDocument(envelope);
        document.DocumentType = DocumentType.SixK;
        document.ReportingDate = new DateOnly(2026, 2, 1);
        document.ReportingForDate = new DateOnly(2025, 12, 31);
        document.Issuer.FiscalYearEndMonth = null;
        document.Issuer.FiscalYearEndDay = null;
        await DbContext.SaveChangesAsync();
        var sut = BuildSut();
        await sut.Extract(document, CancellationToken.None);
        var consolidated = await DbContext
            .Set<FinancialFact>()
            .SingleAsync(f => f.DocumentId == document.Id && f.DimensionsKey == "");
        consolidated.FiscalYear = 2025;
        consolidated.FiscalPeriod = SecFiscalPeriod.FullYear;
        consolidated.Value = 999m;
        consolidated.DocumentId = null;
        await DbContext.SaveChangesAsync();

        await sut.Extract(document, CancellationToken.None);
        await DbContext.Entry(consolidated).ReloadAsync();

        consolidated.FiscalYear.Should().Be(2025);
        consolidated.FiscalPeriod.Should().Be(SecFiscalPeriod.FullYear);
        consolidated.Value.Should().Be(999m);
        consolidated.DocumentId.Should().BeNull();
    }

    [Theory]
    [InlineData("EsefAnnualReport", "529900G4A1IKOKC22K56", 2)]
    [InlineData("EsefAnnualReport", "529900S21EQ1BO4ESM68", 0)]
    [InlineData("EsefReport", "529900G4A1IKOKC22K56", 2)]
    [InlineData("EsefReport", "529900S21EQ1BO4ESM68", 0)]
    public async Task Extract_CapturedJson_PersistsOnlyExactIssuerFacts(
        string form,
        string issuerLei,
        int expected
    )
    {
        var json = await System.IO.File.ReadAllTextAsync(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "Esef",
                "ctt-2022-json-excerpt.json"
            )
        );
        var document = await SeedDocument(json);
        document.DocumentType = DocumentType.FromValue(form);
        document.XbrlType = XbrlType.JsonXbrl;
        document.ReportingForDate = new DateOnly(2022, 12, 31);
        document.ReportingDate = new DateOnly(2023, 9, 5);
        document.Issuer.Cik = null;
        document.Issuer.LegalEntityIdentifier = issuerLei;
        await DbContext.SaveChangesAsync();

        (await BuildSut().Extract(document, CancellationToken.None)).Should().Be(expected);
        (await BuildSut().Extract(document, CancellationToken.None)).Should().Be(expected);

        var facts = await DbContext
            .Set<FinancialFact>()
            .Where(fact => fact.EquityIssuerId == document.EquityIssuerId)
            .OrderBy(fact => fact.PeriodEnd)
            .ToListAsync();
        facts.Should().HaveCount(expected);
        if (expected == 0)
            return;
        facts[0].Value.Should().Be(6327424m);
        facts[1].Value.Should().Be(6183979m);
        facts[0].PeriodEnd.Should().Be(new DateOnly(2021, 12, 31));
        facts[1].PeriodEnd.Should().Be(new DateOnly(2022, 12, 31));
        facts
            .Should()
            .OnlyContain(fact =>
                fact.Unit == "EUR"
                && fact.Form == document.DocumentType
                && fact.DocumentId == document.Id
                && fact.DimensionsKey == ""
                && fact.AccessionNumber == Accession
            );
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Extract_ImpossibleAnnualDate_KeepsOnlyFiledEvidence(bool json, bool proof)
    {
        var document = await SeedEuropeanReport(json, proof);
        var original = document.XbrlContent.FileContent.Bytes.ToArray();
        var service = BuildSut();
        await service.Extract(document, CancellationToken.None);
        await service.Extract(document, CancellationToken.None);

        await using var verify = Fixture.CreateDbContext();
        var saved = await verify
            .Set<Document>()
            .Include(d => d.XbrlContent)
                .ThenInclude(file => file.FileContent)
            .SingleAsync(d => d.Id == document.Id);
        saved.XbrlContent.FileContent.Bytes.Should().Equal(original);
        var text = System.Text.Encoding.UTF8.GetString(GzipCompressor.Decompress(original));
        var lei = document.Issuer.LegalEntityIdentifier;
        var end = json
            ? EsefAnnualPeriod.Prove(
                new JsonXbrlParser().Parse(text),
                lei,
                saved.ReportingForDate,
                saved.ReportingDate
            )
            : EsefAnnualPeriod.ProveInline(text, lei, saved.ReportingForDate, saved.ReportingDate);
        var yearEnd = new DateOnly(2022, 12, 31);
        end.Should().Be(proof ? yearEnd : null);
        var facts = await verify
            .Set<FinancialFact>()
            .Where(f => f.DocumentId == document.Id)
            .ToListAsync();
        facts.Should().HaveCount(json ? 2 : 3);
        facts.Should().OnlyContain(f => f.PeriodEnd == yearEnd && f.FiscalYear == 2022);
        facts.Where(f => f.DimensionsKey != "").Should().HaveCount(json ? 0 : 1);
        (await verify.Set<FinancialFactRefusal>().AnyAsync(r => r.DocumentId == document.Id))
            .Should()
            .BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Extract_ReopenedDuringRead_RejectsFactsAndLateStamp(bool changePeriod)
    {
        var document = await SeedEuropeanReport(false, true);
        document.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion - 1;
        document.XbrlCalendarEvidenceFingerprint = "before";
        await DbContext.SaveChangesAsync();
        XbrlFactExtractionService.BeginAttempt(document, "after");

        await using var other = Fixture.CreateDbContext();
        await using var correction = await other.Database.BeginTransactionAsync();
        var period = changePeriod ? new DateOnly(2022, 12, 31) : document.ReportingForDate;
        await other
            .Set<Document>()
            .Where(d => d.Id == document.Id)
            .ExecuteUpdateAsync(setters =>
                setters
                    .SetProperty(d => d.ReportingForDate, period)
                    .SetProperty(d => d.XbrlFactsVersion, 0)
                    .SetProperty(d => d.XbrlFactsAttempts, 0)
            );
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var extraction = BuildSut().Extract(document, limit.Token);
        await correction.CommitAsync(limit.Token);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => extraction);
        (await other.Set<FinancialFact>().AnyAsync(f => f.DocumentId == document.Id))
            .Should()
            .BeFalse();
        (await other.Set<FinancialDimensionSetMember>().AnyAsync()).Should().BeFalse();

        document.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        (await EsefExtractionAttempt.TrySave(DbContext, document, limit.Token)).Should().BeFalse();
        await DbContext.SaveChangesAsync();
        var saved = await other.Set<Document>().SingleAsync(d => d.Id == document.Id);
        saved.XbrlFactsVersion.Should().Be(0);
        saved.XbrlFactsAttempts.Should().Be(0);
        saved.XbrlCalendarEvidenceFingerprint.Should().Be("before");
        saved.ReportingForDate.Should().Be(period);
    }

    [Fact]
    public async Task TrySave_VersionResetWhileStampWaits_DoesNotMarkReopenedReportComplete()
    {
        var document = await SeedEuropeanReport(false, true);
        document.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion - 1;
        await DbContext.SaveChangesAsync();
        XbrlFactExtractionService.BeginAttempt(document, "new-calendar");
        await using var reader = Fixture.CreateDbContext();
        await BuildSut(context: reader).Extract(document, CancellationToken.None);
        document.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;

        await using var other = Fixture.CreateDbContext();
        await using var correction = await other.Database.BeginTransactionAsync();
        await other
            .Set<Document>()
            .Where(d => d.Id == document.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(d => d.XbrlFactsVersion, 0));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var pending = EsefExtractionAttempt.TrySave(DbContext, document, limit.Token);
        await correction.CommitAsync(limit.Token);
        (await pending).Should().BeFalse();
        var saved = await other.Set<Document>().SingleAsync(d => d.Id == document.Id);
        saved.XbrlFactsVersion.Should().Be(0);
        saved.XbrlCalendarEvidenceFingerprint.Should().BeNull();
    }

    [Fact]
    public async Task Extract_MissingBounds_DefersWithoutPublishing()
    {
        var document = await SeedEuropeanReport(true, false);
        document.ReportingForDate = default;
        document.ReportingDate = default;
        await DbContext.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            BuildSut().Extract(document, CancellationToken.None)
        );
        (await DbContext.Set<FinancialFact>().AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(Document.MaxXbrlFactsAttempts)]
    public async Task TrySave_OnlyUnchangedReportKeepsAttemptFingerprint(int attempts)
    {
        var document = await SeedEuropeanReport(true, true);
        XbrlFactExtractionService.BeginAttempt(document, "current");
        document.XbrlFactsAttempts = attempts;
        (await EsefExtractionAttempt.TrySave(DbContext, document, CancellationToken.None))
            .Should()
            .BeTrue();
        var saved = await DbContext
            .Set<Document>()
            .Include(d => d.Issuer)
            .SingleAsync(d => d.Id == document.Id);
        saved.XbrlFactsAttempts.Should().Be(attempts);
        saved.XbrlCalendarEvidenceFingerprint.Should().Be("current");
        saved.XbrlFactsVersion.Should().Be(0);

        await using var other = Fixture.CreateDbContext();
        await other
            .Set<Document>()
            .Where(d => d.Id == saved.Id)
            .ExecuteUpdateAsync(setters =>
                setters.SetProperty(d => d.XbrlContentId, saved.ContentId)
            );
        XbrlFactExtractionService.BeginAttempt(saved, "late");
        saved.XbrlFactsAttempts++;
        (await EsefExtractionAttempt.TrySave(DbContext, saved, CancellationToken.None))
            .Should()
            .BeFalse();
        var current = await other.Set<Document>().SingleAsync(d => d.Id == saved.Id);
        current.XbrlFactsAttempts.Should().Be(attempts);
        current.XbrlCalendarEvidenceFingerprint.Should().Be("current");
    }

    private async Task<Document> SeedEuropeanReport(bool json, bool proof, string profit = "1,054")
    {
        const string lei = "YF0Y5B0IB8SM0ZFG9G81";
        var flow = proof ? "ProfitLoss" : "Revenue";
        var envelope = json
            ? $$$"""
                {"documentInfo":{"documentType":"https://xbrl.org/2021/xbrl-json","taxonomy":["report.xsd"],
                  "namespaces":{"ifrs-full":"https://xbrl.ifrs.org/taxonomy/2022/ifrs-full","iso4217":"http://www.xbrl.org/2003/iso4217","lei":"http://standards.iso.org/iso/17442"}},
                 "facts":{
                  "a":{"value":"100","dimensions":{"concept":"ifrs-full:Assets","entity":"lei:{{{lei}}}","unit":"iso4217:EUR","period":"2023-01-01T00:00:00"}},
                  "b":{"value":"10","dimensions":{"concept":"ifrs-full:{{{flow}}}","entity":"lei:{{{lei}}}","unit":"iso4217:EUR","period":"2022-01-01T00:00:00/2023-01-01T00:00:00"}},
                  "c":{"value":"11","dimensions":{"concept":"ifrs-full:Equity","entity":"lei:{{{lei}}}","unit":"iso4217:EUR","period":"2033-01-01T00:00:00"}}
                 }}
                """
            : (
                await System.IO.File.ReadAllTextAsync(
                    Path.Combine(
                        AppContext.BaseDirectory,
                        "TestAssets",
                        "Esef",
                        "aviva-2025-declared-dividend-excerpt.xhtml"
                    )
                )
            )
                .Replace("1,054", profit)
                .Replace("2025-", "2022-")
                .Replace("2026-03-02", "2032-12-31")
                .Replace("ifrs-full:ProfitLoss", $"ifrs-full:{flow}")
                .Replace(
                    "</ix:resources>",
                    $"""
                    <xbrli:context id="cut"><xbrli:entity><xbrli:identifier scheme="http://standards.iso.org/iso/17442">{lei}</xbrli:identifier></xbrli:entity><xbrli:period><xbrli:instant>2022-12-31</xbrli:instant></xbrli:period><xbrli:scenario><xbrldi:explicitMember dimension="ifrs-full:ComponentsOfEquityAxis">ifrs-full:IssuedCapitalMember</xbrldi:explicitMember></xbrli:scenario></xbrli:context>
                    </ix:resources>
                    """
                )
                .Replace(
                    "</body>",
                    """<ix:nonFraction name="ifrs-full:Equity" contextRef="cut" unitRef="u-5" decimals="0">7</ix:nonFraction></body>"""
                );
        var document = await SeedDocument(envelope);
        document.DocumentType = DocumentType.EsefAnnualReport;
        document.XbrlType = json ? XbrlType.JsonXbrl : XbrlType.InlineIxbrl;
        document.ReportingForDate = new DateOnly(2032, 12, 31);
        document.ReportingDate = new DateOnly(2023, 4, 4);
        document.Issuer.Cik = null;
        document.Issuer.LegalEntityIdentifier = lei;
        await DbContext.SaveChangesAsync();
        return document;
    }

    // Aviva's FY2025 report dates the dividend its board declared on 2 March 2026. An annual report publishes nothing
    // later than its year, with or without a dimension; a general one nothing later than its filing day.
    [Theory]
    [InlineData("EsefAnnualReport", "2025-12-31", "2026-03-05", new[] { "Assets", "ProfitLoss" })]
    [InlineData("EsefAnnualReport", "2032-12-31", "2026-03-01", new[] { "Assets", "ProfitLoss" })]
    [InlineData("EsefReport", "2026-03-02", "2026-03-01", new[] { "Assets", "ProfitLoss" })]
    [InlineData(
        "EsefReport",
        "2026-03-02",
        "2026-03-05",
        new[]
        {
            "Assets",
            "DividendsProposedOrDeclaredBeforeFinancialStatementsAuthorisedForIssueButNotRecognisedAsDistributionToOwners",
            "DividendsProposedOrDeclaredBeforeFinancialStatementsAuthorisedForIssueButNotRecognisedAsDistributionToOwnersPerShare",
            "Equity",
            "ProfitLoss",
        }
    )]
    public async Task Extract_EuropeanReportWithLaterFigures_LeavesThemOut(
        string form,
        string reportingFor,
        string filed,
        string[] expected
    )
    {
        const string lei = "YF0Y5B0IB8SM0ZFG9G81";
        var html = await System.IO.File.ReadAllTextAsync(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "Esef",
                "aviva-2025-declared-dividend-excerpt.xhtml"
            )
        );
        html = html.Replace(
                "</ix:resources>",
                $"""
                <xbrli:context id="qualified"><xbrli:entity><xbrli:identifier scheme="http://standards.iso.org/iso/17442">{lei}</xbrli:identifier></xbrli:entity><xbrli:period><xbrli:instant>2026-03-02</xbrli:instant></xbrli:period><xbrli:scenario><xbrldi:explicitMember dimension="ifrs-full:ComponentsOfEquityAxis">ifrs-full:IssuedCapitalMember</xbrldi:explicitMember></xbrli:scenario></xbrli:context>
                </ix:resources>
                """
            )
            .Replace(
                "</body>",
                """<ix:nonFraction name="ifrs-full:Equity" contextRef="qualified" unitRef="u-5" decimals="0">7</ix:nonFraction></body>"""
            );
        var document = await SeedDocument(html);
        document.DocumentType = DocumentType.FromValue(form);
        document.XbrlType = XbrlType.InlineIxbrl;
        document.ReportingForDate = DateOnly.Parse(reportingFor);
        document.ReportingDate = DateOnly.Parse(filed);
        document.Issuer.Cik = null;
        document.Issuer.LegalEntityIdentifier = lei;
        await DbContext.SaveChangesAsync();

        await BuildSut().Extract(document, CancellationToken.None);

        var tags = await DbContext
            .Set<FinancialFact>()
            .Where(fact => fact.EquityIssuerId == document.EquityIssuerId)
            .Select(fact => fact.FinancialConcept.Tag)
            .ToListAsync();
        tags.Should().BeEquivalentTo(expected);
    }

    // Legrand tags its fixed-asset purchases with its own concept from FY2023; the JSON years must land on the same
    // company-specific row the inline years use, consolidated only.
    [Fact]
    public async Task Extract_CapturedJson_KeepsTheFilersConsolidatedConcepts()
    {
        var json = await System.IO.File.ReadAllTextAsync(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "Esef",
                "legrand-2025-json-excerpt.json"
            )
        );
        var document = await SeedDocument(json);
        document.DocumentType = DocumentType.EsefAnnualReport;
        document.XbrlType = XbrlType.JsonXbrl;
        document.ReportingForDate = new DateOnly(2025, 12, 31);
        document.ReportingDate = new DateOnly(2026, 4, 9);
        document.Issuer.Cik = null;
        document.Issuer.LegalEntityIdentifier = "969500XXRPGD7HCAFA90";
        await DbContext.SaveChangesAsync();

        await BuildSut().Extract(document, CancellationToken.None);

        var custom = await DbContext
            .Set<FinancialFact>()
            .Where(fact =>
                fact.EquityIssuerId == document.EquityIssuerId
                && fact.FinancialConcept.Taxonomy == FactTaxonomy.Custom
            )
            .OrderBy(fact => fact.PeriodEnd)
            .Select(fact => new
            {
                fact.FinancialConcept.Tag,
                fact.PeriodEnd,
                fact.Value,
                fact.DimensionsKey,
            })
            .ToListAsync();
        custom
            .Should()
            .BeEquivalentTo(
                new[]
                {
                    new
                    {
                        Tag = "legrand:AcquisitionActifsImmobilises",
                        PeriodEnd = new DateOnly(2024, 12, 31),
                        Value = 210300000m,
                        DimensionsKey = "",
                    },
                    new
                    {
                        Tag = "legrand:AcquisitionActifsImmobilises",
                        PeriodEnd = new DateOnly(2025, 12, 31),
                        Value = 221100000m,
                        DimensionsKey = "",
                    },
                },
                options => options.WithStrictOrdering()
            );
    }

    // Wolters Kluwer's FY2025 report tags its EPS as AED per share beside euro statements. The re-read
    // stores euros and removes the rows an earlier read kept under the filed currency, also those stored before facts
    // carried a source, which read as Company Facts.
    [Theory]
    [InlineData(FinancialFactSource.CompanyFacts)]
    [InlineData(FinancialFactSource.FilingXbrl)]
    public async Task Extract_EsefPerShareInAnUnusedCurrency_StoresTheReportCurrencyAndDropsTheFiledRows(
        FinancialFactSource source
    )
    {
        var json = await System.IO.File.ReadAllTextAsync(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "Esef",
                "wolterskluwer-2025-json-excerpt.json"
            )
        );
        var document = await SeedDocument(json);
        document.DocumentType = DocumentType.EsefAnnualReport;
        document.XbrlType = XbrlType.JsonXbrl;
        document.AccessionNumber = "724500TEM53I0U077B74-20251231-NL";
        document.ReportingForDate = new DateOnly(2025, 12, 31);
        document.ReportingDate = new DateOnly(2026, 3, 18);
        document.Issuer.Cik = null;
        document.Issuer.LegalEntityIdentifier = "724500TEM53I0U077B74";
        await DbContext.SaveChangesAsync();
        await BuildSut().Extract(document, CancellationToken.None);

        // The row a read before the correction stored under the filed currency.
        var diluted = await DbContext
            .Set<FinancialFact>()
            .AsNoTracking()
            .SingleAsync(f =>
                f.EquityIssuerId == document.EquityIssuerId
                && f.FinancialConcept.Tag == "DilutedEarningsLossPerShare"
                && f.PeriodEnd == new DateOnly(2025, 12, 31)
            );
        DbContext.Add(
            new FinancialFact
            {
                FinancialConceptId = diluted.FinancialConceptId,
                DocumentId = diluted.DocumentId,
                EquityIssuerId = diluted.EquityIssuerId,
                Unit = "AED/shares",
                PeriodType = diluted.PeriodType,
                PeriodStart = diluted.PeriodStart,
                PeriodEnd = diluted.PeriodEnd,
                Value = diluted.Value,
                FiscalYear = diluted.FiscalYear,
                FiscalPeriod = diluted.FiscalPeriod,
                Form = diluted.Form,
                FiledDate = diluted.FiledDate,
                AccessionNumber = diluted.AccessionNumber,
                DimensionsKey = diluted.DimensionsKey,
                Source = source,
            }
        );
        await DbContext.SaveChangesAsync();

        await BuildSut().Extract(document, CancellationToken.None);

        var perShare = await DbContext
            .Set<FinancialFact>()
            .Where(f => f.EquityIssuerId == document.EquityIssuerId && f.Unit.EndsWith("/shares"))
            .Select(f => new
            {
                f.FinancialConcept.Tag,
                f.PeriodEnd,
                f.Unit,
                f.Value,
            })
            .ToListAsync();
        perShare.Should().NotContain(f => f.Unit == "AED/shares");
        perShare
            .Where(f => f.Tag == "DilutedEarningsLossPerShare")
            .Should()
            .BeEquivalentTo(
                new[]
                {
                    new
                    {
                        Tag = "DilutedEarningsLossPerShare",
                        PeriodEnd = new DateOnly(2024, 12, 31),
                        Unit = "EUR/shares",
                        Value = 4.52m,
                    },
                    new
                    {
                        Tag = "DilutedEarningsLossPerShare",
                        PeriodEnd = new DateOnly(2025, 12, 31),
                        Unit = "EUR/shares",
                        Value = 5.64m,
                    },
                }
            );
    }

    [Theory]
    [InlineData("EsefAnnualReport", "valid")]
    [InlineData("EsefReport", "valid")]
    [InlineData("EsefAnnualReport", "utf8-bom")]
    [InlineData("EsefReport", "utf8-bom")]
    [InlineData("EsefAnnualReport", "unbound-unit")]
    [InlineData("EsefReport", "unbound-unit")]
    [InlineData("EsefAnnualReport", "spoofed-unit")]
    [InlineData("EsefReport", "spoofed-unit")]
    [InlineData("EsefAnnualReport", "spoofed-instance")]
    [InlineData("EsefReport", "spoofed-instance")]
    [InlineData("EsefAnnualReport", "aliased-scenario")]
    [InlineData("EsefReport", "aliased-scenario")]
    [InlineData("EsefAnnualReport", "rebound-taxonomy")]
    [InlineData("EsefReport", "rebound-taxonomy")]
    public async Task Extract_EsefInline_RequiresFaithfulNamespaceEvidenceBeforePersisting(
        string form,
        string shape
    )
    {
        var envelope = await System.IO.File.ReadAllTextAsync(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "Esef",
                "ennogie-2025-annual-excerpt.xhtml"
            )
        );
        envelope = shape switch
        {
            "utf8-bom" => "\uFEFF" + envelope,
            "unbound-unit" => envelope.Replace("iso4217:DKK", "undeclared:DKK"),
            "spoofed-unit" => envelope.Replace("iso4217:DKK", "ifrs-full:DKK"),
            "spoofed-instance" => envelope.Replace(
                "http://www.xbrl.org/2003/instance",
                "https://example.org/instance"
            ),
            "aliased-scenario" => envelope.Replace(
                "</xbrli:context>",
                "<q:scenario xmlns:q=\"http://www.xbrl.org/2003/instance\"><qualifier xmlns=\"https://example.org/qualifier\">segment</qualifier></q:scenario></xbrli:context>"
            ),
            "rebound-taxonomy" => envelope.Replace(
                "<body>",
                "<body xmlns:ifrs-full=\"https://example.org/ifrs-full\">"
            ),
            _ => envelope,
        };
        var document = await SeedDocument(envelope);
        document.DocumentType = DocumentType.FromValue(form);
        document.ReportingForDate = new DateOnly(2025, 12, 31);
        document.ReportingDate = new DateOnly(2026, 4, 7);
        document.Issuer.Cik = null;
        document.Issuer.LegalEntityIdentifier = "549300JUGBT2EH17X827";
        await DbContext.SaveChangesAsync();

        if (shape is "valid" or "utf8-bom")
        {
            (await BuildSut().Extract(document, CancellationToken.None)).Should().Be(2);
            (await BuildSut().Extract(document, CancellationToken.None)).Should().Be(2);
            var facts = await DbContext
                .Set<FinancialFact>()
                .Where(fact => fact.DocumentId == document.Id)
                .ToListAsync();
            facts
                .Should()
                .HaveCount(2)
                .And.OnlyContain(fact =>
                    fact.Unit == "DKK"
                    && fact.DimensionsKey == ""
                    && fact.Form == document.DocumentType
                );
            facts.Select(fact => fact.Value).Should().BeEquivalentTo([52_789_000m, 18_296_000m]);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                BuildSut().Extract(document, CancellationToken.None)
            );
            (
                await DbContext
                    .Set<FinancialFact>()
                    .CountAsync(fact => fact.DocumentId == document.Id)
            )
                .Should()
                .Be(0);
        }
    }

    [Fact]
    public async Task Extract_TenQCompanyFactsLacks_FillsResolvedConsolidatedFactsAsFilingXbrl()
    {
        var document = await SeedChefQuarter();

        (await BuildSut().Extract(document, CancellationToken.None)).Should().Be(5);
        // Idempotent: a replay keeps one row per natural key.
        (await BuildSut().Extract(document, CancellationToken.None))
            .Should()
            .Be(5);

        var facts = await DbContext
            .Set<FinancialFact>()
            .AsNoTracking()
            .Include(f => f.FinancialConcept)
            .Where(f => f.DocumentId == document.Id)
            .ToListAsync();
        facts.Should().HaveCount(5);
        facts
            .Should()
            .OnlyContain(f =>
                f.Source == FinancialFactSource.FilingXbrl
                && f.DimensionsKey == ""
                && f.Form == DocumentType.TenQ
                && f.FiledDate == new DateOnly(2026, 7, 29)
                && f.AccessionNumber == ChefAccession
                && f.Frame == null
            );
        var quarterEps = facts.Single(f =>
            f.FinancialConcept.Tag == "EarningsPerShareDiluted"
            && f.PeriodStart == new DateOnly(2026, 3, 28)
        );
        quarterEps.Value.Should().Be(0.76m);
        quarterEps.Unit.Should().Be("USD/shares");
        (quarterEps.FiscalYear, quarterEps.FiscalPeriod).Should().Be((2026, SecFiscalPeriod.Q2));
        var revenue = facts.Single(f =>
            f.FinancialConcept.Tag == "RevenueFromContractWithCustomerExcludingAssessedTax"
            && f.PeriodEnd == new DateOnly(2026, 6, 26)
        );
        revenue.Value.Should().Be(1_168_613_000m);
        (revenue.FiscalYear, revenue.FiscalPeriod).Should().Be((2026, SecFiscalPeriod.Q2));
        var comparative = facts.Single(f => f.PeriodEnd == new DateOnly(2025, 6, 27));
        (comparative.FiscalYear, comparative.FiscalPeriod).Should().Be((2025, SecFiscalPeriod.Q2));
        // A span the fiscal calendar cannot place is left to Company Facts, never guessed.
        facts.Should().NotContain(f => f.PeriodStart == new DateOnly(2026, 5, 28));
    }

    [Fact]
    public async Task Extract_TenQCompanyFactsCovers_LeavesConsolidatedFactsToTheApi()
    {
        var document = await SeedChefQuarter();
        await SeedCompanyFactsCoverage(document);

        (await BuildSut().Extract(document, CancellationToken.None)).Should().Be(0);
        (await DbContext.Set<FinancialFact>().CountAsync(f => f.DocumentId == document.Id))
            .Should()
            .Be(0);
    }

    // The cover page of the same 10-Q states 40,796,083 shares as of 24 July 2026.
    [Fact]
    public async Task Extract_TenQCompanyFactsLacks_FillsItsCoverShareCount()
    {
        var document = await SeedChefQuarter(coverCount: true);

        (await BuildSut().Extract(document, CancellationToken.None)).Should().Be(6);
        (await BuildSut().Extract(document, CancellationToken.None)).Should().Be(6);

        var count = await CoverCounts(document).SingleAsync();
        count.Value.Should().Be(40_796_083m);
        count.PeriodEnd.Should().Be(new DateOnly(2026, 7, 24));
        count.Unit.Should().Be("shares");
        count.DimensionsKey.Should().BeEmpty();
        count.Source.Should().Be(FinancialFactSource.FilingXbrl);
        count.FiledDate.Should().Be(new DateOnly(2026, 7, 29));
        count.Form.Should().Be(DocumentType.TenQ);
    }

    // After a fiscal-year change only the report states the calendar its period follows, and its cover counts the shares
    // on a day weeks after that period.
    [Fact]
    public async Task Extract_CoverCountAfterAFiscalYearChange_TakesTheReportsOwnPeriod()
    {
        var document = await SeedChefQuarter(coverCount: true);
        var annual = new Document
        {
            Issuer = document.Issuer,
            Content = document.Content,
            DocumentType = DocumentType.TenK,
            ReportingForDate = new(2025, 6, 27),
            ReportingDate = new(2025, 8, 20),
            AccessionNumber = "0001517175-25-000001",
        };
        DbContext.Add(annual);
        DbContext.Add(
            new FinancialFact
            {
                EquityIssuerId = document.EquityIssuerId,
                FinancialConcept = new() { Taxonomy = FactTaxonomy.UsGaap, Tag = "NetIncomeLoss" },
                Document = annual,
                Unit = "USD",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = new(2024, 6, 29),
                PeriodEnd = new(2025, 6, 27),
                FiscalYear = 2025,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                Value = 100m,
                Form = DocumentType.TenK,
                FiledDate = annual.ReportingDate,
                AccessionNumber = annual.AccessionNumber,
            }
        );
        await DbContext.SaveChangesAsync();

        await BuildSut(true).Extract(document, CancellationToken.None);

        var count = await CoverCounts(document).SingleAsync();
        count.Value.Should().Be(40_796_083m);
        count.PeriodEnd.Should().Be(new DateOnly(2026, 7, 24));
        (count.FiscalYear, count.FiscalPeriod).Should().Be((2026, SecFiscalPeriod.Q2));
    }

    // Company Facts can carry a filing's statements and omit its cover count: that one figure is filled, and the
    // statements stay the API's.
    [Fact]
    public async Task Extract_CompanyFactsCoversTheFilingWithoutItsCoverCount_FillsOnlyThatCount()
    {
        var document = await SeedChefQuarter(coverCount: true);
        await SeedCompanyFactsCoverage(document);

        (await BuildSut().Extract(document, CancellationToken.None)).Should().Be(1);
        (await BuildSut().Extract(document, CancellationToken.None)).Should().Be(1);

        var filled = await DbContext
            .Set<FinancialFact>()
            .Where(f =>
                f.EquityIssuerId == document.EquityIssuerId
                && f.Source == FinancialFactSource.FilingXbrl
            )
            .SingleAsync();
        filled.Value.Should().Be(40_796_083m);
        (await CoverCounts(document).CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Extract_CompanyFactsStatesTheCoverCount_LeavesItsRowAlone()
    {
        var document = await SeedChefQuarter(coverCount: true);
        await SeedCompanyFactsCoverage(document);
        await SeedCompanyFactsCoverCount(document);

        (await BuildSut().Extract(document, CancellationToken.None)).Should().Be(0);

        var count = await CoverCounts(document).SingleAsync();
        count.Source.Should().Be(FinancialFactSource.CompanyFacts);
        count.Value.Should().Be(40_796_083m);
    }

    // A combined filing's cover count belongs to the registrant its context names, never to the co-registrant
    // that stores another copy of the filing.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Extract_CoverCountOfAnotherRegistrant_IsNeverFilled(bool covered)
    {
        var document = await SeedChefQuarter(coverCount: true);
        document.Issuer.Cik = "0000320193";
        await DbContext.SaveChangesAsync();
        if (covered)
            await SeedCompanyFactsCoverage(document);

        (await BuildSut().Extract(document, CancellationToken.None)).Should().Be(0);
        (await CoverCounts(document).CountAsync()).Should().Be(0);
    }

    // Company Facts coverage means a consolidated standard row on this accession: extension and
    // dimensional rows (which predate Source and read CompanyFacts) and the issuer's other
    // accessions never stand in for it.
    [Theory]
    [InlineData("custom")]
    [InlineData("dimensional")]
    [InlineData("other-accession")]
    public async Task Extract_RowsThatAreNotCoverageOfThisAccession_StillFill(string shape)
    {
        var document = await SeedChefQuarter();
        DbContext.Add(
            new FinancialFact
            {
                EquityIssuerId = document.EquityIssuerId,
                FinancialConcept = new FinancialConcept
                {
                    Taxonomy = shape == "custom" ? FactTaxonomy.Custom : FactTaxonomy.UsGaap,
                    Tag = shape == "custom" ? "chef:CustomerCount" : "CompanyFactsCoverageProbe",
                },
                Unit = "USD",
                PeriodType = FactPeriodType.Instant,
                PeriodStart = document.ReportingForDate,
                PeriodEnd = document.ReportingForDate,
                Value = 1m,
                Form = DocumentType.TenQ,
                FiledDate = document.ReportingDate,
                AccessionNumber =
                    shape == "other-accession" ? "0001517175-26-000023" : ChefAccession,
                DimensionsKey = shape == "dimensional" ? new string('a', 64) : "",
                Source = FinancialFactSource.CompanyFacts,
            }
        );
        await DbContext.SaveChangesAsync();

        (await BuildSut().Extract(document, CancellationToken.None)).Should().Be(5);
    }

    [Theory]
    [InlineData("EightK", "0001517175")]
    [InlineData("TenQ", "0000320193")]
    public async Task Extract_EightKOrAnotherIssuersContext_IsNeverFilled(string form, string cik)
    {
        var document = await SeedChefQuarter();
        document.DocumentType = DocumentType.FromValue(form);
        document.Issuer.Cik = cik;
        await DbContext.SaveChangesAsync();

        (await BuildSut().Extract(document, CancellationToken.None)).Should().Be(0);
    }

    [Fact]
    public async Task Extract_TenQFiledUnderSecondaryCik_Fills()
    {
        var document = await SeedChefQuarter();
        document.Issuer.Cik = "0000320193";
        document.Issuer.SecondaryCiks = ["1517175"];
        await DbContext.SaveChangesAsync();

        (await BuildSut().Extract(document, CancellationToken.None)).Should().Be(5);
    }

    private const string ChefAccession = "0001517175-26-000028";

    // The Chefs' Warehouse Q2 FY2026 10-Q that SEC Company Facts never processed: a 52/53-week year
    // ending in late December, the discrete quarter, the half-year, a prior-year comparative, a
    // balance-sheet instant, and a 30-day span the calendar cannot place.
    // A covered quarterly read before precision was stored: its segment row and the total Company Facts wrote
    // under its accession carry none. The precision replay reads it once more and both take the filing's.
    [Fact]
    public async Task PrecisionReplay_CoveredPeriodicReport_GivesStoredRowsThePrecisionAndNothingElse()
    {
        var document = await SeedSyntheticCoveredQuarter();
        var total = await SeedCompanyFactsTotal(document, "Revenues", 80_000_000m);
        await BuildSut().Extract(document, CancellationToken.None);
        var segment = await DbContext
            .Set<FinancialFact>()
            .SingleAsync(f => f.DocumentId == document.Id && f.DimensionsKey != "");
        segment.Decimals.Should().Be(-6);
        total.Decimals.Should().Be(-6);
        segment.Decimals = null;
        total.Decimals = null;
        document.XbrlFactsVersion = XbrlFactExtractionService.PrecisionReplayVersion - 1;
        await DbContext.SaveChangesAsync();

        var scopes = ServiceScopeSubstitute.Create(
            (typeof(EquiblesFinancialDbContext), DbContext),
            (typeof(DocumentRepository), new DocumentRepository(DbContext)),
            (typeof(XbrlFactExtractionService), BuildSut()),
            (
                typeof(BalanceSheetRefusalGate),
                new BalanceSheetRefusalGate(
                    ServiceScopeSubstitute.Create((typeof(EquiblesFinancialDbContext), DbContext)),
                    NullLogger<BalanceSheetRefusalGate>()
                )
            )
        );
        var worker = new XbrlFactsExtractionWorker(
            NullLogger<XbrlFactsExtractionWorker>(),
            scopes,
            new ErrorReporter(scopes, NullLogger<ErrorReporter>()),
            Options.Create(new XbrlFactsExtractionOptions { BatchSize = 10 })
        );
        await (Task)
            typeof(XbrlFactsExtractionWorker)
                .GetMethod("DoWork", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(worker, [CancellationToken.None])!;

        await DbContext.Entry(segment).ReloadAsync();
        await DbContext.Entry(total).ReloadAsync();
        segment.Decimals.Should().Be(-6);
        segment.Value.Should().Be(30_000_000m);
        total.Decimals.Should().Be(-6);
        total.Value.Should().Be(80_000_000m);
        total.FiscalYear.Should().Be(2000);
        total.FiledDate.Should().Be(new DateOnly(2000, 1, 1));
        total.DocumentId.Should().BeNull();
        total.Source.Should().Be(FinancialFactSource.CompanyFacts);
        // The coverage probe, the total and the segment row: nothing duplicated or added.
        (
            await DbContext
                .Set<FinancialFact>()
                .CountAsync(f => f.EquityIssuerId == document.EquityIssuerId)
        )
            .Should()
            .Be(3);
        (await DbContext.Set<Error>().CountAsync()).Should().Be(0);
        await DbContext.Entry(document).ReloadAsync();
        document.XbrlFactsVersion.Should().Be(XbrlFactExtractionService.CurrentVersion);
        (
            await XbrlFactsExtractionWorker
                .SelectDueDocuments(
                    DbContext
                        .Set<Document>()
                        .Where(d => d.XbrlStatus == XbrlCaptureStatus.Captured),
                    DbContext.Set<FinancialFactsSyncStatus>(),
                    DbContext.Set<IssuerSecurityRegistration>(),
                    DbContext.Set<FinancialFact>()
                )
                .CountAsync()
        )
            .Should()
            .Be(0);
    }

    // On a covered filing only a stored total of the same value takes the precision, a point-in-time one
    // included: another value is left as it is, and a total with no stored row is never inserted. Stored totals
    // are found through their document link, or through the accession when the importer stored none.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Extract_CoveredPeriodicReport_GivesPrecisionOnlyToStoredTotalsOfTheSameValue(
        bool linkedToDocument
    )
    {
        var document = await SeedSyntheticCoveredQuarter();
        var same = await SeedCompanyFactsTotal(
            document,
            "Revenues",
            80_000_000m,
            linkedToDocument: linkedToDocument
        );
        var other = await SeedCompanyFactsTotal(
            document,
            "NetIncomeLoss",
            1m,
            linkedToDocument: linkedToDocument
        );
        var instant = await SeedCompanyFactsTotal(
            document,
            "Liabilities",
            200_000_000m,
            instant: true,
            linkedToDocument: linkedToDocument
        );

        await BuildSut().Extract(document, CancellationToken.None);

        await DbContext.Entry(same).ReloadAsync();
        await DbContext.Entry(other).ReloadAsync();
        same.Decimals.Should().Be(-6);
        same.Value.Should().Be(80_000_000m);
        await DbContext.Entry(instant).ReloadAsync();
        instant.Decimals.Should().Be(-6);
        instant.Value.Should().Be(200_000_000m);
        instant.DocumentId.Should().Be(linkedToDocument ? document.Id : null);
        other.Decimals.Should().BeNull();
        other.Value.Should().Be(1m);
        other.FiscalYear.Should().Be(2000);
        (
            await DbContext
                .Set<FinancialFact>()
                .CountAsync(f =>
                    f.EquityIssuerId == document.EquityIssuerId
                    && f.FinancialConcept.Tag == "Assets"
                )
        )
            .Should()
            .Be(0);
        (
            await DbContext
                .Set<FinancialFact>()
                .CountAsync(f =>
                    f.EquityIssuerId == document.EquityIssuerId && f.DimensionsKey == ""
                )
        )
            .Should()
            .Be(4);
    }

    // A synthetic covered 10-Q: a consolidated total and one segment of it for the quarter, net income for the
    // quarter and total assets and liabilities at its end, all reported to the million.
    private async Task<Document> SeedSyntheticCoveredQuarter()
    {
        const string cik = "0000999001";
        var context = (string id, string segment, string period) =>
            $"<xbrli:context id=\"{id}\"><xbrli:entity><xbrli:identifier scheme=\"http://www.sec.gov/CIK\">{cik}</xbrli:identifier>{segment}</xbrli:entity><xbrli:period>{period}</xbrli:period></xbrli:context>";
        var fact = (string tag, string contextRef, string value) =>
            $"<ix:nonFraction name=\"us-gaap:{tag}\" contextRef=\"{contextRef}\" unitRef=\"usd\" decimals=\"-6\" scale=\"6\">{value}</ix:nonFraction>";
        var quarter =
            "<xbrli:startDate>2025-01-01</xbrli:startDate><xbrli:endDate>2025-03-31</xbrli:endDate>";
        var envelope =
            "<html xmlns=\"http://www.w3.org/1999/xhtml\" "
            + "xmlns:ix=\"http://www.xbrl.org/2013/inlineXBRL\" "
            + "xmlns:xbrli=\"http://www.xbrl.org/2003/instance\" "
            + "xmlns:xbrldi=\"http://xbrl.org/2006/xbrldi\" "
            + "xmlns:srt=\"http://fasb.org/srt/2024\" "
            + "xmlns:ex=\"http://www.example.com/20250331\" "
            + "xmlns:us-gaap=\"http://fasb.org/us-gaap/2024\">"
            + "<body><div style=\"display:none\"><ix:header><ix:resources>"
            + context("Q1", "", quarter)
            + context(
                "Widgets",
                "<xbrli:segment><xbrldi:explicitMember dimension=\"srt:ProductOrServiceAxis\">ex:WidgetsMember</xbrldi:explicitMember></xbrli:segment>",
                quarter
            )
            + context("End", "", "<xbrli:instant>2025-03-31</xbrli:instant>")
            + "<xbrli:unit id=\"usd\"><xbrli:measure>iso4217:USD</xbrli:measure></xbrli:unit>"
            + "</ix:resources></ix:header></div>"
            + fact("Revenues", "Q1", "80")
            + fact("Revenues", "Widgets", "30")
            + fact("NetIncomeLoss", "Q1", "12")
            + fact("Assets", "End", "500")
            + fact("Liabilities", "End", "200")
            + "</body></html>";
        var document = await SeedDocument(envelope);
        document.Issuer.Name = "Example Widgets Corp";
        document.Issuer.Cik = cik;
        document.AccessionNumber = "0000999001-25-000007";
        await DbContext.SaveChangesAsync();
        await SeedCompanyFactsCoverage(document);
        return document;
    }

    // A consolidated total for the quarter, or at its end, that Company Facts wrote under the document's
    // accession: no precision, and labels, filed date and provenance of its own. An instant is stored with its
    // start equal to its end.
    private async Task<FinancialFact> SeedCompanyFactsTotal(
        Document document,
        string tag,
        decimal value,
        bool instant = false,
        bool linkedToDocument = false
    )
    {
        var fact = new FinancialFact
        {
            EquityIssuerId = document.EquityIssuerId,
            FinancialConcept = new FinancialConcept { Taxonomy = FactTaxonomy.UsGaap, Tag = tag },
            DocumentId = linkedToDocument ? document.Id : null,
            Unit = "USD",
            PeriodType = instant ? FactPeriodType.Instant : FactPeriodType.Duration,
            PeriodStart = instant ? new DateOnly(2025, 3, 31) : new DateOnly(2025, 1, 1),
            PeriodEnd = new DateOnly(2025, 3, 31),
            Value = value,
            FiscalYear = 2000,
            FiscalPeriod = SecFiscalPeriod.Q1,
            Form = document.DocumentType,
            FiledDate = new DateOnly(2000, 1, 1),
            AccessionNumber = document.AccessionNumber,
            DimensionsKey = "",
            Source = FinancialFactSource.CompanyFacts,
        };
        DbContext.Add(fact);
        await DbContext.SaveChangesAsync();
        return fact;
    }

    private async Task<Document> SeedChefQuarter(bool coverCount = false)
    {
        var context = (string id, string period) =>
            $"<xbrli:context id=\"{id}\"><xbrli:entity><xbrli:identifier scheme=\"http://www.sec.gov/CIK\">0001517175</xbrli:identifier></xbrli:entity><xbrli:period>{period}</xbrli:period></xbrli:context>";
        var duration = (string start, string end) =>
            $"<xbrli:startDate>{start}</xbrli:startDate><xbrli:endDate>{end}</xbrli:endDate>";
        var fact = (string tag, string contextRef, string unit, string value, string scale) =>
            $"<ix:nonFraction name=\"us-gaap:{tag}\" contextRef=\"{contextRef}\" unitRef=\"{unit}\" decimals=\"-3\" scale=\"{scale}\">{value}</ix:nonFraction>";
        var envelope =
            "<html xmlns=\"http://www.w3.org/1999/xhtml\" "
            + "xmlns:ix=\"http://www.xbrl.org/2013/inlineXBRL\" "
            + "xmlns:xbrli=\"http://www.xbrl.org/2003/instance\" "
            + "xmlns:iso4217=\"http://www.xbrl.org/2003/iso4217\" "
            + "xmlns:dei=\"http://xbrl.sec.gov/dei/2025\" "
            + "xmlns:us-gaap=\"http://fasb.org/us-gaap/2025\">"
            + "<body><div style=\"display:none\"><ix:header><ix:resources>"
            + context("Cover", "<xbrli:instant>2026-07-24</xbrli:instant>")
            + "<xbrli:unit id=\"shares\"><xbrli:measure>xbrli:shares</xbrli:measure></xbrli:unit>"
            + context("Q2", duration("2026-03-28", "2026-06-26"))
            + context("H1", duration("2025-12-27", "2026-06-26"))
            + context("PriorQ2", duration("2025-03-29", "2025-06-27"))
            + context("Odd", duration("2026-05-28", "2026-06-26"))
            + context("End", "<xbrli:instant>2026-06-26</xbrli:instant>")
            + "<xbrli:unit id=\"usd\"><xbrli:measure>iso4217:USD</xbrli:measure></xbrli:unit>"
            + "<xbrli:unit id=\"usdPerShare\"><xbrli:divide><xbrli:unitNumerator><xbrli:measure>iso4217:USD</xbrli:measure></xbrli:unitNumerator>"
            + "<xbrli:unitDenominator><xbrli:measure>xbrli:shares</xbrli:measure></xbrli:unitDenominator></xbrli:divide></xbrli:unit>"
            + "</ix:resources></ix:header></div>"
            + (
                coverCount
                    ? "<ix:nonFraction name=\"dei:EntityCommonStockSharesOutstanding\" contextRef=\"Cover\" "
                        + "unitRef=\"shares\" decimals=\"INF\" scale=\"0\">40,796,083</ix:nonFraction>"
                        + "<ix:nonNumeric name=\"dei:CurrentFiscalYearEndDate\" contextRef=\"H1\">--12-25</ix:nonNumeric>"
                    : ""
            )
            + fact(
                "RevenueFromContractWithCustomerExcludingAssessedTax",
                "Q2",
                "usd",
                "1,168,613",
                "3"
            )
            + fact(
                "RevenueFromContractWithCustomerExcludingAssessedTax",
                "PriorQ2",
                "usd",
                "1,034,906",
                "3"
            )
            + fact("RevenueFromContractWithCustomerExcludingAssessedTax", "Odd", "usd", "123", "3")
            + fact("EarningsPerShareDiluted", "Q2", "usdPerShare", "0.76", "0")
            + fact("EarningsPerShareDiluted", "H1", "usdPerShare", "1.16", "0")
            + fact("Assets", "End", "usd", "2,500,000", "3")
            + "</body></html>";
        var document = await SeedDocument(envelope);
        document.Issuer.Name = "Chefs' Warehouse";
        document.Issuer.Cik = "0001517175";
        document.Issuer.FiscalYearEndMonth = 12;
        document.Issuer.FiscalYearEndDay = 26;
        document.AccessionNumber = ChefAccession;
        document.ReportingDate = new DateOnly(2026, 7, 29);
        document.ReportingForDate = new DateOnly(2026, 6, 26);
        await DbContext.SaveChangesAsync();
        return document;
    }

    private IQueryable<FinancialFact> CoverCounts(Document document) =>
        DbContext
            .Set<FinancialFact>()
            .AsNoTracking()
            .Where(f =>
                f.EquityIssuerId == document.EquityIssuerId
                && f.FinancialConcept.Taxonomy == FactTaxonomy.Dei
            );

    private async Task SeedCompanyFactsCoverCount(Document document)
    {
        var concept = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        DbContext.Add(
            new FinancialFact
            {
                EquityIssuerId = document.EquityIssuerId,
                FinancialConcept = concept,
                Unit = "shares",
                PeriodType = FactPeriodType.Instant,
                PeriodStart = new DateOnly(2026, 7, 24),
                PeriodEnd = new DateOnly(2026, 7, 24),
                Value = 40_796_083m,
                Form = document.DocumentType,
                FiledDate = document.ReportingDate,
                AccessionNumber = document.AccessionNumber,
                Source = FinancialFactSource.CompanyFacts,
            }
        );
        await DbContext.SaveChangesAsync();
    }

    // A consolidated standard fact Company Facts wrote under the document's accession: the API
    // processed this filing, so it stays authoritative for the consolidated context.
    private async Task SeedCompanyFactsCoverage(Document document)
    {
        DbContext.Add(
            new FinancialFact
            {
                EquityIssuerId = document.EquityIssuerId,
                FinancialConcept = new FinancialConcept
                {
                    Taxonomy = FactTaxonomy.UsGaap,
                    Tag = "CompanyFactsCoverageProbe",
                },
                Unit = "USD",
                PeriodType = FactPeriodType.Instant,
                PeriodStart = document.ReportingForDate,
                PeriodEnd = document.ReportingForDate,
                Value = 1m,
                Form = document.DocumentType,
                FiledDate = document.ReportingDate,
                AccessionNumber = document.AccessionNumber,
                Source = FinancialFactSource.CompanyFacts,
            }
        );
        await DbContext.SaveChangesAsync();
    }

    private async Task<Document> SeedDocument(string envelope)
    {
        var stock = new EquityIssuer
        {
            Name = "Apple Inc.",
            Cik = "0000320193",
            FiscalYearEndMonth = 12,
            FiscalYearEndDay = 31,
        };

        var compressed = GzipCompressor.Compress(System.Text.Encoding.UTF8.GetBytes(envelope));
        var xbrlFile = new File
        {
            Name = "xbrl-envelope",
            Extension = "gz",
            ContentType = "application/gzip",
            Size = compressed.Length,
            FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = compressed },
        };
        var contentFile = new File
        {
            Name = "primary-doc",
            Extension = "txt",
            ContentType = "text/plain",
            Size = 1,
            FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = [0x20] },
        };

        var document = new Document
        {
            Issuer = stock,
            Content = contentFile,
            DocumentType = DocumentType.TenQ,
            ReportingDate = new DateOnly(2025, 5, 1),
            ReportingForDate = new DateOnly(2025, 3, 31),
            AccessionNumber = Accession,
            XbrlStatus = XbrlCaptureStatus.Captured,
            XbrlType = XbrlType.InlineIxbrl,
            XbrlContent = xbrlFile,
            XbrlUncompressedSize = envelope.Length,
        };

        DbContext.Add(document);
        await DbContext.SaveChangesAsync(CancellationToken.None);
        return document;
    }

    // One dimensional fact (iPhone product cut) and one consolidated fact on
    // the same concept/period — only the former may be persisted.
    private static string InlineEnvelope() =>
        "<html xmlns=\"http://www.w3.org/1999/xhtml\" "
        + "xmlns:ix=\"http://www.xbrl.org/2013/inlineXBRL\" "
        + "xmlns:xbrli=\"http://www.xbrl.org/2003/instance\" "
        + "xmlns:xbrldi=\"http://xbrl.org/2006/xbrldi\" "
        + "xmlns:srt=\"http://fasb.org/srt/2024\" "
        + "xmlns:aapl=\"http://www.apple.com/20250329\" "
        + "xmlns:us-gaap=\"http://fasb.org/us-gaap/2024\">"
        + "<body><div style=\"display:none\"><ix:header><ix:resources>"
        + "<xbrli:context id=\"Consolidated\">"
        + "<xbrli:entity><xbrli:identifier scheme=\"cik\">0000320193</xbrli:identifier></xbrli:entity>"
        + "<xbrli:period><xbrli:startDate>2025-01-01</xbrli:startDate><xbrli:endDate>2025-03-31</xbrli:endDate></xbrli:period>"
        + "</xbrli:context>"
        + "<xbrli:context id=\"IPhone\">"
        + "<xbrli:entity><xbrli:identifier scheme=\"cik\">0000320193</xbrli:identifier>"
        + "<xbrli:segment><xbrldi:explicitMember dimension=\"srt:ProductOrServiceAxis\">aapl:IPhoneMember</xbrldi:explicitMember></xbrli:segment>"
        + "</xbrli:entity>"
        + "<xbrli:period><xbrli:startDate>2025-01-01</xbrli:startDate><xbrli:endDate>2025-03-31</xbrli:endDate></xbrli:period>"
        + "</xbrli:context>"
        + "<xbrli:unit id=\"usd\"><xbrli:measure>iso4217:USD</xbrli:measure></xbrli:unit>"
        + "</ix:resources></ix:header></div>"
        + "<ix:nonFraction name=\"us-gaap:RevenueFromContractWithCustomerExcludingAssessedTax\" "
        + "contextRef=\"Consolidated\" unitRef=\"usd\" decimals=\"-6\" scale=\"6\">95,359</ix:nonFraction>"
        + "<ix:nonFraction name=\"us-gaap:RevenueFromContractWithCustomerExcludingAssessedTax\" "
        + "contextRef=\"IPhone\" unitRef=\"usd\" decimals=\"-6\" scale=\"6\">46,222</ix:nonFraction>"
        + "</body></html>";
}
