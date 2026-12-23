using System.Net;
using System.Security.Cryptography;
using Equibles.Integrations.DelayedTrades;
using Equibles.Integrations.Xetra.DelayedTrades;

namespace Equibles.UnitTests.DelayedTrades;

/// <summary>
/// Contract: the listing names every minute part of the sessions the service holds and nothing else; a part's
/// download follows the service's redirect only to its storage host and only for the part asked for, asks the
/// service again when the signature expired, reads a 404 as a part the service no longer holds, pauses every
/// caller until the minute turns on a 429, and a session spools to disk as its parts back to back.
/// </summary>
public class XetraDelayedTradeSourceTests
{
    private static readonly DateTime Now = new(2026, 12, 8, 22, 40, 0, DateTimeKind.Utc);

    private static (
        XetraDelayedTradeSource Source,
        XetraServiceHandler Handler,
        RecordingRateLimiter Limiter
    ) Build(byte[] listing = null, Func<string, byte[]> part = null)
    {
        var handler = new XetraServiceHandler(
            listing ?? XetraFixture.Bytes(XetraFixture.Listing),
            part ?? XetraFixture.Excerpt
        );
        var limiter = new RecordingRateLimiter();
        return (
            new XetraDelayedTradeSource(new HttpClient(handler), limiter, new FixedClock(Now)),
            handler,
            limiter
        );
    }

    private static DelayedTradePart Part(string name) =>
        XetraDelayedTradeSource
            .ReadListing(XetraFixture.ListingOf(listed => listed == name), "DETR")
            .Single();

    [Fact]
    public void TheRecordedListing_NamesEveryMinutePartOfBothSessions()
    {
        var parts = XetraDelayedTradeSource.ReadListing(
            XetraFixture.Bytes(XetraFixture.Listing),
            "DETR"
        );

        parts.Should().HaveCount(2 * 1321, "the two daily files are not parts");
        parts.Should().BeInAscendingOrder(part => part.MinuteUtc);
        parts
            .GroupBy(part => part.Day)
            .Select(group => (group.Key, group.Count()))
            .Should()
            .Equal((new DateOnly(2026, 12, 7), 1321), (new DateOnly(2026, 12, 8), 1321));
        var first = parts[0];
        first.Name.Should().Be("DETR-posttrade-2026-12-07T00_00.json.gz");
        first.MinuteUtc.Should().Be(new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc));
        first.MinuteUtc.Kind.Should().Be(DateTimeKind.Utc);
        first
            .SourceUrl.Should()
            .Be(
                "https://mfs.deutsche-boerse.com/api/download/DETR-posttrade-2026-12-07T00_00.json.gz"
            );
        parts[^1].MinuteUtc.Should().Be(new DateTime(2026, 12, 8, 22, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void AListingOfAnotherPrefix_ChangedShape()
    {
        var act = () =>
            XetraDelayedTradeSource.ReadListing(XetraFixture.Bytes(XetraFixture.Listing), "DFRA");

        act.Should().Throw<InvalidDataException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData("detr")]
    [InlineData("DETR/../X")]
    public void ALocation_IsAShortUpperCaseToken(string location)
    {
        var act = () => XetraDelayedTradeSource.ListingUrl(location);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task ListParts_ReadsTheServicesListing()
    {
        var (source, handler, limiter) = Build();

        var parts = await source.ListParts("DETR", CancellationToken.None);

        parts.Should().HaveCount(2642);
        handler
            .Requests.Should()
            .Equal(new Uri("https://mfs.deutsche-boerse.com/api/DETR-posttrade"));
        limiter.Waits.Should().Be(1);
    }

    [Fact]
    public async Task APart_FollowsTheRedirectToStorage_AndCarriesItsHash()
    {
        var name = "DETR-posttrade-2026-12-07T08_00.json.gz";
        var (source, handler, limiter) = Build();

        var file = await source.FetchPart("DETR", Part(name), CancellationToken.None);

        var bytes = XetraFixture.Excerpt(name);
        file.Outcome.Should().Be(DelayedTradeFetchOutcome.Served);
        file.Content.Should().Equal(bytes);
        file.Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(bytes)));
        file.Bytes.Should().Be(bytes.Length);
        file.SourceUrl.Should().Be(XetraDelayedTradeSource.PartUrl(name).ToString());
        file.TermsUrl.Should().Be(XetraDelayedTradeTerms.TermsUrl);
        file.Window.Should().Be(DelayedTradeWindow.CurrentSession);
        file.FetchedAtUtc.Should().Be(Now);
        handler.Requests.Should().HaveCount(2);
        limiter.Waits.Should().Be(1, "the storage host is another host and is not paced");
        source.Parse(file, new DelayedTradeParseCounters()).Should().HaveCount(94);
    }

    [Fact]
    public async Task AnExpiredSignature_AsksTheServiceAgain()
    {
        var name = "DETR-posttrade-2026-12-07T08_01.json.gz";
        var (source, handler, _) = Build();
        handler.StorageFailures[name] = new Queue<HttpStatusCode>([HttpStatusCode.BadRequest]);

        var file = await source.FetchPart("DETR", Part(name), CancellationToken.None);

        file.Outcome.Should().Be(DelayedTradeFetchOutcome.Served);
        handler.ServiceRequests.Should().Be(2);
        handler.DownloadsOf(name).Should().Be(2);
    }

    [Fact]
    public async Task AStorageThatKeepsRefusing_Throws()
    {
        var name = "DETR-posttrade-2026-12-07T08_01.json.gz";
        var (source, handler, _) = Build();
        handler.StorageFailures[name] = new Queue<HttpStatusCode>(
            Enumerable.Repeat(HttpStatusCode.Forbidden, 10)
        );

        var act = () => source.FetchPart("DETR", Part(name), CancellationToken.None);

        await act.Should().ThrowAsync<HttpRequestException>();
        handler.ServiceRequests.Should().Be(4);
    }

    [Theory]
    [InlineData("http://storage.googleapis.com/b/DETR-posttrade-2026-12-07T08_02.json.gz")]
    [InlineData("https://storage.example.com/b/DETR-posttrade-2026-12-07T08_02.json.gz")]
    [InlineData("https://storage.googleapis.com/b/DETR-posttrade-2026-12-07T08_03.json.gz")]
    [InlineData("https://storage.googleapis.com:8443/b/DETR-posttrade-2026-12-07T08_02.json.gz")]
    public async Task ARedirectAnywhereButThePartOnStorage_IsRefused(string location)
    {
        var name = "DETR-posttrade-2026-12-07T08_02.json.gz";
        var (source, handler, _) = Build();
        handler.RedirectOf = _ => new Uri(location);

        var act = () => source.FetchPart("DETR", Part(name), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*storage origin*");
        handler.Requests.Should().ContainSingle("nothing off the storage origin is fetched");
    }

    [Fact]
    public async Task APartTheServiceNoLongerHolds_IsNoSession()
    {
        var name = "DETR-posttrade-2026-12-07T08_02.json.gz";
        var (source, handler, _) = Build();
        handler.Missing.Add(name);

        var file = await source.FetchPart("DETR", Part(name), CancellationToken.None);

        file.Outcome.Should().Be(DelayedTradeFetchOutcome.NoSession);
        file.Content.Should().BeNull();
        file.SourceUrl.Should().Be(XetraDelayedTradeSource.PartUrl(name).ToString());
        source.Parse(file, new DelayedTradeParseCounters()).Should().BeEmpty();
    }

    [Fact]
    public async Task AThrottle_PausesUntilTheMinuteTurns_ThenRetries()
    {
        var (source, handler, limiter) = Build();
        handler.ListingFailures.Enqueue(HttpStatusCode.TooManyRequests);

        var parts = await source.ListParts("DETR", CancellationToken.None);

        parts.Should().NotBeEmpty();
        handler.ServiceRequests.Should().Be(2);
        // 22:40:00 exactly: the pause runs to 22:41:00 plus two seconds of slack.
        limiter.Pauses.Should().Equal(TimeSpan.FromSeconds(62));
    }

    [Fact]
    public async Task AListingThatKeepsFailing_Throws()
    {
        var (source, handler, _) = Build();
        foreach (var _ in Enumerable.Range(0, 4))
            handler.ListingFailures.Enqueue(HttpStatusCode.ServiceUnavailable);

        var act = () => source.ListParts("DETR", CancellationToken.None);

        (await act.Should().ThrowAsync<HttpRequestException>())
            .Which.StatusCode.Should()
            .Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task APartThatIsNotGzip_IsRefused()
    {
        var name = "DETR-posttrade-2026-12-07T08_02.json.gz";
        var (source, _, _) = Build(part: _ => "{\"price\":1}\n"u8.ToArray());

        var act = () => source.FetchPart("DETR", Part(name), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*not gzip*");
    }

    [Fact]
    public async Task ASession_SpoolsItsPartsBackToBack()
    {
        var (source, _, _) = Build(XetraFixture.ExcerptListing());
        var parts = await source.ListParts("DETR", CancellationToken.None);
        var spool = Path.Combine(Path.GetTempPath(), $"xetra-test-{Guid.NewGuid():N}.spool");
        try
        {
            var file = await source.FetchSession(
                "DETR",
                DelayedTradeWindow.PreviousSession,
                parts,
                spool,
                null,
                CancellationToken.None
            );

            var concatenated = XetraFixture
                .ExcerptNames()
                .SelectMany(XetraFixture.Excerpt)
                .ToArray();
            System.IO.File.ReadAllBytes(spool).Should().Equal(concatenated);
            file.SpoolPath.Should().Be(spool);
            file.Content.Should().BeNull();
            file.Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(concatenated)));
            file.Bytes.Should().Be(concatenated.Length);
            file.SourceUrl.Should().Be(XetraDelayedTradeSource.ListingUrl("DETR").ToString());
            var counters = new DelayedTradeParseCounters();
            source.Parse(file, counters).Should().HaveCount(724);
            source
                .Parse(file, new DelayedTradeParseCounters())
                .Should()
                .HaveCount(724, "each read starts over");
            counters.Rows.Should().Be(724);
        }
        finally
        {
            System.IO.File.Delete(spool);
        }
    }

    [Fact]
    public async Task ASession_FetchesOnlyThePartsNotHeld_AndHandsEachToTheStore()
    {
        var (source, handler, _) = Build(XetraFixture.ExcerptListing());
        var parts = await source.ListParts("DETR", CancellationToken.None);
        var fetched = "DETR-posttrade-2026-12-07T08_00.json.gz";
        var store = new PartStore(name => name != fetched);
        var spool = Path.Combine(Path.GetTempPath(), $"xetra-test-{Guid.NewGuid():N}.spool");
        try
        {
            var file = await source.FetchSession(
                "DETR",
                DelayedTradeWindow.PreviousSession,
                parts,
                spool,
                store,
                CancellationToken.None
            );

            handler.DownloadsOf(fetched).Should().Be(1);
            handler
                .Requests.Should()
                .HaveCount(3, "the listing, then the one part's redirect and download");
            store.Kept.Keys.Should().Equal(fetched);
            store.Kept[fetched].Should().Equal(XetraFixture.Excerpt(fetched));
            source.Parse(file, new DelayedTradeParseCounters()).Should().HaveCount(724);
        }
        finally
        {
            System.IO.File.Delete(spool);
        }
    }

    [Fact]
    public void ANameListedTwice_IsOnePart()
    {
        var name = "DETR-posttrade-2026-12-07T08_00.json.gz";
        var listing = System.Text.Json.Nodes.JsonNode.Parse(
            XetraFixture.ListingOf(listed => listed == name)
        )!;
        listing["CurrentFiles"]!.AsArray().Add(name);

        var parts = XetraDelayedTradeSource.ReadListing(
            System.Text.Encoding.UTF8.GetBytes(listing.ToJsonString()),
            "DETR"
        );

        parts.Should().ContainSingle().Which.Name.Should().Be(name);
    }

    // Holds the excerpt's bytes for the parts the filter names and records what it is handed.
    private sealed class PartStore(Func<string, bool> holds) : IDelayedTradePartStore
    {
        public Dictionary<string, byte[]> Kept { get; } = [];

        public byte[] Held(DelayedTradePart part) =>
            holds(part.Name) ? XetraFixture.Excerpt(part.Name) : null;

        public void Keep(DelayedTradePart part, byte[] content) => Kept[part.Name] = content;
    }

    [Fact]
    public async Task ASessionWhosePartExpired_IsRefused()
    {
        var (source, handler, _) = Build(XetraFixture.ExcerptListing());
        var parts = await source.ListParts("DETR", CancellationToken.None);
        handler.Missing.Add(parts[3].Name);
        var spool = Path.Combine(Path.GetTempPath(), $"xetra-test-{Guid.NewGuid():N}.spool");
        try
        {
            var act = () =>
                source.FetchSession(
                    "DETR",
                    DelayedTradeWindow.PreviousSession,
                    parts,
                    spool,
                    null,
                    CancellationToken.None
                );

            await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*expired*");
        }
        finally
        {
            System.IO.File.Delete(spool);
        }
    }

    [Fact]
    public async Task TheWholeFileSeam_IsNotUsed()
    {
        var (source, handler, _) = Build();

        var act = () =>
            source.Fetch("DETR", DelayedTradeWindow.CurrentSession, CancellationToken.None);

        await act.Should().ThrowAsync<NotSupportedException>();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public void Attribution_NamesTheVenueAndItsTerms()
    {
        var source = new XetraDelayedTradeSource(new HttpClient());

        source.SourceKey.Should().Be("xetra");
        source.Attribution.SourceName.Should().Be("Deutsche Börse");
        source
            .Attribution.TermsUrl.Should()
            .Be("https://mds.deutsche-boerse.com/mds-en/real-time-data/Delayed-data");
    }
}
