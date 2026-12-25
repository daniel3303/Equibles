using System.IO.Compression;
using System.Net;
using System.Text;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// The prospectus data set import against Postgres, over real rows sliced from SEC's archives: the
/// 16-month window, a re-read or consolidated archive that adds nothing, a supplement that replaces
/// the fee it amends, and the rows that are kept but never shown.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class ProspectusDataSetImportServiceTests : IAsyncLifetime
{
    private const string Folder =
        "https://www.sec.gov/files/dera/data/mutual-fund-prospectus-risk/return-summary-data-sets/";
    private const string AmendedClass = "C000241132";
    private static readonly DateOnly Today = new(2026, 12, 23);

    private readonly ParadeDbFixture _fixture;
    private readonly List<EquiblesFinancialDbContext> _contexts = [];
    private readonly ISecEdgarClient _edgar = Substitute.For<ISecEdgarClient>();
    private readonly TimeProvider _time = Substitute.For<TimeProvider>();
    private readonly List<string> _catalog = [];
    private DateTimeOffset _now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    public ProspectusDataSetImportServiceTests(ParadeDbFixture fixture)
    {
        _fixture = fixture;
        _time.GetUtcNow().Returns(_ => _now);
        _edgar
            .DownloadStream(ProspectusDataSetCatalog.PageUrl)
            .Returns(_ =>
                Task.FromResult<Stream>(
                    new MemoryStream(
                        Encoding.UTF8.GetBytes(
                            string.Concat(
                                _catalog.Select(file => $"<a href=\"{Folder}{file}\">x</a>")
                            )
                        )
                    )
                )
            );
    }

    public async Task InitializeAsync() => await _fixture.ResetAsync();

    public Task DisposeAsync()
    {
        foreach (var context in _contexts)
            context.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ImportPending_ReadsTheWindowOldestFirst_AndNothingTwice()
    {
        List("2026-11_rr1.zip", Archive("2026-11"));
        List("2026q2_rr1.zip", Archive("2026q2"));
        List("2025q2_rr1.zip", Archive("2025q4"));

        (await Sut().ImportPending(1, CancellationToken.None)).Should().BeTrue();
        await using (var first = _fixture.CreateDbContext())
            (await first.Set<ProspectusDataSetImport>().SingleAsync())
                .FileName.Should()
                .Be("2026q2_rr1.zip");
        (await Sut().ImportPending(1, CancellationToken.None)).Should().BeFalse();
        (await Sut().ImportPending(1, CancellationToken.None)).Should().BeFalse();

        await _edgar.Received(1).DownloadStream(Folder + "2026-11_rr1.zip");
        await _edgar.Received(1).DownloadStream(Folder + "2026q2_rr1.zip");
        await _edgar.DidNotReceive().DownloadStream(Folder + "2025q2_rr1.zip");
        await using var verify = _fixture.CreateDbContext();
        var november = await verify
            .Set<ProspectusDataSetImport>()
            .SingleAsync(row => row.FileName == "2026-11_rr1.zip");
        november.PeriodStart.Should().Be(new DateOnly(2026, 11, 1));
        november.FeeCount.Should().Be(7);
        november.ProposalCount.Should().Be(2);
        var fee = await verify.Set<FundClassFee>().SingleAsync(row => row.ClassId == "C000033067");
        fee.TotalExpenses.Should().Be(0.0387m);
        fee.RegistrantCik.Should().Be("5138");
        fee.SetAside.Should().BeNull();
    }

    [Fact]
    public async Task ImportPending_AConsolidatedArchive_AddsNothing()
    {
        List("2026-11_rr1.zip", Archive("2026-11"));
        await Sut().ImportPending(2, CancellationToken.None);
        var before = await Values();

        _catalog.Clear();
        List("2026q4_rr1.zip", Archive("2026-11"));
        await Sut().ImportPending(2, CancellationToken.None);

        (await Values()).Should().BeEquivalentTo(before);
        await using var verify = _fixture.CreateDbContext();
        (
            await verify
                .Set<FundClassFee>()
                .Select(fee => fee.DataSetFileName)
                .Distinct()
                .ToListAsync()
        )
            .Should()
            .Equal("2026q4_rr1.zip");
    }

    [Fact]
    public async Task GetNewest_ASupplementReplacesTheFeeItAmends_FromItsOwnDay()
    {
        List("2026q2_rr1.zip", Archive("2026q2"));
        List("2026-11_rr1.zip", Archive("2026-11"));
        await Sut().ImportPending(2, CancellationToken.None);

        (await Newest(AmendedClass, Today)).NetExpenses.Should().Be(0.0099m);
        // Filed on 9 November, effective on the 10th.
        (await Newest(AmendedClass, new DateOnly(2026, 11, 9)))
            .NetExpenses.Should()
            .Be(0.0131m);
        // Filed on 21 April for a prospectus of the 28th.
        (await Newest(AmendedClass, new DateOnly(2026, 4, 27)))
            .Should()
            .BeNull();
    }

    [Fact]
    public async Task GetNewest_AClassWhoseNewestFeeIsSetAside_ReturnsNothing()
    {
        List("2026q2_rr1.zip", Archive("2026q2"));
        List("2026-10_rr1.zip", Archive("2026-10"));
        await Sut().ImportPending(2, CancellationToken.None);

        await using var verify = _fixture.CreateDbContext();
        (await verify.Set<FundClassFee>().SingleAsync(fee => fee.ClassId == "C000266407"))
            .SetAside.Should()
            .Be(FundClassFeeSetAside.ImplausibleScale);
        (await verify.Set<FundClassFee>().SingleAsync(fee => fee.ClassId == "C000254617"))
            .SetAside.Should()
            .Be(FundClassFeeSetAside.ConflictingValues);
        (await Newest("C000266407", Today)).Should().BeNull();
        (await Newest("C000254617", Today)).Should().BeNull();
    }

    [Fact]
    public async Task ImportPending_TwoFilingsOfOneDayThatDisagree_AreSetAside_UntilTheyAgree()
    {
        // The supplement as if filed and taking effect on the day of the prospectus it amends.
        string SameDay(string line) =>
            line.Replace("\t20261110\t497\t20261109\t", "\t20260428\t497\t20260421\t");
        List("2026q2_rr1.zip", Archive("2026q2"));
        List("2026-11_rr1.zip", Archive("2026-11", SameDay));
        await Sut().ImportPending(2, CancellationToken.None);

        await using (var verify = _fixture.CreateDbContext())
            (
                await verify
                    .Set<FundClassFee>()
                    .Where(fee => fee.ClassId == AmendedClass)
                    .Select(fee => fee.SetAside)
                    .ToListAsync()
            )
                .Should()
                .Equal(
                    FundClassFeeSetAside.ConflictingFilings,
                    FundClassFeeSetAside.ConflictingFilings
                );
        (await Newest(AmendedClass, Today)).Should().BeNull();

        List("2026q4_rr1.zip", Archive("2026-11"));
        await Sut().ImportPending(2, CancellationToken.None);

        (await Newest(AmendedClass, Today)).NetExpenses.Should().Be(0.0099m);
        (await Newest(AmendedClass, new DateOnly(2026, 5, 1))).NetExpenses.Should().Be(0.0131m);
    }

    [Fact]
    public async Task GetNewest_AFutureEffectiveSameDayFiling_DoesNotSuppressEarlierHistoricalFee()
    {
        // Filed on the day of the April prospectus, while still taking effect on 10 November.
        string SameFilingDay(string line) => line.Replace("\t20261109\t", "\t20260421\t");
        List("2026q2_rr1.zip", Archive("2026q2"));
        List("2026-11_rr1.zip", Archive("2026-11", SameFilingDay));
        await Sut().ImportPending(2, CancellationToken.None);

        await using (var verify = _fixture.CreateDbContext())
            (
                await verify
                    .Set<FundClassFee>()
                    .Where(fee => fee.ClassId == AmendedClass)
                    .OrderBy(fee => fee.AccessionNumber)
                    .Select(fee => fee.SetAside)
                    .ToListAsync()
            )
                .Should()
                .Equal((FundClassFeeSetAside?)null, FundClassFeeSetAside.ConflictingFilings);
        (await Newest(AmendedClass, new DateOnly(2026, 5, 1))).NetExpenses.Should().Be(0.0131m);
        (await Newest(AmendedClass, new DateOnly(2026, 11, 9))).NetExpenses.Should().Be(0.0131m);
        (await Newest(AmendedClass, Today)).Should().BeNull();

        List("2026q4_rr1.zip", Archive("2026-11"));
        await Sut().ImportPending(2, CancellationToken.None);

        (await Newest(AmendedClass, new DateOnly(2026, 5, 1))).NetExpenses.Should().Be(0.0131m);
        (await Newest(AmendedClass, Today)).NetExpenses.Should().Be(0.0099m);
    }

    [Fact]
    public async Task ImportPending_AClassNoHeaderLists_IsStoredOnlyUnderTheSeriesAlreadyKnownForIt()
    {
        await using (var seed = _fixture.CreateDbContext())
        {
            seed.Add(
                new FundClassFee
                {
                    ClassId = "C000212343",
                    SeriesId = "S000065632",
                    AccessionNumber = "0000000000-25-000001",
                    FormType = "485BPOS",
                    FilingDate = new DateOnly(2025, 7, 28),
                }
            );
            await seed.SaveChangesAsync();
        }
        List("2025q4_rr1.zip", Archive("2025q4"));

        await Sut().ImportPending(1, CancellationToken.None);

        await using var verify = _fixture.CreateDbContext();
        (
            await verify
                .Set<FundClassFee>()
                .Where(fee => fee.AccessionNumber == "0001193125-25-251777")
                .OrderBy(fee => fee.ClassId)
                .Select(fee => fee.ClassId)
                .ToListAsync()
        )
            .Should()
            .Equal("C000212343", "C000265930");
        (await verify.Set<ProspectusDataSetImport>().SingleAsync())
            .UnattributedCount.Should()
            .Be(1);
    }

    [Fact]
    public async Task ImportPending_AMissingArchive_WaitsADay_WithoutBlockingTheNext()
    {
        _catalog.Add("2026-10_rr1.zip");
        _edgar
            .DownloadStream(Folder + "2026-10_rr1.zip")
            .Returns(_ =>
                Task.FromException<Stream>(
                    new HttpRequestException("gone", null, HttpStatusCode.NotFound)
                )
            );
        List("2026-11_rr1.zip", Archive("2026-11"));

        await Sut().ImportPending(2, CancellationToken.None);
        await Sut().ImportPending(2, CancellationToken.None);

        await _edgar.Received(1).DownloadStream(Folder + "2026-10_rr1.zip");
        await using var verify = _fixture.CreateDbContext();
        var ledger = await verify
            .Set<ProspectusDataSetImport>()
            .ToDictionaryAsync(row => row.FileName);
        ledger["2026-10_rr1.zip"].LastFailure.Should().Be("gone");
        ledger["2026-10_rr1.zip"].ImportedAt.Should().BeNull();
        ledger["2026-11_rr1.zip"].ImportedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task ImportPending_ARecoveredEarlierArchive_BringsNewerUnattributedFeesOnline()
    {
        static string EarlierQuarterProof(string line) =>
            line.Replace("0001193125-25-251777", "0001193125-25-150000")
                .Replace("\t20251101\t", "\t20250801\t")
                .Replace("\t20251027\t", "\t20250728\t")
                .Replace("2025-11-01", "2025-08-01")
                .Replace("\tC000265930\tI2", "\tC000212343\tI")
                .Replace("\t0.0091\t", "\t0.0125\t")
                .Replace("\t-0.0135\t", "\t-0.0101\t");

        var q3Unavailable = true;
        var q3 = Archive("2025q4", EarlierQuarterProof);
        _catalog.Add("2025q3_rr1.zip");
        _edgar
            .DownloadStream(Folder + "2025q3_rr1.zip")
            .Returns(_ =>
                q3Unavailable
                    ? Task.FromException<Stream>(
                        new HttpRequestException("unavailable", null, HttpStatusCode.NotFound)
                    )
                    : Task.FromResult<Stream>(new MemoryStream(q3))
            );
        List("2025q4_rr1.zip", Archive("2025q4"));

        await Sut().ImportPending(2, CancellationToken.None);
        (await Newest("C000212343", Today)).Should().BeNull();

        _now = new DateTimeOffset(2026, 12, 24, 13, 0, 0, TimeSpan.Zero);
        q3Unavailable = false;

        (await Sut().ImportPending(2, CancellationToken.None)).Should().BeFalse();

        (await Newest("C000212343", Today)).NetExpenses.Should().Be(0.0091m);
        (await Newest("C000212343", new DateOnly(2025, 9, 1))).NetExpenses.Should().Be(0.0125m);
        await using var verify = _fixture.CreateDbContext();
        var q4Ledger = await verify
            .Set<ProspectusDataSetImport>()
            .SingleAsync(row => row.FileName == "2025q4_rr1.zip");
        q4Ledger.FeeCount.Should().Be(2);
        q4Ledger.UnattributedCount.Should().Be(1);
    }

    [Fact]
    public async Task ImportPending_AStalledDownloadBody_TimesOut_AndCleansUpItsTempFile()
    {
        var tempDir = Directory.CreateTempSubdirectory("prospectus-stall-");
        try
        {
            _catalog.Add("2026-11_rr1.zip");
            _edgar
                .DownloadStream(Folder + "2026-11_rr1.zip")
                .Returns(_ => Task.FromResult<Stream>(new StalledStream()));

            var sut = Sut(
                downloadTimeout: TimeSpan.FromMilliseconds(100),
                tempDirectory: tempDir.FullName
            );
            var act = () => sut.ImportPending(1, CancellationToken.None);

            await act.Should().ThrowAsync<TimeoutException>();
            Directory.GetFiles(tempDir.FullName).Should().BeEmpty();
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ImportPending_AnOversizedDownloadBody_IsRejected_AndCleansUpItsTempFile()
    {
        var tempDir = Directory.CreateTempSubdirectory("prospectus-size-");
        try
        {
            List("2026-10_rr1.zip", new byte[65_536]);
            List("2026-11_rr1.zip", Archive("2026-11"));

            var sut = Sut(maxArchiveBytes: 32_768, tempDirectory: tempDir.FullName);
            await sut.ImportPending(2, CancellationToken.None);

            Directory.GetFiles(tempDir.FullName).Should().BeEmpty();
            await using var verify = _fixture.CreateDbContext();
            var ledger = await verify
                .Set<ProspectusDataSetImport>()
                .ToDictionaryAsync(row => row.FileName);
            ledger["2026-10_rr1.zip"].ImportedAt.Should().BeNull();
            ledger["2026-10_rr1.zip"].LastFailure.Should().Contain("download limit");
            ledger["2026-11_rr1.zip"].ImportedAt.Should().NotBeNull();
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private async Task<FundClassFee> Newest(string classId, DateOnly asOf)
    {
        await using var context = _fixture.CreateDbContext();
        return await new FundClassFeeRepository(context)
            .GetNewest([classId], asOf)
            .SingleOrDefaultAsync();
    }

    private async Task<List<(string, string, decimal?, decimal?)>> Values()
    {
        await using var context = _fixture.CreateDbContext();
        return (await context.Set<FundClassFee>().ToListAsync())
            .Select(fee => (fee.AccessionNumber, fee.ClassId, fee.TotalExpenses, fee.NetExpenses))
            .ToList();
    }

    private void List(string file, byte[] archive)
    {
        _catalog.Add(file);
        _edgar
            .DownloadStream(Folder + file)
            .Returns(_ => Task.FromResult<Stream>(new MemoryStream(archive)));
    }

    private ProspectusDataSetImportService Sut(
        TimeSpan? downloadTimeout = null,
        long? maxArchiveBytes = null,
        string tempDirectory = null
    )
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory
            .CreateScope()
            .Returns(_ =>
            {
                var context = _fixture.CreateDbContext();
                _contexts.Add(context);
                var provider = Substitute.For<IServiceProvider>();
                provider.GetService(typeof(EquiblesFinancialDbContext)).Returns(context);
                var scope = Substitute.For<IServiceScope>();
                scope.ServiceProvider.Returns(provider);
                return scope;
            });
        return new ProspectusDataSetImportService(
            scopeFactory,
            _edgar,
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            _time,
            Substitute.For<ILogger<ProspectusDataSetImportService>>()
        )
        {
            DownloadTimeout =
                downloadTimeout ?? ProspectusDataSetImportService.DefaultDownloadTimeout,
            MaxArchiveBytes =
                maxArchiveBytes ?? ProspectusDataSetImportService.DefaultMaxArchiveBytes,
            TempDirectory = tempDirectory ?? Path.GetTempPath(),
        };
    }

    private sealed class StalledStream : Stream
    {
        private bool _sentFirstChunk;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            if (!_sentFirstChunk)
            {
                _sentFirstChunk = true;
                var count = Math.Min(1024, buffer.Length);
                buffer[..count].Span.Fill(0x50);
                return count;
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    private static byte[] Archive(string dataSet, Func<string, string> rewrite = null)
    {
        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var table in (string[])["sub", "scn", "num", "txt"])
            {
                var lines = File.ReadAllLines(
                    Path.Combine(
                        AppContext.BaseDirectory,
                        "TestAssets",
                        "Prospectus",
                        dataSet,
                        table + ".tsv"
                    )
                );
                using var writer = new StreamWriter(
                    archive.CreateEntry(table + ".tsv").Open(),
                    new UTF8Encoding(false)
                );
                foreach (var line in lines)
                    writer.Write((rewrite == null ? line : rewrite(line)) + "\n");
            }
        return zip.ToArray();
    }
}
