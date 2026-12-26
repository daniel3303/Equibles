using System.IO.Compression;
using System.Net;
using System.Text;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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
    private readonly Func<string, CancellationToken, Task<Stream>> _download = Substitute.For<
        Func<string, CancellationToken, Task<Stream>>
    >();
    private readonly HttpClient _http;
    private readonly SecEdgarClient _edgar;
    private readonly TimeProvider _time = Substitute.For<TimeProvider>();
    private readonly List<string> _catalog = [];
    private DateTimeOffset _now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    public ProspectusDataSetImportServiceTests(ParadeDbFixture fixture)
    {
        _fixture = fixture;
        _http = new HttpClient(new DownloadHandler(_download));
        _edgar = new SecEdgarClient(
            _http,
            Substitute.For<ILogger<SecEdgarClient>>(),
            new ConfigurationBuilder().Build()
        );
        _time.GetUtcNow().Returns(_ => _now);
        _download
            .Invoke(ProspectusDataSetCatalog.PageUrl, Arg.Any<CancellationToken>())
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
        _http.Dispose();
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

        await _download
            .Received(1)
            .Invoke(Folder + "2026-11_rr1.zip", Arg.Any<CancellationToken>());
        await _download.Received(1).Invoke(Folder + "2026q2_rr1.zip", Arg.Any<CancellationToken>());
        await _download
            .DidNotReceive()
            .Invoke(Folder + "2025q2_rr1.zip", Arg.Any<CancellationToken>());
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

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task ImportPending_AMissingArchive_WaitsADay_WithoutBlockingTheNext(
        HttpStatusCode status
    )
    {
        _catalog.Add("2026-10_rr1.zip");
        _download
            .Invoke(Folder + "2026-10_rr1.zip", Arg.Any<CancellationToken>())
            .Returns(_ =>
                Task.FromException<Stream>(new HttpRequestException("gone", null, status))
            );
        List("2026-11_rr1.zip", Archive("2026-11"));

        await Sut().ImportPending(2, CancellationToken.None);
        await Sut().ImportPending(2, CancellationToken.None);

        await _download
            .Received(1)
            .Invoke(Folder + "2026-10_rr1.zip", Arg.Any<CancellationToken>());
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
        _download
            .Invoke(Folder + "2025q3_rr1.zip", Arg.Any<CancellationToken>())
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
    public async Task ImportPending_CorruptArchive_DoesNotBlockTheNextArchive()
    {
        List("2026-10_rr1.zip", [0, 1, 2]);
        List("2026-11_rr1.zip", Archive("2026-11"));

        await Sut().ImportPending(2, CancellationToken.None);

        await using var verify = _fixture.CreateDbContext();
        var ledger = await verify
            .Set<ProspectusDataSetImport>()
            .ToDictionaryAsync(row => row.FileName);
        ledger["2026-10_rr1.zip"].LastFailure.Should().NotBeNullOrEmpty();
        ledger["2026-11_rr1.zip"].FeeCount.Should().Be(7);
    }

    [Fact]
    public async Task ImportPending_AnOverflowingFee_DoesNotBlockTheNextArchive()
    {
        List(
            "2026-10_rr1.zip",
            Archive("2026-11", line => line.Replace("\t0.0387\t", "\t10000\t"))
        );
        List("2026-11_rr1.zip", Archive("2026-11"));

        await Sut().ImportPending(2, CancellationToken.None);

        await using var verify = _fixture.CreateDbContext();
        var ledger = await verify
            .Set<ProspectusDataSetImport>()
            .ToDictionaryAsync(row => row.FileName);
        ledger["2026-10_rr1.zip"].LastFailure.Should().Contain("10000");
        ledger["2026-11_rr1.zip"].FeeCount.Should().Be(7);
    }

    [Fact]
    public async Task ImportPending_AStalledOldestArchive_WaitsADayAndLetsTheNextImport()
    {
        var tempDir = Directory.CreateTempSubdirectory("prospectus-stall-");
        try
        {
            var stalled = new InterruptedStream();
            var recovered = false;
            Offer(
                "2026-10_rr1.zip",
                () => recovered ? new MemoryStream(Archive("2026-10")) : stalled
            );
            List("2026-11_rr1.zip", Archive("2026-11"));

            var sut = Sut(
                downloadTimeout: TimeSpan.FromMilliseconds(250),
                tempDirectory: tempDir.FullName
            );
            await sut.ImportPending(2, CancellationToken.None);

            await using var verify = _fixture.CreateDbContext();
            var ledger = await verify
                .Set<ProspectusDataSetImport>()
                .ToDictionaryAsync(row => row.FileName);
            ledger["2026-10_rr1.zip"].LastFailure.Should().Contain("timed out");
            ledger["2026-11_rr1.zip"].FeeCount.Should().Be(7);
            stalled.CanRead.Should().BeFalse();
            recovered = true;
            _now = _now.AddHours(23);
            await sut.ImportPending(2, CancellationToken.None);
            await _download
                .Received(1)
                .Invoke(Folder + "2026-10_rr1.zip", Arg.Any<CancellationToken>());
            _now = _now.AddHours(1);
            await sut.ImportPending(2, CancellationToken.None);
            await verify.Entry(ledger["2026-10_rr1.zip"]).ReloadAsync();
            ledger["2026-10_rr1.zip"].LastFailure.Should().BeNull();
            ledger["2026-10_rr1.zip"].ImportedAt.Should().NotBeNull();
            Directory.GetFiles(tempDir.FullName).Should().BeEmpty();
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ImportPending_TwoTransferFailures_LeavesSecondDueForNextCycle()
    {
        Offer("2026q2_rr1.zip", () => new InterruptedStream(new IOException("reset")));
        Offer(
            "2026-10_rr1.zip",
            () => throw new TaskCanceledException("request", new TimeoutException())
        );
        List("2026-11_rr1.zip", Archive("2026-11"));
        var sut = Sut();

        var first = () => sut.ImportPending(3, CancellationToken.None);
        await first.Should().ThrowAsync<TimeoutException>();
        await using var verify = _fixture.CreateDbContext();
        var rows = verify.Set<ProspectusDataSetImport>().AsNoTracking();
        (await rows.SingleAsync()).LastFailure.Should().Contain("reset");
        await _download
            .DidNotReceive()
            .Invoke(Folder + "2026-11_rr1.zip", Arg.Any<CancellationToken>());

        (await sut.ImportPending(2, CancellationToken.None)).Should().BeFalse();
        await _download.Received(1).Invoke(Folder + "2026q2_rr1.zip", Arg.Any<CancellationToken>());
        var ledger = await rows.ToDictionaryAsync(row => row.FileName);
        ledger["2026-10_rr1.zip"].LastFailure.Should().Contain("timed out");
        ledger["2026-11_rr1.zip"].FeeCount.Should().Be(7);
    }

    [Fact]
    public async Task ImportPending_SuccessBetweenTransferFailures_DefersBothFailures()
    {
        Offer(
            "2026q2_rr1.zip",
            () =>
                throw new HttpRequestException("exhausted", null, HttpStatusCode.ServiceUnavailable)
        );
        List("2026-10_rr1.zip", Archive("2026-10"));
        Offer("2026-11_rr1.zip", () => new InterruptedStream(new IOException("reset")));

        await Sut().ImportPending(3, CancellationToken.None);

        await using var verify = _fixture.CreateDbContext();
        var ledger = await verify
            .Set<ProspectusDataSetImport>()
            .ToDictionaryAsync(row => row.FileName);
        ledger["2026q2_rr1.zip"].LastFailure.Should().Be("exhausted");
        ledger["2026-10_rr1.zip"].ImportedAt.Should().NotBeNull();
        ledger["2026-11_rr1.zip"].LastFailure.Should().Contain("reset");
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(null)]
    public async Task ImportPending_ThrottleOrConnectivityFailure_PropagatesWithoutDeferral(
        HttpStatusCode? status
    )
    {
        Offer("2026-10_rr1.zip", () => throw new HttpRequestException("unavailable", null, status));
        List("2026-11_rr1.zip", Archive("2026-11"));

        var act = () => Sut().ImportPending(2, CancellationToken.None);
        (await act.Should().ThrowAsync<HttpRequestException>())
            .Which.StatusCode.Should()
            .Be(status);
        await AssertEmptyLedger();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportPending_SlowHeaders_DoNotConsumeBodyDeadline(bool catalog)
    {
        var file = "2026-11_rr1.zip";
        List(file, Archive("2026-11"));
        var body = catalog
            ? Encoding.UTF8.GetBytes($"<a href='{Folder}{file}'>x</a>")
            : Archive("2026-11");
        _download
            .Invoke(
                catalog ? ProspectusDataSetCatalog.PageUrl : Folder + file,
                Arg.Any<CancellationToken>()
            )
            .Returns(call => SlowHeaders(call.Arg<CancellationToken>()));

        async Task<Stream> SlowHeaders(CancellationToken token)
        {
            await Task.Delay(350, token);
            return new MemoryStream(body);
        }

        await Sut(downloadTimeout: TimeSpan.FromMilliseconds(200))
            .ImportPending(1, CancellationToken.None);

        await using var verify = _fixture.CreateDbContext();
        (await verify.Set<ProspectusDataSetImport>().SingleAsync()).FeeCount.Should().Be(7);
    }

    [Theory]
    [InlineData("stall", typeof(TimeoutException))]
    [InlineData("reset", typeof(IOException))]
    [InlineData("oversize", typeof(InvalidDataException))]
    [InlineData("empty", typeof(InvalidDataException))]
    [InlineData("timeout", typeof(TimeoutException))]
    [InlineData("server", typeof(HttpRequestException))]
    public async Task ImportPending_CatalogFailure_PropagatesWithoutDeferral(
        string failure,
        Type expected
    )
    {
        _download
            .Invoke(ProspectusDataSetCatalog.PageUrl, Arg.Any<CancellationToken>())
            .Returns(_ =>
                Task.FromResult<Stream>(
                    failure switch
                    {
                        "stall" => new InterruptedStream(),
                        "reset" => new InterruptedStream(new IOException("reset")),
                        "oversize" => new MemoryStream(
                            new byte[ProspectusDataSetImportService.DefaultMaxCatalogBytes + 1]
                        ),
                        "empty" => new MemoryStream(),
                        "timeout" => throw new TaskCanceledException(
                            "request",
                            new TimeoutException()
                        ),
                        _ => throw new HttpRequestException(
                            "exhausted",
                            null,
                            HttpStatusCode.BadGateway
                        ),
                    }
                )
            );

        var act = () =>
            Sut(downloadTimeout: TimeSpan.FromMilliseconds(200))
                .ImportPending(1, CancellationToken.None);
        (await Record.ExceptionAsync(act)).Should().BeAssignableTo(expected);
        await AssertEmptyLedger();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportPending_StopDuringRead_WinsOverTransferFailure(bool host)
    {
        using var stop = new CancellationTokenSource();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(host ? stop.Token : CancellationToken.None);
        var body = new InterruptedStream(new IOException("reset"), stop.Cancel);
        Offer("2026-10_rr1.zip", () => body);

        var act = () =>
            Sut(lifetime: lifetime).ImportPending(1, host ? CancellationToken.None : stop.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
        body.CanRead.Should().BeFalse();
        await AssertEmptyLedger();
    }

    [Fact]
    public async Task ImportPending_OrdinaryCancellation_DoesNotBecomeATimeout()
    {
        Offer("2026-10_rr1.zip", () => throw new TaskCanceledException());
        var act = () => Sut().ImportPending(1, CancellationToken.None);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await AssertEmptyLedger();
    }

    [Fact]
    public async Task ImportPending_UnavailableTempDirectory_DoesNotDeferArchive()
    {
        List("2026-11_rr1.zip", Archive("2026-11"));
        var sut = Sut(tempDirectory: Path.Join(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        var act = () => sut.ImportPending(1, CancellationToken.None);

        await act.Should().ThrowAsync<DirectoryNotFoundException>();
        await AssertEmptyLedger();
    }

    [Fact]
    public async Task CopyBounded_DestinationWriteFails_PropagatesTheOriginalError()
    {
        using var source = new MemoryStream([1]);
        using var destination = Substitute.For<Stream>();
        var diskError = new IOException("disk full");
        destination
            .WriteAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromException(diskError));

        var act = () =>
            Sut().CopyBounded(source, destination, 10, "archive", CancellationToken.None);
        (await act.Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(diskError);
    }

    [Fact]
    public async Task ImportPending_DatabaseFailure_DoesNotDeferArchive()
    {
        List("2026-11_rr1.zip", Archive("2026-11"));
        var sut = Sut(configure: context =>
            context.SavingChanges += (_, _) =>
            {
                if (context.ChangeTracker.Entries<FundClassFee>().Any())
                    throw new InvalidDataException("store failure");
            }
        );

        var act = () => sut.ImportPending(1, CancellationToken.None);
        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("store failure");
        await AssertEmptyLedger();
    }

    private async Task AssertEmptyLedger()
    {
        await using var verify = _fixture.CreateDbContext();
        (await verify.Set<ProspectusDataSetImport>().CountAsync()).Should().Be(0);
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

    private void List(string file, byte[] archive) => Offer(file, () => new MemoryStream(archive));

    private void Offer(string file, Func<Stream> open)
    {
        _catalog.Add(file);
        _download
            .Invoke(Folder + file, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(open()));
    }

    private ProspectusDataSetImportService Sut(
        TimeSpan? downloadTimeout = null,
        long? maxArchiveBytes = null,
        string tempDirectory = null,
        IHostApplicationLifetime lifetime = null,
        Action<EquiblesFinancialDbContext> configure = null
    )
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory
            .CreateScope()
            .Returns(_ =>
            {
                var context = _fixture.CreateDbContext();
                configure?.Invoke(context);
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
            Substitute.For<ILogger<ProspectusDataSetImportService>>(),
            lifetime
        )
        {
            DownloadTimeout =
                downloadTimeout ?? ProspectusDataSetImportService.DefaultDownloadTimeout,
            MaxArchiveBytes =
                maxArchiveBytes ?? ProspectusDataSetImportService.DefaultMaxArchiveBytes,
            TempDirectory = tempDirectory ?? Path.GetTempPath(),
        };
    }

    private sealed class DownloadHandler(Func<string, CancellationToken, Task<Stream>> download)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var stream = await download(request.RequestUri.AbsoluteUri, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(stream),
            };
        }
    }

    private sealed class InterruptedStream(Exception failure = null, Action interrupt = null)
        : MemoryStream(new byte[1024])
    {
        private readonly TaskCompletionSource<int> _pending = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            if (Position == 0)
                return base.ReadAsync(buffer, cancellationToken);

            interrupt?.Invoke();
            // The outstanding read deliberately ignores cancellation until disposal.
            return failure == null
                ? new ValueTask<int>(_pending.Task)
                : ValueTask.FromException<int>(failure);
        }

        protected override void Dispose(bool disposing)
        {
            _pending.TrySetResult(0);
            base.Dispose(disposing);
        }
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
