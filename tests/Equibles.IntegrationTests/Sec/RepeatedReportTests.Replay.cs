using System.Text;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace Equibles.IntegrationTests.Sec;

public partial class RepeatedReportTests
{
    private const string Inline = "<html><body><p>Revenue 1250</p></body></html>";

    [Fact]
    public async Task Pass_DrainsEighteenOlderCopiesAndAnotherPeriodInOneScan()
    {
        await SeedCompany();
        var ids = new List<Guid>();
        foreach (var (period, count) in new[] { (Period.AddYears(-1), 18), (Period, 1) })
        {
            await Save("Revenue 1250", First, period);
            for (var index = 0; index < count; index++)
            {
                var old = await Save("Revenue 1270", Later.AddDays(index), period);
                await Retain(old, Inline, 6);
                ids.Add(old);
            }
        }

        var clock = new ReplayClock();
        var result = await Pass(clock: clock);

        result["Reports"].Should().Be(2);
        result["ScanComplete"].Should().Be(true);
        result["Eligible"].Should().Be(19);
        result["Attempted"].Should().Be(19);
        result["Changed"].Should().Be(19);
        result["Deferred"].Should().Be(0);
        result["StopReason"].Should().Be("Finished");
        clock.Waits.Should().HaveCount(18).And.OnlyContain(wait => wait == TimeSpan.FromSeconds(5));
        clock.ActiveScopesDuringWait.Should().BeFalse();
        var current = Document.ContentBuilderVersion(DocumentType.EsefAnnualReport);
        var finished = await DbContext
            .Set<Document>()
            .CountAsync(d => ids.Contains(d.Id) && d.NormalizedContentVersion == current);
        finished.Should().Be(19);
    }

    [Theory]
    [InlineData(true, 6)]
    [InlineData(false, 6)]
    [InlineData(true, 0)]
    public async Task Pass_ReplaysOnlyTheLaggingRetainedReportAfterComparison(
        bool unchanged,
        int version
    )
    {
        await SeedCompany();
        var current = Encoding.UTF8.GetString(
            EsefReportContent.Build(
                Inline,
                new SecDocumentHtmlNormalizer(),
                new SecDocumentHtmlToMarkdownConverter()
            )
        );
        var old = unchanged ? current : current.Replace("1250", "1270");
        var first = await Save(old, First);
        var original = await Retain(first, Inline, version, attempts: 2);
        var chunkId = await OriginalChunk(first);
        var second = await Save(current, Later);
        (await Marks()).Should().BeEmpty();

        await Pass(markStored: false);
        await Pass(markStored: false, listOnce: true);
        var before = await Stored(first);
        before.NormalizedContentVersion.Should().Be(version);
        before.NormalizedContentAttempts.Should().Be(2);

        await Pass();
        await Pass();

        var after = await Stored(first);
        after
            .NormalizedContentVersion.Should()
            .Be(Document.ContentBuilderVersion(after.DocumentType));
        after.NormalizedContentAttempts.Should().Be(0);
        after.XbrlContentId.Should().Be(original.XbrlContentId);
        (after.ContentId == original.ContentId).Should().Be(unchanged);
        if (unchanged)
            (await OriginalChunk(first)).Should().Be(chunkId);
        else
            (await DbContext.Set<Chunk>().AnyAsync(c => c.DocumentId == first)).Should().BeFalse();
        (await Marks()).Should().BeEquivalentTo([(second, first)]);
    }

    // Text that comes out the same keeps its new passages and their wait; changed text drops both.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pass_ReportWhoseReplacedPassagesAwaitEmbeddings_WaitsOnlyForPassagesThatStay(
        bool unchanged
    )
    {
        await SeedCompany();
        var current = Encoding.UTF8.GetString(
            EsefReportContent.Build(
                Inline,
                new SecDocumentHtmlNormalizer(),
                new SecDocumentHtmlToMarkdownConverter()
            )
        );
        var first = await Save(unchanged ? current : current.Replace("1250", "1270"), First);
        await Retain(first, Inline, 6);
        await SetReplayed(first);
        var second = await Save(current, Later);

        await Pass();

        var stored = await Stored(first);
        (stored.ChunkReplayAwaitingEmbeddingAt != null).Should().Be(unchanged);
        (stored.ChunkedAt != null).Should().Be(unchanged);
        (await DbContext.Set<Chunk>().CountAsync(chunk => chunk.DocumentId == first))
            .Should()
            .Be(unchanged ? 1 : 0);
        (await Marks()).Should().BeEquivalentTo([(second, first)]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task Pass_JsonWithoutNotes_ParksOnceAndNeverFetchesTheVisualReport(int version)
    {
        await SeedCompany();
        var first = await Save(Text, First);
        var original = await Retain(
            first,
            DocumentNormalizationBackfillPostgresTests.JsonReport.Replace(
                "DisclosureOfBorrowingsExplanatory",
                "Borrowings"
            ),
            version,
            json: true
        );
        await Save(Corrected, Later);
        var handler = new EsefVisualReportTestHandler();
        var chunkId = await OriginalChunk(first);
        var park = await Pass(visual: handler);
        park["Parked"].Should().Be(1);
        (await OriginalChunk(first)).Should().Be(chunkId);
        (await Stored(first)).NormalizedContentVersion.Should().Be(version);
        var next = await Pass(visual: handler);
        next["Eligible"].Should().Be(0);
        next["Attempted"].Should().Be(0);
        (await OriginalChunk(first)).Should().Be(chunkId);

        var stored = await Stored(first);
        stored.ContentId.Should().Be(original.ContentId);
        stored.NormalizedContentVersion.Should().Be(version);
        stored.NormalizedContentAttempts.Should().Be(Document.MaxNormalizedContentAttempts);
        (await DbContext.Set<Chunk>().SingleAsync()).DocumentId.Should().Be(first);
        handler.Requests.Should().BeEmpty();
        (await Marks()).Should().BeEmpty();
    }

    [Fact]
    public async Task Pass_TransientBlankOutput_SpendsOnlyRemainingAttempts()
    {
        await SeedCompany();
        var first = await Save(Text, First);
        var original = await Retain(
            first,
            Inline,
            6,
            attempts: Document.MaxNormalizedContentAttempts - 2
        );
        await Save(Corrected, Later);
        var converter = Substitute.For<ISecDocumentHtmlToMarkdownConverter>();
        converter.Convert(Arg.Any<string>()).Returns("  ");
        await Pass(converter: converter);
        (await Stored(first))
            .NormalizedContentAttempts.Should()
            .Be(Document.MaxNormalizedContentAttempts - 1);
        await Pass(converter: converter);
        await Pass(converter: converter);

        converter.Received(2).Convert(Arg.Any<string>());
        var stored = await Stored(first);
        stored.NormalizedContentAttempts.Should().Be(Document.MaxNormalizedContentAttempts);
        stored.NormalizedContentVersion.Should().Be(6);
        stored.ContentId.Should().Be(original.ContentId);
        (await DbContext.Set<Chunk>().SingleAsync()).DocumentId.Should().Be(first);
    }

    [Theory]
    [InlineData("version")]
    [InlineData("group")]
    [InlineData("envelope")]
    public async Task Pass_DuringConversion_ReservesBeforeReadingAndRejectsChangedInputs(
        string change
    )
    {
        await SeedCompany();
        var first = await Save(Text, First);
        var original = await Retain(first, Inline, 6);
        await Save(Corrected, Later);
        var converter = Substitute.For<ISecDocumentHtmlToMarkdownConverter>();
        var reserved = -1;
        converter
            .Convert(Arg.Any<string>())
            .Returns(_ =>
            {
                using var other = Fixture.CreateDbContext();
                other.Database.SetCommandTimeout(5);
                var row = other.Set<Document>().Single(d => d.Id == first);
                reserved = row.NormalizedContentAttempts;
                if (change == "version")
                    row.NormalizedContentVersion = Document.ContentBuilderVersion(row.DocumentType);
                else if (change == "group")
                    row.ReportingForDate = Period.AddYears(-1);
                else
                    row.XbrlContentId = null;
                other.SaveChanges();
                return Corrected;
            });

        await Pass(converter: converter);

        reserved.Should().Be(1);
        converter.Received(1).Convert(Arg.Any<string>());
        var stored = await Stored(first);
        stored.ContentId.Should().Be(original.ContentId);
        stored.NormalizedContentAttempts.Should().Be(1);
        (await DbContext.Set<Chunk>().SingleAsync()).DocumentId.Should().Be(first);
        (await Marks()).Should().BeEmpty();
    }

    [Fact]
    public async Task Pass_StillEligibleAfterRace_RechecksTheGroupAndUsesOnlyTheSecondConversion()
    {
        await SeedCompany();
        var first = await Save(Text, First);
        var original = await Retain(first, Inline, 6);
        await Save(Corrected, Later);
        var sibling = await Save(Text.Replace("250", "280"), Later.AddDays(1));
        await Retain(
            sibling,
            Inline,
            Document.ContentBuilderVersion(DocumentType.EsefAnnualReport)
        );
        var converter = Substitute.For<ISecDocumentHtmlToMarkdownConverter>();
        var reservations = new List<int>();
        converter
            .Convert(Arg.Any<string>())
            .Returns(_ =>
            {
                using var other = Fixture.CreateDbContext();
                other.Database.SetCommandTimeout(5);
                var row = other.Set<Document>().Single(d => d.Id == first);
                reservations.Add(row.NormalizedContentAttempts);
                if (reservations.Count == 1)
                {
                    row.ReportingDate = First.AddDays(-1);
                    // A stale retry must not pick up a sibling that became eligible mid-drain.
                    other.Set<Document>().Single(d => d.Id == sibling).NormalizedContentVersion = 6;
                    other.SaveChanges();
                    return Corrected;
                }
                return Text;
            });

        var clock = new ReplayClock();
        var result = await Pass(converter: converter, clock: clock);
        clock.Waits.Should().Equal(TimeSpan.FromSeconds(5));
        result["Stale"].Should().Be(1);
        result["Attempted"].Should().Be(2);
        result["Unchanged"].Should().Be(1);
        result["Deferred"].Should().Be(0);
        reservations.Should().Equal(1, 2);
        var stored = await Stored(first);
        stored.ContentId.Should().Be(original.ContentId);
        stored
            .NormalizedContentVersion.Should()
            .Be(Document.ContentBuilderVersion(stored.DocumentType));
        stored.NormalizedContentAttempts.Should().Be(0);
        (await Stored(sibling)).NormalizedContentVersion.Should().Be(6);
        (await Stored(sibling)).NormalizedContentAttempts.Should().Be(0);
        (await DbContext.Set<Chunk>().Select(c => c.DocumentId).ToListAsync())
            .Should()
            .BeEquivalentTo([first, sibling]);
        (await Marks()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task ReplaceContent_ReadableVersionZero_RejectsBlankAtTheLockedRow(string body)
    {
        await SeedCompany();
        var first = await Save(Text, First);
        var original = await Retain(first, Inline, 0);
        var document = await new DocumentRepository(DbContext).GetWithContent(first);
        document.Content.Size = 0;
        var replace = () => Persistence().ReplaceContent(document, Encoding.UTF8.GetBytes(body));

        await replace.Should().ThrowAsync<InvalidDataException>();

        (await Stored(first)).ContentId.Should().Be(original.ContentId);
        (await DbContext.Set<Chunk>().SingleAsync()).DocumentId.Should().Be(first);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pass_LinkWithDifferentLineCounts_ReplaysTheLaggingEndAndRechecksDirectly(
        bool equal
    )
    {
        await SeedCompany();
        var first = await Save(Text, First);
        var later = await Save(Text, Later);
        await DbContext
            .Set<RepeatedReport>()
            .ExecuteUpdateAsync(set => set.SetProperty(mark => mark.ContentVersion, 6));
        await Retain(first, Inline, 6);
        await Replace(later, "Revenue 1250");
        (await Marks()).Should().BeEquivalentTo([(later, first)]);
        var converter = Substitute.For<ISecDocumentHtmlToMarkdownConverter>();
        converter.Convert(Arg.Any<string>()).Returns(equal ? "Revenue 1250" : "Revenue 1270");

        await Pass(converter: converter);
        await Pass(converter: converter);

        converter.Received(1).Convert(Arg.Any<string>());
        var link = await DbContext.Set<RepeatedReport>().AsNoTracking().SingleOrDefaultAsync();
        if (equal)
            link.ContentVersion.Should()
                .Be(Document.ContentBuilderVersion(DocumentType.EsefAnnualReport));
        else
            link.Should().BeNull();
    }

    [Fact]
    public async Task Apply_BothVersionsHaveDirectMatches_KeepsTheirStandingCopiesSeparate()
    {
        await SeedCompany();
        var first = await Save(Text, First);
        var second = await Save(Text, Later);
        await DbContext
            .Set<Document>()
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.NormalizedContentVersion, 6));
        var target = new ReportKey(_company.Id, DocumentType.EsefAnnualReport, Period);
        var from = target with { ReportingForDate = Period.AddYears(-1) };
        var third = await Save(Text, First, from.ReportingForDate);
        var fourth = await Save(Text, Later, from.ReportingForDate);
        await DbContext.Set<RepeatedReport>().ExecuteDeleteAsync();
        // Both candidate buckets load equal digests. The final choice must still check the version.
        var prepared = await Marker()
            .PrepareMoves(
                [new ReportMove(third, from, target), new ReportMove(fourth, from, target)],
                CancellationToken.None
            );
        await using var tx = await DbContext.Database.BeginTransactionAsync();
        await prepared.Apply(
            _ =>
                DbContext
                    .Set<Document>()
                    .Where(d => d.Id == third || d.Id == fourth)
                    .ExecuteUpdateAsync(set => set.SetProperty(d => d.ReportingForDate, Period)),
            CancellationToken.None
        );
        await tx.CommitAsync();
        (await Marks()).Should().BeEquivalentTo([(second, first), (fourth, third)]);
    }

    [Fact]
    public async Task Apply_EarlierArrivalAtAnotherVersion_CannotRedirectTheEstablishedPair()
    {
        await SeedCompany();
        var first = await Save(Text, First);
        var second = await Save(Text, Later);
        await DbContext
            .Set<Document>()
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.NormalizedContentVersion, 6));
        await DbContext
            .Set<RepeatedReport>()
            .ExecuteUpdateAsync(set => set.SetProperty(mark => mark.ContentVersion, 6));
        var incoming = await Save(Text, First.AddDays(-1), Period.AddYears(-1));
        var target = new ReportKey(_company.Id, DocumentType.EsefAnnualReport, Period);
        var from = target with { ReportingForDate = Period.AddYears(-1) };
        var prepared = await Marker()
            .PrepareMoves([new ReportMove(incoming, from, target)], CancellationToken.None);
        await using var tx = await DbContext.Database.BeginTransactionAsync();
        await prepared.Apply(
            _ => SetDocument(incoming, set => set.SetProperty(d => d.ReportingForDate, Period)),
            CancellationToken.None
        );
        await tx.CommitAsync();
        (await Marks()).Should().BeEquivalentTo([(second, first)]);
        await Pass();
        (await Marks()).Should().BeEquivalentTo([(second, first)]);
    }

    private Task<Guid> OriginalChunk(Guid id) =>
        DbContext.Set<Chunk>().Where(c => c.DocumentId == id).Select(c => c.Id).SingleAsync();

    private Task<Document> Stored(Guid id) =>
        DbContext.Set<Document>().AsNoTracking().SingleAsync(d => d.Id == id);

    private async Task<Document> Retain(
        Guid id,
        string source,
        int version,
        int attempts = 0,
        bool json = false
    )
    {
        var envelope = new Equibles.Media.Data.Models.File
        {
            Name = "retained",
            Extension = "gz",
            ContentType = "application/gzip",
            FileContent = new Equibles.Media.Data.Models.FileContent
            {
                Bytes = GzipCompressor.Compress(Encoding.UTF8.GetBytes(source)),
            },
        };
        DbContext.Add(envelope);
        AddChunk(id, First, Text);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        await SetDocument(
            id,
            set =>
                set.SetProperty(d => d.NormalizedContentVersion, version)
                    .SetProperty(d => d.NormalizedContentAttempts, attempts)
                    .SetProperty(d => d.XbrlStatus, XbrlCaptureStatus.Captured)
                    .SetProperty(d => d.XbrlType, json ? XbrlType.JsonXbrl : XbrlType.InlineIxbrl)
                    .SetProperty(d => d.XbrlContentId, envelope.Id)
        );
        return await Stored(id);
    }
}
