using System.Data.Common;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService;
using Equibles.Sec.FinancialFacts.HostedService.Configuration;
using Equibles.Sec.FinancialFacts.HostedService.Models;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// The verdicts on European reports' money tags: one row per stored inline report, judged apart from the extraction of
/// its figures.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public partial class PrintedMoneyScaleCheckServiceTests : ParadeDbMcpTestBase
{
    private const string Lei = "549300JUGBT2EH17X827";

    private readonly EquityIssuer _issuer = new()
    {
        Name = "Example Industries",
        LegalEntityIdentifier = Lei,
        FiscalYearEndMonth = 12,
        FiscalYearEndDay = 31,
    };

    public PrintedMoneyScaleCheckServiceTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Theory]
    [InlineData("DKK million", null, 3, PrintedMoneyScaleVerdict.Contradicted, null, 3)]
    [InlineData("DKK million", null, null, PrintedMoneyScaleVerdict.Contradicted, null, 6)]
    [InlineData("DKK billion", null, null, PrintedMoneyScaleVerdict.Contradicted, null, 9)]
    [InlineData("Amounts in DKK", null, 3, PrintedMoneyScaleVerdict.Contradicted, null, -3)]
    [InlineData("Amounts in DKK", null, 6, PrintedMoneyScaleVerdict.Contradicted, null, -6)]
    [InlineData("Amounts in DKK", null, 9, PrintedMoneyScaleVerdict.Contradicted, null, -9)]
    [InlineData("DKK’000", null, 3, PrintedMoneyScaleVerdict.Agrees, null, 0)]
    [InlineData("DKK million", "DKK’000", 3, PrintedMoneyScaleVerdict.Mixed, null, 0)]
    [InlineData(
        "Income statement",
        null,
        3,
        PrintedMoneyScaleVerdict.Silent,
        PrintedMoneyScaleReason.FewBound,
        0
    )]
    public async Task CheckBatch_Report_IsJudgedOnce(
        string heading,
        string second,
        int? scale,
        PrintedMoneyScaleVerdict verdict,
        PrintedMoneyScaleReason? reason,
        int factor
    )
    {
        var report = await Seed(2025, Report(heading, second, scale));

        (await Run()).Judged.Should().Be(1);
        (await Run()).Checked.Should().Be(0);

        var check = await Checks().SingleAsync();
        check.DocumentId.Should().Be(report.Id);
        check.XbrlContentId.Should().Be(report.XbrlContentId.Value);
        check.RuleVersion.Should().Be(PrintedMoneyScale.Version);
        check.Verdict.Should().Be(verdict);
        check.Reason.Should().Be(reason);
        check.Factor.Should().Be(factor);
        check.Figures.Should().Be(24);
        check.Attempts.Should().Be(0);
        AssertPerShare(check, null);
        (check.Examples != null).Should().Be(check.Contradicting > 0);
    }

    [Fact]
    public async Task CheckBatch_ContradictedReport_KeepsWhatThePagePrintsAndWhatItCounted()
    {
        await Seed(2025, Report("DKK million"));

        await Run();

        var check = await Checks().SingleAsync();
        check.Bound.Should().Be(24);
        check.Agreeing.Should().Be(0);
        check.Contradicting.Should().Be(24);
        check.ContradictingStatements.Should().Be(2);
        check.ContradictingInstants.Should().Be(0);
        check.ContradictingPeriods.Should().Be(24);
        using var examples = JsonDocument.Parse(check.Examples);
        examples.RootElement.GetArrayLength().Should().Be(2);
        var first = examples.RootElement[0];
        first.GetProperty("tag").GetString().Should().Be("Revenue");
        first.GetProperty("printed").GetString().Should().Be("4.529");
        first.GetProperty("printedUnit").GetString().Should().Be("DKK million");
        first.GetProperty("filedScale").GetInt32().Should().Be(3);
        first.GetProperty("value").GetDecimal().Should().Be(4_529_000m);
    }

    [Theory]
    [InlineData(95, 5, PrintedMoneyScaleVerdict.Agrees, null)]
    [InlineData(12, 12, PrintedMoneyScaleVerdict.Mixed, null)]
    [InlineData(0, 24, PrintedMoneyScaleVerdict.Silent, PrintedMoneyScaleReason.OneStatement)]
    [InlineData(0, 2, PrintedMoneyScaleVerdict.Silent, PrintedMoneyScaleReason.FewFigures)]
    public async Task CheckBatch_Disagreement_KeepsEvidenceEvenWithoutAReportFactor(
        int right,
        int wrong,
        PrintedMoneyScaleVerdict verdict,
        PrintedMoneyScaleReason? reason
    )
    {
        var report = new EsefPerShareReport();
        if (right > 0)
            Lines(report, right, 6);
        Lines(report, wrong, 3);
        await Seed(2025, report.Build(Lei, "DKK"));

        await Run();

        var check = await Checks().SingleAsync();
        check.Verdict.Should().Be(verdict);
        check.Reason.Should().Be(reason);
        check.Factor.Should().Be(0);
        check.Agreeing.Should().Be(right);
        check.Contradicting.Should().Be(wrong);
        using var examples = JsonDocument.Parse(check.Examples);
        var evidence = examples.RootElement[0].GetProperty("evidence");
        var totals = evidence.GetProperty("totals");
        totals.GetProperty("agreeing").GetProperty("periods").GetInt32().Should().Be(right);
        var factor = totals.GetProperty("factors").GetProperty("3");
        factor.GetProperty("periods").GetInt32().Should().Be(wrong);
        factor.GetProperty("firstFigure").GetInt32().Should().Be(right + 1);
        factor.GetProperty("lastFigure").GetInt32().Should().Be(right + wrong);
        var occurrences = evidence.GetProperty("occurrences");
        occurrences.GetArrayLength().Should().Be(right == 0 ? 1 : 2);
        evidence.GetProperty("truncated").GetBoolean().Should().BeFalse();
        if (right > 0)
        {
            var agreeing = occurrences[0].GetProperty("totals").GetProperty("agreeing");
            agreeing.GetProperty("periods").GetInt32().Should().Be(right);
            occurrences[0].GetProperty("example").ValueKind.Should().Be(JsonValueKind.Null);
        }
        var conflict = occurrences[occurrences.GetArrayLength() - 1];
        conflict.GetProperty("position").GetInt32().Should().Be(occurrences.GetArrayLength());
        conflict.GetProperty("scale").GetInt32().Should().Be(6);
        conflict.GetProperty("printedUnit").GetString().Should().Be("DKK million");
        conflict.GetProperty("example").GetProperty("filedScale").GetInt32().Should().Be(3);
    }

    [Fact]
    public async Task CheckBatch_RepeatedHeading_KeepsThreeExamplesAndTheLateMinority()
    {
        var report = new EsefPerShareReport();
        for (var index = 0; index < 40; index++)
            Lines(report, 2, 3);
        Lines(report, 1, 0);
        await Seed(2025, report.Build(Lei, "DKK"));

        await Run();

        var check = await Checks().SingleAsync();
        check.Verdict.Should().Be(PrintedMoneyScaleVerdict.Contradicted);
        check.Factor.Should().Be(3);
        check.ContradictingStatements.Should().Be(40);
        using var examples = JsonDocument.Parse(check.Examples);
        examples.RootElement.GetArrayLength().Should().Be(3);
        foreach (var example in examples.RootElement.EnumerateArray())
            example.GetProperty("filedScale").GetInt32().Should().Be(3);
        var evidence = examples.RootElement[0].GetProperty("evidence");
        evidence.GetProperty("occurrenceCount").GetInt32().Should().Be(41);
        evidence.GetProperty("conflictingOccurrenceCount").GetInt32().Should().Be(41);
        evidence.GetProperty("truncated").GetBoolean().Should().BeTrue();
        var occurrences = evidence.GetProperty("occurrences");
        occurrences.GetArrayLength().Should().Be(12);
        occurrences[10].GetProperty("position").GetInt32().Should().Be(11);
        occurrences[11].GetProperty("position").GetInt32().Should().Be(41);
        occurrences[11].GetProperty("example").GetProperty("filedScale").GetInt32().Should().Be(0);
        var factors = evidence.GetProperty("totals").GetProperty("factors");
        factors.GetProperty("3").GetProperty("periods").GetInt32().Should().Be(80);
        factors.GetProperty("6").GetProperty("periods").GetInt32().Should().Be(1);
    }

    private static void Lines(EsefPerShareReport report, int count, int scale)
    {
        report.Text("DKK million");
        for (var index = 0; index < count; index++)
            report.Text("Line").Money("Revenue", 2025, "4.529", scale);
    }

    [Fact]
    public async Task CheckBatch_NewerRuleOrContent_JudgesTheReportAgain()
    {
        var older = await Seed(2024, Report("DKK million"));
        var replaced = await Seed(2025, Report("DKK million"));
        await Run();
        await DbContext
            .Set<PrintedMoneyScaleCheck>()
            .Where(check => check.DocumentId == older.Id)
            .ExecuteUpdateAsync(setters =>
                setters
                    .SetProperty(check => check.RuleVersion, PrintedMoneyScale.Version - 1)
                    .SetProperty(check => check.Verdict, PrintedMoneyScaleVerdict.Agrees)
            );
        await PopulatePerShare();
        var content = StoredFile("xbrl", Compress(Report("DKK’000")));
        DbContext.Add(content);
        await DbContext.SaveChangesAsync();
        await DbContext
            .Set<Document>()
            .Where(document => document.Id == replaced.Id)
            .ExecuteUpdateAsync(setters =>
                setters.SetProperty(document => document.XbrlContentId, content.Id)
            );

        (await Run()).Judged.Should().Be(2);
        (await Run()).Checked.Should().Be(0);

        var checks = await Checks().ToDictionaryAsync(check => check.DocumentId);
        checks.Should().HaveCount(2);
        checks[older.Id].RuleVersion.Should().Be(PrintedMoneyScale.Version);
        checks[older.Id].Verdict.Should().Be(PrintedMoneyScaleVerdict.Contradicted);
        checks[replaced.Id].XbrlContentId.Should().Be(content.Id);
        checks[replaced.Id].Verdict.Should().Be(PrintedMoneyScaleVerdict.Agrees);
        checks[replaced.Id].Examples.Should().BeNull();
        AssertPerShare(checks[older.Id], older.XbrlContentId);
        AssertPerShare(checks[replaced.Id], null);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task CheckBatch_PreviousFailure_NewContentOrRuleGetsAFreshTurn(
        bool replace,
        bool tooLarge
    )
    {
        var changed = await Seed(2025, Report("DKK million"));
        var retry = await Seed(2026, Report("DKK million"));
        var files = Files(changed.XbrlContentId, retry.XbrlContentId);
        (await Run(files)).NotJudged.Should().Be(2);
        await PopulatePerShare();
        var replacement = StoredFile("xbrl", Compress(Report("DKK’000")));
        if (replace)
        {
            DbContext.Add(replacement);
            await DbContext.SaveChangesAsync();
            await DbContext
                .Set<Document>()
                .Where(row => row.Id == changed.Id)
                .ExecuteUpdateAsync(setters =>
                    setters
                        .SetProperty(row => row.XbrlContentId, replacement.Id)
                        .SetProperty(
                            row => row.XbrlUncompressedSize,
                            tooLarge
                                ? XbrlFactExtractionService.MaxParseableEnvelopeBytes + 1
                                : 1000
                        )
                );
        }
        else
            await DbContext
                .Set<PrintedMoneyScaleCheck>()
                .Where(row => row.DocumentId == changed.Id)
                .ExecuteUpdateAsync(setters =>
                    setters.SetProperty(row => row.RuleVersion, PrintedMoneyScale.Version - 1)
                );
        var contentId = replace ? replacement.Id : changed.XbrlContentId.Value;
        files = Files(contentId, retry.XbrlContentId);
        PrintedMoneyScaleCheck during = null;
        files
            .When(manager => manager.OpenRead(Arg.Any<File>()))
            .Do(_ =>
            {
                using var other = Fixture.CreateDbContext();
                during = other
                    .Set<PrintedMoneyScaleCheck>()
                    .Single(row => row.DocumentId == changed.Id);
            });

        // A newer failed report and a fresh older one would both precede a stale attempt treated as a retry.
        var fresh = await Seed(2024, Report("DKK million"));
        (await Run(files, batchSize: 1)).NotJudged.Should().Be(1);
        var recorded = await Checks().SingleAsync(row => row.DocumentId == changed.Id);
        recorded.XbrlContentId.Should().Be(contentId);
        recorded.RuleVersion.Should().Be(PrintedMoneyScale.Version);
        recorded.Attempts.Should().Be(tooLarge ? 0 : 1);
        recorded
            .Reason.Should()
            .Be(tooLarge ? PrintedMoneyScaleReason.TooLarge : PrintedMoneyScaleReason.Unreadable);
        AssertPerShare(recorded, replace ? null : contentId);
        if (!tooLarge)
        {
            during.XbrlContentId.Should().Be(contentId);
            AssertPerShare(during, replace ? null : contentId);
        }

        (await Run(files, batchSize: 1)).Judged.Should().Be(1);
        (await Checks().AnyAsync(row => row.DocumentId == fresh.Id)).Should().BeTrue();
        (await Run(files, batchSize: 1)).NotJudged.Should().Be(1);
        var retried = await Checks().SingleAsync(row => row.DocumentId == retry.Id);
        retried.Attempts.Should().Be(2);
        AssertPerShare(retried, retry.XbrlContentId);
    }

    private Task PopulatePerShare() =>
        DbContext
            .Set<PrintedMoneyScaleCheck>()
            .ExecuteUpdateAsync(setters =>
                setters
                    .SetProperty(check => check.PerShare, "{}")
                    .SetProperty(check => check.PerShareVersion, 7)
                    .SetProperty(check => check.PerShareContentId, check => check.XbrlContentId)
                    .SetProperty(check => check.PerShareAttempts, 2)
            );

    private static void AssertPerShare(PrintedMoneyScaleCheck check, Guid? contentId)
    {
        check.PerShareContentId.Should().Be(contentId);
        check.PerShare.Should().Be(contentId.HasValue ? "{}" : null);
        check.PerShareVersion.Should().Be(contentId.HasValue ? 7 : null);
        check.PerShareAttempts.Should().Be(contentId.HasValue ? 2 : 0);
    }

    [Fact]
    public async Task CheckBatch_TakesOnlyCapturedEuropeanInlineReports()
    {
        await Seed(2021, Report("DKK million"), row => row.XbrlType = XbrlType.JsonXbrl);
        await Seed(2022, Report("DKK million"), row => row.DocumentType = DocumentType.TwentyF);
        await Seed(2023, Report("DKK million"), row => row.XbrlContent = null);
        await Seed(
            2024,
            Report("DKK million"),
            row => row.XbrlStatus = XbrlCaptureStatus.NotPresent
        );

        (await Run()).Checked.Should().Be(0);
    }

    [Fact]
    public async Task CheckBatch_ReportsWhoseTotalsConflict_GoBeforeNewerOnes()
    {
        var wrong = await Seed(2021, Report("DKK million"));
        var right = await Seed(2022, Report("DKK million", scale: 6));
        var newest = await Seed(2025, Report("DKK million"));
        var newer = await Seed(2024, Report("DKK million"));
        var assets = new FinancialConcept { Taxonomy = FactTaxonomy.IfrsFull, Tag = "Assets" };
        DbContext.Add(assets);
        DbContext.AddRange(
            Total(assets, wrong, 2021, 4_529_000m),
            Total(assets, right, 2021, 4_529_400_000m),
            Total(assets, right, 2022, 4_800_000_000m),
            Total(assets, newest, 2025, 5_100_000_000m),
            Total(assets, newer, 2022, 4_810_000_000m)
        );
        await DbContext.SaveChangesAsync();

        var first = await Service(DbContext).ConflictingReports();
        first.Should().BeEquivalentTo([wrong.Id, right.Id]);

        var order = new List<Guid>();
        for (var batch = 0; batch < 4; batch++)
        {
            await Run(batchSize: 1, first: first);
            order.AddRange(
                await Checks()
                    .Select(check => check.DocumentId)
                    .Where(id => !order.Contains(id))
                    .ToListAsync()
            );
        }
        order.Should().Equal(right.Id, wrong.Id, newest.Id, newer.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CheckBatch_ReportOverTheParserCeiling_IsRecordedForGood(bool sizeIsRecorded)
    {
        var text = sizeIsRecorded
            ? Report("DKK million")
            : new string(' ', (int)XbrlFactExtractionService.MaxParseableEnvelopeBytes + 1);
        await Seed(
            2025,
            text,
            row =>
                row.XbrlUncompressedSize = sizeIsRecorded
                    ? XbrlFactExtractionService.MaxParseableEnvelopeBytes + 1
                    : null
        );

        (await Run()).NotJudged.Should().Be(1);
        (await Run()).Checked.Should().Be(0);

        await ShouldBeNotJudged(PrintedMoneyScaleReason.TooLarge);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CheckBatch_ReportPastItsTime_IsRecordedForGood(bool isOnePattern)
    {
        await Seed(2025, Report("DKK million"));
        var files = Files();
        if (isOnePattern)
            files
                .OpenRead(Arg.Any<File>())
                .Returns<Stream>(_ => throw new RegexMatchTimeoutException());

        (await Run(files, seconds: isOnePattern ? 60 : 0)).NotJudged.Should().Be(1);
        (await Run()).Checked.Should().Be(0);

        await ShouldBeNotJudged(PrintedMoneyScaleReason.TimedOut);
    }

    [Fact]
    public async Task CheckBatch_UnreadableReport_GoesBehindTheOthersAndStopsAtTheCeiling()
    {
        var unreadable = await Seed(2025, Report("DKK million"));
        await Seed(2024, Report("DKK million"));
        var files = Files(unreadable.XbrlContentId);

        // One report a batch: the newest fails first, and must not hold the next batch.
        (await Run(files, batchSize: 1))
            .NotJudged.Should()
            .Be(1);
        (await Run(files, batchSize: 1)).Judged.Should().Be(1);
        for (var attempt = 2; attempt <= PrintedMoneyScaleCheck.MaxAttempts; attempt++)
            (await Run(files, batchSize: 1)).NotJudged.Should().Be(1);
        (await Run(files, batchSize: 1)).Checked.Should().Be(0);

        var check = await Checks().SingleAsync(row => row.DocumentId == unreadable.Id);
        check.Verdict.Should().Be(PrintedMoneyScaleVerdict.NotJudged);
        check.Reason.Should().Be(PrintedMoneyScaleReason.Unreadable);
        check.Attempts.Should().Be(PrintedMoneyScaleCheck.MaxAttempts);
    }

    // A report that ends the process leaves this behind, and is not the first of the next batch.
    [Fact]
    public async Task CheckBatch_TryIsRecordedBeforeTheReportIsRead()
    {
        await Seed(2025, Report("DKK million"));
        PrintedMoneyScaleCheck during = null;
        var files = Files();
        files
            .When(manager => manager.OpenRead(Arg.Any<File>()))
            .Do(_ =>
            {
                using var other = Fixture.CreateDbContext();
                during = other.Set<PrintedMoneyScaleCheck>().Single();
            });

        (await Run(files)).Judged.Should().Be(1);

        during.Verdict.Should().Be(PrintedMoneyScaleVerdict.NotJudged);
        during.Attempts.Should().Be(1);
    }

    [Fact]
    public async Task DocumentDeleted_TakesItsVerdictWithIt()
    {
        var report = await Seed(2025, Report("DKK million"));
        await Run();

        await DbContext.Set<Document>().Where(row => row.Id == report.Id).ExecuteDeleteAsync();

        (await Checks().AnyAsync()).Should().BeFalse();
    }

    // The check may fail, be slow or be missing: the reading of figures knows nothing of it.
    [Fact]
    public async Task Extract_NeitherReadsNorWritesTheVerdictNorRefusesAFigure()
    {
        var report = await Seed(2025, Report("DKK million"));
        var statements = new Statements();
        await using var context = Fixture.CreateDbContext(options =>
            options.AddInterceptors(statements)
        );
        await DbContext.Entry(report).ReloadAsync();

        await new XbrlFactExtractionService(
            ServiceScopeSubstitute.Create(
                (typeof(EquiblesFinancialDbContext), context),
                (typeof(FinancialConceptRepository), new FinancialConceptRepository(context)),
                (typeof(EquityListingRepository), new EquityListingRepository(context))
            ),
            new InlineXbrlParser(),
            new StandaloneXbrlParser(),
            Files(),
            NullLogger<XbrlFactExtractionService>()
        ).Extract(report, CancellationToken.None);

        statements.Texts.Should().NotBeEmpty();
        statements.Texts.Should().NotContain(text => text.Contains(nameof(PrintedMoneyScaleCheck)));
        (await Checks().AnyAsync()).Should().BeFalse();
        (await DbContext.Set<FinancialFactRefusal>().AnyAsync()).Should().BeFalse();
        var stored = await DbContext.Set<FinancialFact>().AsNoTracking().ToListAsync();
        stored.Should().HaveCount(24);
        stored.Should().Contain(fact => fact.Value == 4_529_000m);
    }

    [Theory]
    // A full batch leaves more to do.
    [InlineData(2, true, true)]
    // Nothing of it could be read, so the store does not answer.
    [InlineData(2, false, false)]
    // The backlog is empty.
    [InlineData(3, true, false)]
    public async Task Worker_ContinuesAtOnceOnlyAfterAFullBatchItCouldRead(
        int batchSize,
        bool isReadable,
        bool continues
    )
    {
        var reports = new[]
        {
            await Seed(2025, Report("DKK million")),
            await Seed(2024, Report("DKK million")),
        };
        var files = isReadable
            ? Files()
            : Files([.. reports.Select(report => report.XbrlContentId)]);

        (await RunWorker(new() { BatchSize = batchSize }, files)).Should().Be(continues);

        (await Checks().CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Worker_ReportDeletedAfterSelection_ContinuesWithTheBacklog()
    {
        await Seed(2025, Report("DKK million"));
        var deleted = await Seed(2024, Report("DKK million"));
        var next = await Seed(2023, Report("DKK million"));
        var files = Files();
        files
            .When(manager => manager.OpenRead(Arg.Any<File>()))
            .Do(_ =>
            {
                using var other = Fixture.CreateDbContext();
                other.Set<Document>().Where(row => row.Id == deleted.Id).ExecuteDelete();
            });

        (await RunWorker(new() { BatchSize = 2 }, files)).Should().BeTrue();
        (await Checks().CountAsync()).Should().Be(1);

        (await RunWorker(new() { BatchSize = 2 }, Files())).Should().BeFalse();
        (await Checks().AnyAsync(row => row.DocumentId == next.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task Worker_IsOnUnlessTurnedOff()
    {
        await Seed(2025, Report("DKK million"));

        await RunWorker(new() { Enabled = false }, Files());
        (await Checks().AnyAsync()).Should().BeFalse();

        await RunWorker(new(), Files());
        (await Checks().CountAsync()).Should().Be(1);
    }

    private IQueryable<PrintedMoneyScaleCheck> Checks() =>
        DbContext.Set<PrintedMoneyScaleCheck>().AsNoTracking();

    private async Task ShouldBeNotJudged(PrintedMoneyScaleReason reason)
    {
        var check = await Checks().SingleAsync();
        check.Verdict.Should().Be(PrintedMoneyScaleVerdict.NotJudged);
        check.Reason.Should().Be(reason);
        check.Attempts.Should().BeLessThan(PrintedMoneyScaleCheck.MaxAttempts);
    }

    private async Task<PrintedMoneyScaleCheckResult> Run(
        IFileManager files = null,
        int batchSize = 20,
        int seconds = 60,
        IReadOnlyCollection<Guid> first = null
    )
    {
        // A context of its own each time, as each worker cycle has.
        await using var context = Fixture.CreateDbContext();
        return await Service(
                context,
                files,
                new() { BatchSize = batchSize, MaxSecondsPerReport = seconds }
            )
            .CheckBatch(first ?? []);
    }

    private static PrintedMoneyScaleCheckService Service(
        EquiblesFinancialDbContext context,
        IFileManager files = null,
        PrintedMoneyScaleCheckOptions options = null
    ) =>
        new(
            context,
            new PrintedMoneyScaleCheckRepository(context),
            new DocumentRepository(context),
            files ?? Files(),
            Options.Create(options ?? new()),
            NullLogger<PrintedMoneyScaleCheckService>()
        );

    // True when the worker asks for the short pause instead of the long one.
    private async Task<bool> RunWorker(PrintedMoneyScaleCheckOptions options, IFileManager files)
    {
        await using var services = new ServiceCollection()
            .AddScoped(_ => Fixture.CreateDbContext())
            .AddScoped(provider =>
                Service(provider.GetRequiredService<EquiblesFinancialDbContext>(), files, options)
            )
            .BuildServiceProvider();
        using var worker = new OneCycleWorker(
            services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(options)
        );
        await worker.Cycle();
        return (bool)
            typeof(BaseScraperWorker)
                .GetField("_continuationRequested", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(worker)!;
    }

    private sealed class OneCycleWorker(
        IServiceScopeFactory scopeFactory,
        IOptions<PrintedMoneyScaleCheckOptions> options
    )
        : PrintedMoneyScaleCheckWorker(
            Substitute.For<ILogger<PrintedMoneyScaleCheckWorker>>(),
            scopeFactory,
            Substitute.For<ErrorReporter>(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            options
        )
    {
        public Task Cycle() => DoWork(CancellationToken.None);
    }

    private sealed class Statements : DbCommandInterceptor
    {
        public List<string> Texts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Texts.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Texts.Add(command.CommandText);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    // Two statements of six lines over two years.
    private static string Report(string heading, string second = null, int? scale = 3)
    {
        string[] income =
        [
            "Revenue",
            "GrossProfit",
            "ProfitLossFromOperatingActivities",
            "FinanceIncome",
            "ProfitLossBeforeTax",
            "ProfitLoss",
        ];
        string[] cash =
        [
            "CashFlowsFromUsedInOperatingActivities",
            "InterestPaidClassifiedAsOperatingActivities",
            "InterestReceivedClassifiedAsOperatingActivities",
            "IncomeTaxesPaidRefundClassifiedAsOperatingActivities",
            "DividendsPaidClassifiedAsFinancingActivities",
            "PaymentsOfLeaseLiabilitiesClassifiedAsFinancingActivities",
        ];
        var report = new EsefPerShareReport();
        var amount = 4530;
        foreach (var (statement, title) in new[] { (income, heading), (cash, second ?? heading) })
        {
            report.Text(title);
            foreach (var line in statement)
            foreach (var year in new[] { 2025, 2024 })
                report
                    .Text("Line")
                    .Money(line, year, $"{--amount / 1000}.{amount % 1000:D3}", scale);
        }
        return report.Build(Lei, "DKK");
    }

    private FinancialFact Total(
        FinancialConcept concept,
        Document report,
        int year,
        decimal value
    ) =>
        new()
        {
            EquityIssuerId = _issuer.Id,
            FinancialConcept = concept,
            DocumentId = report.Id,
            Unit = "DKK",
            PeriodType = FactPeriodType.Instant,
            PeriodStart = new DateOnly(year, 12, 31),
            PeriodEnd = new DateOnly(year, 12, 31),
            Value = value,
            FiscalYear = year,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            Form = report.DocumentType,
            FiledDate = report.ReportingDate,
            AccessionNumber = report.AccessionNumber,
            Source = FinancialFactSource.FilingXbrl,
        };

    private static IFileManager Files(params Guid?[] unreadable)
    {
        var files = Substitute.For<IFileManager>();
        files
            .OpenRead(Arg.Any<File>())
            .Returns(call =>
                unreadable.Contains(call.Arg<File>().Id)
                    ? throw new IOException("The store does not answer.")
                    : new MemoryStream(call.Arg<File>().FileContent.Bytes, writable: false)
            );
        return files;
    }

    private async Task<Document> Seed(int year, string envelope, Action<Document> change = null)
    {
        var document = new Document
        {
            Issuer = _issuer,
            Content = StoredFile("report", [0x20]),
            DocumentType = DocumentType.EsefAnnualReport,
            ReportingForDate = new DateOnly(year, 12, 31),
            ReportingDate = new DateOnly(year + 1, 3, 31),
            AccessionNumber = $"{Lei}-{year}1231",
            XbrlStatus = XbrlCaptureStatus.Captured,
            XbrlType = XbrlType.InlineIxbrl,
            XbrlContent = StoredFile("xbrl", Compress(envelope)),
            XbrlUncompressedSize = envelope.Length,
        };
        change?.Invoke(document);
        DbContext.Add(document);
        await DbContext.SaveChangesAsync();
        return document;
    }

    private static byte[] Compress(string envelope) =>
        GzipCompressor.Compress(Encoding.UTF8.GetBytes(envelope));

    private static File StoredFile(string name, byte[] bytes) =>
        new()
        {
            Name = name,
            Extension = "gz",
            ContentType = "application/gzip",
            Size = bytes.Length,
            FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = bytes },
        };
}
