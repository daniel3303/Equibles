using System.Net;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.OpenFigi;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace Equibles.UnitTests.OpenFigi;

public class OpenFigiClientTests
{
    private static readonly IRateLimiter Unpaced = new RateLimiter(
        100,
        TimeSpan.FromMilliseconds(1)
    );

    private static Task<string> Fixture(string name) =>
        File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "TestAssets", "OpenFigi", name)
        );

    private static OpenFigiClient Client(
        HttpMessageHandler handler,
        ILogger<OpenFigiClient> logger = null
    ) =>
        new(new HttpClient(handler), logger ?? NullLogger<OpenFigiClient>.Instance)
        {
            Pace = Unpaced,
        };

    private static IReadOnlyList<OpenFigiJob> TokyoJobs() =>
        [
            new("TICKER", "7203", "JT"),
            new("TICKER", "8951", "JT"),
            new("TICKER", "130A", "JT"),
            new("ID_ISIN", "JP3633400001", "JT"),
            new("TICKER", "0000", "JT"),
        ];

    [Fact]
    public async Task Map_SendsTheRecordedJobsAndAnswersEachInOrder()
    {
        var handler = new ReplyHandler([(HttpStatusCode.OK, await Fixture("tokyo-response.json"))]);

        var answers = await Client(handler).Map(TokyoJobs(), CancellationToken.None);

        handler.Bodies.Should().Equal(await Fixture("tokyo-request.json"));
        handler.Requests.Should().Equal(OpenFigiClient.MappingUrl);
        answers.Should().HaveCount(5);
        answers.Should().AllSatisfy(answer => answer.Error.Should().BeNull());
        var toyota = answers[0].Instruments.Should().ContainSingle().Subject;
        ((string)toyota["ticker"], (string)toyota["exchCode"], (string)toyota["securityType2"])
            .Should()
            .Be(("7203", "JT", "Common Stock"));
        ((string)toyota["compositeFIGI"], (string)toyota["shareClassFIGI"])
            .Should()
            .Be(("BBG000BCM915", "BBG001S6BGT4"));
        // A Tokyo REIT is not a common share, and an alphanumeric local code maps like a numeric one.
        ((string)answers[1].Instruments.Single()["securityType2"])
            .Should()
            .Be("REIT");
        ((string)answers[2].Instruments.Single()["securityType2"]).Should().Be("Common Stock");
        // The ISIN maps to the same Tokyo line as its local code.
        ((string)answers[3].Instruments.Single()["shareClassFIGI"])
            .Should()
            .Be("BBG001S6BGT4");
        // OpenFIGI's "No identifier found." is a definitive empty answer, not a refusal.
        answers[4].Instruments.Should().BeEmpty();
    }

    [Fact]
    public async Task Map_ARefusedJobNeverDecidesItsBatch()
    {
        var handler = new ReplyHandler([
            (HttpStatusCode.OK, """[{"error":"Invalid idValue format"},{"data":[]}]"""),
        ]);

        var answers = await Client(handler)
            .Map(
                [new("ID_ISIN", "BAD", "JT"), new("TICKER", "7203", "JT")],
                CancellationToken.None
            );

        (answers[0].Error, answers[0].Instruments).Should().Be(("Invalid idValue format", null));
        answers[1].Instruments.Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{"error":"Too many requests"}""")]
    [InlineData("not json")]
    public async Task Map_RefusesAReplyThatIsNoListOfAnswers(string body)
    {
        var handler = new ReplyHandler([(HttpStatusCode.OK, body)]);

        var map = () =>
            Client(handler)
                .Map(
                    [new("TICKER", "7203", "JT"), new("TICKER", "8951", "JT")],
                    CancellationToken.None
                );

        await map.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task Map_AReplyThatKeepsLeavingOneJobOut_FailsThatJobAloneAndShiftsNoOther()
    {
        var recorded = await RecordedHandler.Load();
        recorded.LeftOut.Add(recorded.Jobs[4].Key);
        var logger = new CapturingLogger();

        var answers = await Client(recorded, logger).Map(recorded.Jobs, CancellationToken.None);

        answers.Should().HaveCount(10);
        for (var index = 0; index < answers.Count; index++)
        {
            if (index == 4)
                continue;
            answers[index].Error.Should().BeNull();
            JToken
                .DeepEquals(answers[index].Instruments, recorded.Answers[index]["data"])
                .Should()
                .BeTrue($"job {index} keeps its own recorded answer");
        }
        answers[4]
            .Should()
            .Be(
                new OpenFigiAnswer(
                    null,
                    "OpenFIGI answered a different number of jobs.",
                    FailedForNow: true
                )
            );
        // The request, its repeat, then halves: only the half holding the job is divided again.
        recorded.Asked.Should().Equal(10, 10, 5, 3, 2, 1, 1, 5);
        logger.Messages.Should().HaveCount(5);
        logger
            .Messages[0]
            .Should()
            .StartWith("OpenFIGI answered 9 of 10 jobs with status 200, SHA-256 ")
            .And.Contain(recorded.Jobs[4].Key)
            .And.Contain("ABB INDIA LTD");
    }

    [Fact]
    public async Task Map_AReplyThatIsShortOnce_IsAskedAgainAndAnswersEveryJob()
    {
        var recorded = await RecordedHandler.Load();
        recorded.LeftOut.Add(recorded.Jobs[4].Key);
        recorded.ShortReplies = 1;

        var answers = await Client(recorded).Map(recorded.Jobs, CancellationToken.None);

        answers.Should().OnlyContain(answer => answer.Error == null && answer.Instruments.Any());
        recorded.Asked.Should().Equal(10, 10);
    }

    [Fact]
    public async Task Map_WhenEveryReplyIsShort_AsksNoMoreThanEachJobAloneWould()
    {
        var recorded = await RecordedHandler.Load();
        recorded.LeftOut.UnionWith(recorded.Jobs.Select(job => job.Key));

        var answers = await Client(recorded).Map(recorded.Jobs, CancellationToken.None);

        answers.Should().HaveCount(10).And.OnlyContain(answer => answer.FailedForNow);
        recorded.Asked.Should().HaveCount(2 + 10);
    }

    [Fact]
    public async Task Map_AnOutageWhileNarrowing_KeepsWhatWasAnswered()
    {
        var recorded = await RecordedHandler.Load();
        recorded.LeftOut.Add(recorded.Jobs[9].Key);
        recorded.OutageFrom = 3;

        var answers = await Client(recorded).Map(recorded.Jobs, CancellationToken.None);

        answers.Take(5).Should().OnlyContain(answer => answer.Error == null);
        answers.Skip(5).Should().OnlyContain(answer => answer.FailedForNow);
        recorded.Asked.Should().Equal(10, 10, 5, 5);
    }

    [Fact]
    public async Task Map_AnOutageBeforeAnyAnswer_FailsTheWholeRequest()
    {
        var recorded = await RecordedHandler.Load();
        recorded.LeftOut.Add(recorded.Jobs[9].Key);
        recorded.OutageFrom = 2;

        var map = () => Client(recorded).Map(recorded.Jobs, CancellationToken.None);

        await map.Should().ThrowAsync<HttpRequestException>();
        recorded.Asked.Should().Equal(10, 10, 5);
    }

    // Unlike a refusal, neither says anything about the identifier.
    [Theory]
    [InlineData("""["7203",{"data":[]}]""")]
    [InlineData("""[{},{"data":[]}]""")]
    public async Task Map_AnEmptyOrUnreadableAnswer_FailsItsJobForNow(string body)
    {
        var handler = new ReplyHandler([(HttpStatusCode.OK, body)]);

        var answers = await Client(handler)
            .Map(
                [new("TICKER", "7203", "JT"), new("TICKER", "8951", "JT")],
                CancellationToken.None
            );

        (answers[0].Instruments, answers[0].FailedForNow).Should().Be((null, true));
        answers[1].Should().Match<OpenFigiAnswer>(a => a.Error == null && !a.FailedForNow);
    }

    [Fact]
    public async Task Map_LogsTheStartOfAShortReplyWithoutTheHostsApiKey()
    {
        var logger = new CapturingLogger();
        var reply = "[{\"error\":\"key s3cret " + new string('x', 600) + "\"}]";
        var http = new HttpClient(
            new ReplyHandler([(HttpStatusCode.OK, reply), (HttpStatusCode.OK, "[{},{}]")])
        );
        http.DefaultRequestHeaders.Add("X-OPENFIGI-APIKEY", "s3cret");

        await new OpenFigiClient(http, logger) { Pace = Unpaced }.Map(
            [new("TICKER", "7203", "JT"), new("TICKER", "8951", "JT")],
            CancellationToken.None
        );

        var logged = logger.Messages.Should().ContainSingle().Subject;
        logged.Should().Contain("TICKER|7203|JT, TICKER|8951|JT: [{\"error\":\"key [key]");
        logged.Should().NotContain("s3cret");
        logged[(logged.IndexOf(": [", StringComparison.Ordinal) + 2)..].Should().HaveLength(500);
    }

    [Fact]
    public async Task Map_CarriesOneToTenJobs_WithoutARequestOtherwise()
    {
        var handler = new ReplyHandler([]);
        var client = Client(handler);

        var none = () => client.Map([], CancellationToken.None);
        var eleven = () =>
            client.Map(
                Enumerable
                    .Range(0, OpenFigiClient.JobsPerRequest + 1)
                    .Select(index => new OpenFigiJob("TICKER", "T" + index, "JT"))
                    .ToList(),
                CancellationToken.None
            );

        await none.Should().ThrowAsync<ArgumentException>();
        await eleven.Should().ThrowAsync<ArgumentException>();
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("TICKER|GLAS/A/U|CN", "TICKER", "GLAS/A/U", "CN")]
    [InlineData(
        "ID_BB_GLOBAL_SHARE_CLASS_LEVEL|BBG001S6BGT4|JT",
        "ID_BB_GLOBAL_SHARE_CLASS_LEVEL",
        "BBG001S6BGT4",
        "JT"
    )]
    public void JobKey_RoundTrips(string key, string type, string value, string exchange)
    {
        var job = OpenFigiJob.Parse(key);

        job.Should().Be(new OpenFigiJob(type, value, exchange));
        job.Key.Should().Be(key);
    }

    [Fact]
    public void JobKey_RefusesAnotherShape()
    {
        var parse = () => OpenFigiJob.Parse("TICKER|7203");

        parse.Should().Throw<ArgumentException>();
    }

    // Serves each queued status and body in order, recording each request and its body.
    private sealed class ReplyHandler(IEnumerable<(HttpStatusCode Status, string Body)> replies)
        : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _replies = new(replies);
        public List<Uri> Requests { get; } = [];
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Requests.Add(request.RequestUri);
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (_replies.Count == 0)
                throw new InvalidOperationException("Unexpected HTTP request.");
            var reply = _replies.Dequeue();
            return new HttpResponseMessage(reply.Status)
            {
                Content = new StringContent(reply.Body),
                RequestMessage = request,
            };
        }
    }

    // Answers any part of the recorded ten jobs as OpenFIGI did, leaving the named jobs out of its first short replies.
    private sealed class RecordedHandler(IReadOnlyList<OpenFigiJob> jobs, JArray answers)
        : HttpMessageHandler
    {
        public IReadOnlyList<OpenFigiJob> Jobs => jobs;
        public JArray Answers => answers;
        public HashSet<string> LeftOut { get; } = [];
        public int ShortReplies { get; set; } = int.MaxValue;
        public int OutageFrom { get; set; } = int.MaxValue;
        public List<int> Asked { get; } = [];

        public static async Task<RecordedHandler> Load() =>
            new(
                Read(JArray.Parse(await Fixture("mumbai-request.json"))),
                JArray.Parse(await Fixture("mumbai-response.json"))
            );

        private static List<OpenFigiJob> Read(JArray request) =>
            request
                .Select(job => new OpenFigiJob(
                    (string)job["idType"],
                    (string)job["idValue"],
                    (string)job["exchCode"]
                ))
                .ToList();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var asked = Read(
                JArray.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))
            );
            Asked.Add(asked.Count);
            if (Asked.Count > OutageFrom)
                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            var leaves = Asked.Count <= ShortReplies;
            var reply = asked
                .Where(job => !leaves || !LeftOut.Contains(job.Key))
                .Select(job => answers[jobs.ToList().IndexOf(job)].DeepClone());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(new JArray(reply).ToString()),
            };
        }
    }

    private sealed class CapturingLogger : ILogger<OpenFigiClient>
    {
        public List<string> Messages { get; } = [];

        public IDisposable BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception exception,
            Func<TState, Exception, string> formatter
        ) => Messages.Add(formatter(state, exception));
    }
}
