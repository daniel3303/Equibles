using System.Security.Cryptography;
using System.Text.Json;
using Equibles.DelayedTrades.BusinessLogic.Import;
using Equibles.Integrations.DelayedTrades;
using Equibles.Integrations.Euronext.DelayedTrades;

namespace Equibles.UnitTests.DelayedTrades;

/// <summary>
/// Contract: closing-session snapshots live under an isolated subtree of the part cache, preserve primary and
/// companion metadata and bytes verified by SHA-256, never let a partial snapshot overwrite a whole one, reject
/// unsafe path tokens or tampered bytes, and prune expired directories cleanly.
/// </summary>
public class DelayedTradeSessionFileStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"closing-session-store-test-{Guid.NewGuid():N}"
    );

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static DelayedTradeFile ServedFile(
        byte[] content,
        string url =
            "https://marketdata.euronext.com/data-reporting-service/trades-file/download/EQUITIES/CURRENT_TRADING_DAY/AMS",
        DelayedTradeWindow window = DelayedTradeWindow.CurrentSession,
        DateTime? fetchedAt = null
    ) =>
        new(
            EuronextDelayedTradeTerms.SourceKey,
            "AMS",
            window,
            DelayedTradeFetchOutcome.Served,
            url,
            EuronextDelayedTradeTerms.TermsUrl,
            Convert.ToHexStringLower(SHA256.HashData(content)),
            content.Length,
            fetchedAt ?? new DateTime(2026, 12, 8, 17, 5, 0, DateTimeKind.Utc),
            content
        );

    [Fact]
    public void KeepAndRead_PreservesPrimaryAndOrderedCompanionMetadataAndBytes()
    {
        var store = new DelayedTradeSessionFileStore(_root);
        var day = new DateOnly(2026, 12, 8);
        byte[] equitiesBytes = [1, 2, 3, 4, 5];
        byte[] fundsBytes = [9, 8, 7, 6];
        var fetchedAt = new DateTime(2026, 12, 8, 17, 10, 30, DateTimeKind.Utc);
        var fundsUrl =
            "https://marketdata.euronext.com/data-reporting-service/trades-file/download/ETFS_FUNDS/CURRENT_TRADING_DAY/AMS";
        var missingUrl =
            "https://marketdata.euronext.com/data-reporting-service/trades-file/download/ETFS_FUNDS/CURRENT_TRADING_DAY/AMS2";

        var primary = ServedFile(equitiesBytes, fetchedAt: fetchedAt) with
        {
            Companions =
            [
                ServedFile(fundsBytes, url: fundsUrl, fetchedAt: fetchedAt),
                new DelayedTradeFile(
                    EuronextDelayedTradeTerms.SourceKey,
                    "AMS",
                    DelayedTradeWindow.CurrentSession,
                    DelayedTradeFetchOutcome.NoSession,
                    missingUrl,
                    EuronextDelayedTradeTerms.TermsUrl,
                    null,
                    0,
                    fetchedAt,
                    null
                ),
            ],
        };

        store
            .Keep("euronext-amsterdam", day, primary, isWhole: true, unreadCount: 0)
            .Should()
            .BeTrue();

        var kept = store.Read("euronext-amsterdam", day);
        kept.Should().NotBeNull();
        kept.SessionDate.Should().Be(day);
        kept.IsWhole.Should().BeTrue();
        kept.UnreadCount.Should().Be(0);
        kept.File.SourceKey.Should().Be(primary.SourceKey);
        kept.File.LocationCode.Should().Be(primary.LocationCode);
        kept.File.Window.Should().Be(DelayedTradeWindow.CurrentSession);
        kept.File.Outcome.Should().Be(DelayedTradeFetchOutcome.Served);
        kept.File.SourceUrl.Should().Be(primary.SourceUrl);
        kept.File.TermsUrl.Should().Be(primary.TermsUrl);
        kept.File.Sha256.Should().Be(primary.Sha256);
        kept.File.Bytes.Should().Be(equitiesBytes.Length);
        kept.File.FetchedAtUtc.Should().Be(fetchedAt);
        kept.File.Content.Should().Equal(equitiesBytes);

        kept.File.Companions.Should().HaveCount(2);
        kept.File.Companions[0].SourceUrl.Should().Be(fundsUrl);
        kept.File.Companions[0].Outcome.Should().Be(DelayedTradeFetchOutcome.Served);
        kept.File.Companions[0].Content.Should().Equal(fundsBytes);
        kept.File.Companions[0].Sha256.Should().Be(primary.Companions[0].Sha256);
        kept.File.Companions[1].SourceUrl.Should().Be(missingUrl);
        kept.File.Companions[1].Outcome.Should().Be(DelayedTradeFetchOutcome.NoSession);
        kept.File.Companions[1].Content.Should().BeNull();
    }

    [Fact]
    public void Subtree_IsIsolatedFromPartCacheAndItsPruning()
    {
        var partCache = new DelayedTradePartCache(_root);
        var sessionStore = new DelayedTradeSessionFileStore(_root);
        var day = new DateOnly(2026, 12, 8);
        var part = new DelayedTradePart(
            "DETR-posttrade-2026-12-08T10_00.json.gz",
            day,
            new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc),
            "https://example.com/part"
        );
        partCache.Keep("xetra", part, [1, 2, 3]);
        sessionStore.Keep(
            "euronext-lisbon",
            day,
            ServedFile([4, 5, 6]),
            isWhole: true,
            unreadCount: 0
        );

        // Pruning part cache for every market leaves closing-sessions untouched, and vice versa.
        partCache.Prune("xetra", []);
        sessionStore.Prune("euronext-lisbon", day.AddDays(1));

        partCache.Read("xetra", part).Should().BeNull();
        sessionStore.Read("euronext-lisbon", day).Should().BeNull();

        partCache.Keep("xetra", part, [1, 2, 3]);
        sessionStore.Keep("xetra", day, ServedFile([4, 5, 6]), isWhole: true, unreadCount: 0);
        partCache.Prune("xetra", []);

        sessionStore
            .Read("xetra", day)
            .Should()
            .NotBeNull("part-cache pruning never touches closing-sessions/<market>/");
    }

    [Fact]
    public void Keep_NeverOverwritesAWholeSnapshotWithAPartialOne_ButReplacesWholeWithNewerWhole()
    {
        var store = new DelayedTradeSessionFileStore(_root);
        var day = new DateOnly(2026, 12, 8);
        var firstWhole = ServedFile([1, 2, 3]);
        var partial = ServedFile([7, 8, 9]) with
        {
            Companions =
            [
                new DelayedTradeFile(
                    EuronextDelayedTradeTerms.SourceKey,
                    "AMS",
                    DelayedTradeWindow.CurrentSession,
                    DelayedTradeFetchOutcome.Unreadable,
                    "https://example.com/funds",
                    EuronextDelayedTradeTerms.TermsUrl,
                    null,
                    0,
                    firstWhole.FetchedAtUtc.AddMinutes(15),
                    null
                ),
            ],
        };
        var newerWhole = ServedFile([4, 5, 6, 7]);

        store
            .Keep("euronext-amsterdam", day, firstWhole, isWhole: true, unreadCount: 0)
            .Should()
            .BeTrue();
        store
            .Keep("euronext-amsterdam", day, partial, isWhole: false, unreadCount: 1)
            .Should()
            .BeFalse();

        var afterPartial = store.Read("euronext-amsterdam", day);
        afterPartial.Should().NotBeNull();
        afterPartial.IsWhole.Should().BeTrue();
        afterPartial.File.Content.Should().Equal([1, 2, 3]);

        store
            .Keep("euronext-amsterdam", day, newerWhole, isWhole: true, unreadCount: 0)
            .Should()
            .BeTrue();
        var afterNewerWhole = store.Read("euronext-amsterdam", day);
        afterNewerWhole.Should().NotBeNull();
        afterNewerWhole.IsWhole.Should().BeTrue();
        afterNewerWhole.File.Content.Should().Equal([4, 5, 6, 7]);
    }

    [Fact]
    public void Read_RejectsTamperedBytesMissingMemberOrTamperedManifest()
    {
        var store = new DelayedTradeSessionFileStore(_root);
        var day = new DateOnly(2026, 12, 8);
        var file = ServedFile([1, 2, 3, 4]) with
        {
            Companions = [ServedFile([5, 6, 7], url: "https://example.com/funds")],
        };
        store.Keep("euronext-amsterdam", day, file, isWhole: true, unreadCount: 0);

        var sessionDir = Path.Combine(_root, "closing-sessions", "euronext-amsterdam", "20261208");
        var companionPath = Path.Combine(sessionDir, file.Companions[0].Sha256);

        // Tamper companion bytes: same length, wrong SHA-256.
        File.WriteAllBytes(companionPath, [5, 6, 9]);
        store.Read("euronext-amsterdam", day).Should().BeNull();

        // Missing companion file.
        File.Delete(companionPath);
        store.Read("euronext-amsterdam", day).Should().BeNull();

        // Rewrite clean, then tamper manifest with path-traversal SHA-256 token.
        store.Keep("euronext-amsterdam", day, file, isWhole: true, unreadCount: 0);
        var manifestPath = Path.Combine(sessionDir, "session.json");
        var json = File.ReadAllText(manifestPath).Replace(file.Sha256, "../escape");
        File.WriteAllText(manifestPath, json);
        store.Read("euronext-amsterdam", day).Should().BeNull();

        // Corrupt JSON manifest.
        File.WriteAllText(manifestPath, "{not valid json");
        store.Read("euronext-amsterdam", day).Should().BeNull();
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../escape")]
    [InlineData("a/b")]
    [InlineData(@"a\b")]
    [InlineData("")]
    public void UnsafeMarketToken_IsRefused(string marketCode)
    {
        var store = new DelayedTradeSessionFileStore(_root);
        var day = new DateOnly(2026, 12, 8);

        var keep = () =>
            store.Keep(marketCode, day, ServedFile([1]), isWhole: true, unreadCount: 0);
        var read = () => store.Read(marketCode, day);
        var prune = () => store.Prune(marketCode, day);

        keep.Should().Throw<ArgumentException>();
        read.Should().Throw<ArgumentException>();
        prune.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Prune_RemovesOlderDirectoriesAndReturnsTheirDatesOldestFirst()
    {
        var store = new DelayedTradeSessionFileStore(_root);
        var old1 = new DateOnly(2026, 12, 1);
        var old2 = new DateOnly(2026, 12, 3);
        var boundary = new DateOnly(2026, 12, 5);
        var newer = new DateOnly(2026, 12, 8);

        foreach (var day in new[] { old2, newer, old1, boundary })
            store.Keep("euronext-lisbon", day, ServedFile([1, 2]), isWhole: true, unreadCount: 0);

        var pruned = store.Prune("euronext-lisbon", boundary);

        pruned.Should().Equal(old1, old2);
        store.Read("euronext-lisbon", old1).Should().BeNull();
        store.Read("euronext-lisbon", old2).Should().BeNull();
        store.Read("euronext-lisbon", boundary).Should().NotBeNull();
        store.Read("euronext-lisbon", newer).Should().NotBeNull();
    }

    [Fact]
    public void Keep_RepairsCorruptMemberFileOnDiskWhenRecaptured()
    {
        var store = new DelayedTradeSessionFileStore(_root);
        var day = new DateOnly(2026, 12, 8);
        byte[] validBytes = [1, 2, 3, 4, 5];
        var file = ServedFile(validBytes);

        store
            .Keep("euronext-amsterdam", day, file, isWhole: true, unreadCount: 0)
            .Should()
            .BeTrue();
        var sessionDir = Path.Combine(_root, "closing-sessions", "euronext-amsterdam", "20261208");
        var memberPath = Path.Combine(sessionDir, file.Sha256);

        // Corrupt existing member bytes on disk: Read must reject it.
        File.WriteAllBytes(memberPath, [9, 9, 9, 9, 9]);
        store.Read("euronext-amsterdam", day).Should().BeNull();

        // Recapturing valid bytes with the same SHA-256 overwrites the corrupt member file and restores readability.
        store
            .Keep("euronext-amsterdam", day, file, isWhole: true, unreadCount: 0)
            .Should()
            .BeTrue();
        var recovered = store.Read("euronext-amsterdam", day);
        recovered.Should().NotBeNull();
        recovered.File.Content.Should().Equal(validBytes);
    }

    [Fact]
    public async Task Keep_ConcurrentWholeAndPartialWriters_NeverLetPartialClobberWhole()
    {
        var store = new DelayedTradeSessionFileStore(_root);
        var day = new DateOnly(2026, 12, 8);
        var wholeFile = ServedFile([10, 20, 30, 40]);
        var partialFile = ServedFile([99, 98, 97]) with
        {
            Companions =
            [
                new DelayedTradeFile(
                    EuronextDelayedTradeTerms.SourceKey,
                    "AMS",
                    DelayedTradeWindow.CurrentSession,
                    DelayedTradeFetchOutcome.Unreadable,
                    "https://example.com/funds",
                    EuronextDelayedTradeTerms.TermsUrl,
                    null,
                    0,
                    wholeFile.FetchedAtUtc,
                    null
                ),
            ],
        };

        // Run repeated concurrent races between whole and partial writers; once a whole snapshot lands,
        // the final state must ALWAYS be whole and valid.
        for (var round = 0; round < 10; round++)
        {
            var roundDay = day.AddDays(round);
            var tasks = Enumerable
                .Range(0, 6)
                .Select(i =>
                    Task.Run(() =>
                        i % 2 == 0
                            ? store.Keep(
                                "euronext-amsterdam",
                                roundDay,
                                wholeFile,
                                isWhole: true,
                                unreadCount: 0
                            )
                            : store.Keep(
                                "euronext-amsterdam",
                                roundDay,
                                partialFile,
                                isWhole: false,
                                unreadCount: 1
                            )
                    )
                );
            await Task.WhenAll(tasks);

            var kept = store.Read("euronext-amsterdam", roundDay);
            kept.Should().NotBeNull();
            kept.IsWhole.Should().BeTrue($"round {round}: partial writer must never clobber whole");
            kept.File.Content.Should().Equal([10, 20, 30, 40]);
        }
    }

    private const string FundsUrl =
        "https://marketdata.euronext.com/data-reporting-service/trades-file/download/ETFS_FUNDS/CURRENT_TRADING_DAY/AMS";

    [Theory]
    [InlineData(16, 25, true)] // the same prints again
    [InlineData(17, 0, true)] // a later funds print
    [InlineData(12, 0, false)] // the funds file is an older copy, the equities file is not
    [InlineData(null, 0, false)] // the funds file is gone, and nothing marked the session partial
    public void Keep_NeverReplacesAWholeSnapshotWithAnOlderCopyOfIt(
        int? fundsHour,
        int fundsMinute,
        bool expected
    )
    {
        var store = new DelayedTradeSessionFileStore(_root);
        var day = new DateOnly(2026, 12, 8);
        DateTime At(int hour, int minute) =>
            day.ToDateTime(new TimeOnly(hour, minute), DateTimeKind.Utc);
        DelayedTradeFile File(byte seed, bool funds = true) =>
            ServedFile([seed]) with
            {
                Companions = funds ? [ServedFile([seed, seed], url: FundsUrl)] : [],
            };
        var equitiesUrl = ServedFile([1]).SourceUrl;
        store.Keep(
            "euronext-amsterdam",
            day,
            File(1),
            isWhole: true,
            unreadCount: 0,
            new Dictionary<string, DateTime>
            {
                [equitiesUrl] = At(15, 30),
                [FundsUrl] = At(16, 25),
            }
        );

        var prints = new Dictionary<string, DateTime> { [equitiesUrl] = At(15, 45) };
        if (fundsHour != null)
            prints[FundsUrl] = At(fundsHour.Value, fundsMinute);
        store
            .Keep(
                "euronext-amsterdam",
                day,
                File(2, funds: fundsHour != null),
                isWhole: true,
                unreadCount: 0,
                prints
            )
            .Should()
            .Be(expected);

        store
            .Read("euronext-amsterdam", day)
            .File.Content.Should()
            .Equal(expected ? (byte)2 : (byte)1);
    }

    [Fact]
    public void Keep_RefreshedManyTimes_HoldsTwoCopiesAtMost()
    {
        var store = new DelayedTradeSessionFileStore(_root);
        var day = new DateOnly(2026, 12, 8);
        for (byte version = 1; version <= 5; version++)
            store.Keep(
                "euronext-amsterdam",
                day,
                ServedFile([version]),
                isWhole: true,
                unreadCount: 0
            );

        store.Read("euronext-amsterdam", day).File.Content.Should().Equal((byte)5);
        Directory
            .GetFiles(_root, "*", SearchOption.AllDirectories)
            .Where(path => Path.GetFileName(path).Length == 64)
            .Should()
            .HaveCount(2);
    }
}
