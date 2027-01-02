using System.Data.Common;
using System.Text;
using System.Text.Json;
using Equibles.CommonStocks.BusinessLogic.Merge;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

public partial class XbrlFactExtractionServiceExtractTests
{
    private const string SpeciesAccession = "0001555280-26-000011";
    private const string SpeciesAxis = "srt:ProductOrServiceAxis";

    [Fact]
    public async Task Extract_RealSpeciesSwap_StoresEvidenceBeforeFactsAndKeepsFiledTagsAndValues()
    {
        var (document, source) = await SeedSpecies();
        var commands = new PresentationCommands();
        await using var context = Fixture.CreateDbContext(options =>
            options.AddInterceptors(commands)
        );
        await BuildSut(context: context).Extract(document, CancellationToken.None);

        commands
            .Commands.FindIndex(sql => sql.Contains("INSERT INTO \"FactPresentationConflict\""))
            .Should()
            .BeInRange(
                0,
                commands.Commands.FindIndex(sql => sql.Contains("INSERT INTO \"FinancialFact\""))
                    - 1
            );
        var check = await PresentationCheck(document);
        check.Verdict.Should().Be(FilingPresentationVerdict.Conflicted);
        check.DirectConflicts.Should().Be(6);
        check.PropagatedWithheld.Should().Be(0);
        check.SuspectedCount.Should().Be(0);
        check.XbrlContentId.Should().Be(document.XbrlContentId!.Value);

        var conflicts = await PresentationConflicts(document);
        conflicts
            .Should()
            .HaveCount(6)
            .And.OnlyContain(row =>
                row.Axis == SpeciesAxis
                && row.Kind == FactPresentationConflictKind.DirectCycle
                && row.Status == FactPresentationConflictStatus.Presented
            );
        var filed = await DbContext
            .Set<FinancialFact>()
            .AsNoTracking()
            .Where(row => row.DocumentId == document.Id && row.DimensionsKey != "")
            .Select(row => new
            {
                row.FinancialConcept.Tag,
                row.PeriodStart,
                row.PeriodEnd,
                row.Unit,
                row.DimensionsKey,
                row.Value,
                row.Decimals,
            })
            .ToListAsync();
        var original = new InlineXbrlParser()
            .Parse(source)
            .Where(fact => fact.Dimensions.Count > 0)
            .Select(fact => new
            {
                fact.Tag,
                fact.PeriodStart,
                fact.PeriodEnd,
                fact.Unit,
                DimensionsKey = XbrlDimensionsKey.Compute(fact.Dimensions),
                fact.Value,
                fact.Decimals,
            });
        filed.Should().BeEquivalentTo(original);
        foreach (var conflict in conflicts)
        {
            var fact = filed.Single(row =>
                row.DimensionsKey == conflict.DimensionsKey
                && row.PeriodStart == conflict.PeriodStart
                && row.PeriodEnd == conflict.PeriodEnd
            );
            fact.Value.Should().Be(conflict.FiledValue);
            using var json = JsonDocument.Parse(conflict.Evidence);
            var occurrence = json.RootElement.GetProperty("occurrences").EnumerateArray().Single();
            occurrence.GetProperty("contextId").GetString().Should().Be(conflict.ContextId);
            source.Should().Contain(occurrence.GetProperty("contextXml").GetString());
        }
    }

    [Fact]
    public async Task Replay_NewRuleVersion_ReplacesRowsTogetherAndLeavesFactsByteForByte()
    {
        var (document, _) = await SeedSpecies();
        await BuildSut().Extract(document, CancellationToken.None);
        var previous = await PresentationConflicts(document);
        var storedFacts = await StoredFactBytes(document);
        var rule = FilingPresentationWriter.RuleVersion + 1;

        var clock = new PresentationClock();
        var interceptor = new PresentationCommands { RejectConflictInsert = true };
        await using (
            var context = Fixture.CreateDbContext(options => options.AddInterceptors(interceptor))
        )
        {
            var run = () =>
                Replay(context: context, time: clock).Run(1, CancellationToken.None, rule);
            await run.Should().ThrowAsync<DbUpdateException>();
        }
        (await PresentationCheck(document)).RuleVersion.Should().Be(rule - 1);
        (await PresentationConflicts(document))
            .Should()
            .BeEquivalentTo(
                previous,
                options =>
                    options
                        .Excluding(row => row.Document)
                        .Excluding(row => row.Issuer)
                        .Excluding(row => row.Concept)
            );

        (await Replay(time: clock).Run(1, CancellationToken.None, rule)).Should().Be((0, 0));
        clock.Current += FilingPresentationReplay.RetryInterval;
        (await Replay(time: clock).Run(1, CancellationToken.None, rule)).Should().Be((1, 1));
        var replaced = await PresentationConflicts(document);
        replaced
            .Should()
            .BeEquivalentTo(
                previous,
                options =>
                    options
                        .Excluding(row => row.Id)
                        .Excluding(row => row.RuleVersion)
                        .Excluding(row => row.DetectedAt)
                        .Excluding(row => row.Document)
                        .Excluding(row => row.Issuer)
                        .Excluding(row => row.Concept)
            );
        replaced.Should().OnlyContain(row => row.RuleVersion == rule);
        (await PresentationCheck(document)).Attempts.Should().Be(2);
        (await Replay(time: clock).Run(1, CancellationToken.None, rule)).Should().Be((0, 0));
        (await StoredFactBytes(document)).Should().Equal(storedFacts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replay_AnnualsBeforeInterims_AndRetriesEachFailedCaptureAtMostFiveTimes(
        bool amended
    )
    {
        var (annual, source) = await SeedSpecies();
        var older = await SeedDocument(source, "0001555280-25-000003", annual.Issuer);
        older.DocumentType = amended ? DocumentType.TenKa : DocumentType.TwentyF;
        var interim = await SeedDocument(source, "0001555280-26-000099", annual.Issuer);
        interim.DocumentType = amended ? DocumentType.TenQa : DocumentType.TenQ;
        interim.ReportingDate = new DateOnly(2026, 8, 8);
        await DbContext.SaveChangesAsync();
        foreach (var report in new[] { annual, older, interim })
            await BuildSut().Extract(report, CancellationToken.None);

        await DbContext.Set<FilingPresentationCheck>().ExecuteDeleteAsync();
        var clock = new PresentationClock();
        var replay = Replay(time: clock);
        (await replay.Run(1, CancellationToken.None)).Should().Be((1, 1));
        (await PresentationCheck(annual)).Verdict.Should().Be(FilingPresentationVerdict.Conflicted);
        (await replay.Run(1, CancellationToken.None)).Should().Be((1, 1));
        (await PresentationCheck(older)).Verdict.Should().Be(FilingPresentationVerdict.Conflicted);

        var badFiles = Substitute.For<IFileManager>();
        badFiles
            .OpenRead(Arg.Any<File>())
            .Returns<Stream>(_ => throw new IOException("Missing captured blob"));
        replay = Replay(files: badFiles, time: clock);
        for (var attempt = 1; attempt <= FilingPresentationCheck.MaxAttempts; attempt++)
        {
            (await replay.Run(1, CancellationToken.None)).Should().Be((1, 0));
            var check = await PresentationCheck(interim);
            check.Attempts.Should().Be(attempt);
            check.Reason.Should().Be(FilingPresentationReason.ReadFailed);
            check.Verdict.Should().Be(FilingPresentationVerdict.NotJudged);
            (await replay.Run(1, CancellationToken.None)).Should().Be((0, 0));
            clock.Current += FilingPresentationReplay.RetryInterval;
        }
        (await replay.Run(1, CancellationToken.None)).Should().Be((0, 0));
    }

    [Fact]
    public async Task Replay_CaptureReplacedDuringRead_DropsStaleReadingAndChecksReplacement()
    {
        var (document, source) = await SeedSpecies();
        await BuildSut().Extract(document, CancellationToken.None);
        var firstCapture = document.XbrlContentId;
        var clean = source
            .Replace(">Dogs and Cats<", ">SpeciesPlaceholder<")
            .Replace(">Horses<", ">Dogs and Cats<")
            .Replace(">SpeciesPlaceholder<", ">Horses<");
        clean.Should().NotBe(source);
        new InlineXbrlParser().ParseEnvelope(clean).Presentation.Conflicts.Should().BeEmpty();

        var recapturingStore = Substitute.For<IFileManager>();
        recapturingStore
            .OpenRead(Arg.Any<File>())
            .Returns<Task<Stream>>(async call =>
            {
                await using var db = Fixture.CreateDbContext();
                var current = await db.Set<Document>().SingleAsync(row => row.Id == document.Id);
                var compressed = GzipCompressor.Compress(Encoding.UTF8.GetBytes(clean));
                var replacement = new File
                {
                    Name = "replacement",
                    Extension = "gz",
                    ContentType = "application/gzip",
                    Size = compressed.Length,
                    FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = compressed },
                };
                db.Add(replacement);
                current.XbrlContent = replacement;
                await db.SaveChangesAsync();
                return new MemoryStream(call.Arg<File>().FileContent.Bytes, writable: false);
            });

        var rule = FilingPresentationWriter.RuleVersion + 1;
        (await Replay(files: recapturingStore).Run(1, CancellationToken.None, rule))
            .Should()
            .Be((1, 0));
        (await PresentationCheck(document)).XbrlContentId.Should().Be(firstCapture!.Value);
        (await PresentationConflicts(document)).Should().HaveCount(6);
        (await Replay().Run(1, CancellationToken.None, rule)).Should().Be((1, 1));
        var current = await PresentationCheck(document);
        current.XbrlContentId.Should().NotBe(firstCapture.Value);
        current.Verdict.Should().Be(FilingPresentationVerdict.Clean);
        (await PresentationConflicts(document)).Should().BeEmpty();
    }

    [Fact]
    public async Task MergeIssuer_ConflictsFollowTheSurvivor_FilingCheckFollowsItsDocument()
    {
        var (document, _) = await SeedSpecies();
        await BuildSut().Extract(document, CancellationToken.None);
        var cik = document.Issuer.Cik;
        document.Issuer.Cik = null;
        await DbContext.SaveChangesAsync();
        var survivor = new EquityIssuer { Name = "Zoetis", Cik = cik };
        var evidence = new EquityDirectorySourceRecord
        {
            Source = "gleif-isin",
            SourceRecordKey = "US98978V1035",
            PayloadHash = Guid.NewGuid().ToString("N"),
            PayloadJson = "{}",
        };
        DbContext.AddRange(survivor, evidence);
        await DbContext.SaveChangesAsync();

        var manager = new EquityIssuerMergeManager(
            DbContext,
            new EquityIssuerRepository(DbContext),
            []
        );
        var result = await manager.Merge(
            new EquityIssuerMergeRequest
            {
                RetiredIssuerId = document.EquityIssuerId,
                SurvivingIssuerId = survivor.Id,
                EvidenceKind = "gleif-related-isin",
                EvidenceSourceRecordIds = [evidence.Id],
                MergedBy = "operator@example.org",
                Execute = true,
            }
        );

        result.Refusals.Should().BeEmpty();
        (await PresentationConflicts(document))
            .Should()
            .HaveCount(6)
            .And.OnlyContain(row => row.EquityIssuerId == survivor.Id);
        (await PresentationCheck(document))
            .Verdict.Should()
            .Be(FilingPresentationVerdict.Conflicted);
    }

    [Fact]
    public async Task Extract_VisibleSwapDisagreesWithCollapsedHiddenValue_Withholds()
    {
        var (document, _) = await SeedSpecies(source =>
            source
                .Replace(
                    """<ix:nonFraction unitRef="usd" contextRef="c-144" decimals="-6" name="us-gaap:Revenues" format="ixt:num-dot-decimal" scale="6" id="f-608">6,283</ix:nonFraction>""",
                    """<ix:nonFraction unitRef="usd" contextRef="c-144" decimals="-1" name="us-gaap:Revenues">100</ix:nonFraction>"""
                )
                .Replace(
                    "</ix:resources></ix:header>",
                    """
                    </ix:resources><ix:hidden><ix:nonFraction unitRef="usd" contextRef="c-144" decimals="0" name="us-gaap:Revenues">101</ix:nonFraction></ix:hidden></ix:header>
                    """
                )
        );

        await BuildSut().Extract(document, CancellationToken.None);

        var rows = await PresentationConflicts(document);
        rows.Count(row => row.Status == FactPresentationConflictStatus.Presented).Should().Be(5);
        var withheld = rows.Single(row => row.ContextId == "c-144");
        withheld.Kind.Should().Be(FactPresentationConflictKind.ContradictoryOccurrences);
        withheld.Status.Should().Be(FactPresentationConflictStatus.Withheld);
        withheld.Reason.Should().Be(FactPresentationConflictReason.PersistedValueMismatch);
        withheld.PresentedMember.Should().BeNull();
        withheld.FiledValue.Should().Be(101);
        using var evidence = JsonDocument.Parse(withheld.Evidence);
        evidence.RootElement.GetProperty("persistedValue").GetDecimal().Should().Be(101);
        evidence
            .RootElement.GetProperty("occurrences")[0]
            .GetProperty("value")
            .GetDecimal()
            .Should()
            .Be(100);
        (
            await DbContext
                .Set<FinancialFact>()
                .SingleAsync(row =>
                    row.DocumentId == document.Id
                    && row.FinancialConceptId == withheld.FinancialConceptId
                    && row.DimensionsKey == withheld.DimensionsKey
                    && row.PeriodEnd == withheld.PeriodEnd
                )
        )
            .Value.Should()
            .Be(101);
    }

    private async Task<(Document Document, string Source)> SeedSpecies(
        Func<string, string> adjust = null
    )
    {
        var source = await System.IO.File.ReadAllTextAsync(
            Path.Combine(
                AppContext.BaseDirectory,
                "Sec",
                "Fixtures",
                "zts-0001555280-26-000011-species.xhtml"
            )
        );
        source = adjust?.Invoke(source) ?? source;
        var document = await SeedDocument(
            source,
            SpeciesAccession,
            new EquityIssuer
            {
                Name = "Zoetis Inc.",
                Cik = "0001555280",
                FiscalYearEndMonth = 12,
                FiscalYearEndDay = 31,
            }
        );
        document.DocumentType = DocumentType.TenK;
        document.ReportingDate = new DateOnly(2026, 2, 12);
        document.ReportingForDate = new DateOnly(2025, 12, 31);
        await DbContext.SaveChangesAsync();
        return (document, source);
    }

    private Task<FilingPresentationCheck> PresentationCheck(Document document) =>
        DbContext
            .Set<FilingPresentationCheck>()
            .AsNoTracking()
            .SingleAsync(row => row.DocumentId == document.Id);

    private Task<List<FactPresentationConflict>> PresentationConflicts(Document document) =>
        DbContext
            .Set<FactPresentationConflict>()
            .AsNoTracking()
            .Where(row => row.DocumentId == document.Id)
            .ToListAsync();

    private Task<List<string>> StoredFactBytes(Document document) =>
        DbContext
            .Database.SqlQuery<string>(
                $"""SELECT to_jsonb(f)::text AS "Value" FROM "FinancialFact" f WHERE f."DocumentId" = {document.Id} ORDER BY f."Id" """
            )
            .ToListAsync();

    private FilingPresentationReplay Replay(
        EquiblesFinancialDbContext context = null,
        IFileManager files = null,
        TimeProvider time = null
    )
    {
        if (files == null)
        {
            files = Substitute.For<IFileManager>();
            files
                .OpenRead(Arg.Any<File>())
                .Returns(call => new MemoryStream(
                    call.Arg<File>().FileContent.Bytes,
                    writable: false
                ));
        }
        return new FilingPresentationReplay(
            context ?? DbContext,
            files,
            new InlineXbrlParser(),
            time ?? TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FilingPresentationReplay>.Instance
        );
    }

    private sealed class PresentationClock : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = new(2026, 8, 10, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Current;
    }

    private sealed class PresentationCommands : DbCommandInterceptor
    {
        public bool RejectConflictInsert { get; init; }
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Commands.Add(command.CommandText);
            if (
                RejectConflictInsert
                && command.CommandText.Contains("INSERT INTO \"FactPresentationConflict\"")
            )
                throw new InvalidOperationException("Failed conflict insert");
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
