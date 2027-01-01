using System.Text;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.Common.Retry;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Equibles.Integrations.OpenFigi;

// OpenFIGI's mapping API without a key: 25 requests a minute, 10 jobs each.
public sealed partial class OpenFigiClient(HttpClient http, ILogger<OpenFigiClient> logger)
{
    public static readonly Uri MappingUrl = new("https://api.openfigi.com/v3/mapping");
    public const int JobsPerRequest = 10;
    private const int RequestsPerMinute = 25;
    private const string NoIdentifier = "No identifier found.";
    private const string WrongCount = "OpenFIGI answered a different number of jobs.";
    private const string InvalidId = "Invalid idValue format";
    private static readonly IRateLimiter SharedPace = new RateLimiter(
        1,
        TimeSpan.FromMinutes(1) / RequestsPerMinute
    );

    // Every client in the process shares the keyless allowance; tests replace it.
    public IRateLimiter Pace { get; init; } = SharedPace;

    // One answer per job, in job order. An answer names no job, so a reply of another length cannot say which jobs it
    // left out and is never matched by position: the request is repeated once, then narrowed down to the jobs that fail.
    public async Task<IReadOnlyList<OpenFigiAnswer>> Map(
        IReadOnlyList<OpenFigiJob> jobs,
        CancellationToken token
    )
    {
        if (jobs.Count is 0 or > JobsPerRequest)
            throw new ArgumentException("An OpenFIGI request carries 1 to 10 jobs.", nameof(jobs));
        var first = await Ask(jobs, token);
        if (first.Count == jobs.Count)
            return first;
        var second = await Ask(jobs, token);
        if (second.Count == jobs.Count)
            return second;
        return await Narrow(jobs, first, second, token);
    }

    private async Task<IReadOnlyList<OpenFigiAnswer>> Narrow(
        IReadOnlyList<OpenFigiJob> jobs,
        IReadOnlyList<OpenFigiAnswer> firstReply,
        IReadOnlyList<OpenFigiAnswer> secondReply,
        CancellationToken token
    )
    {
        var mismatches = new List<(int Start, int Count, OpenFigiAnswer Only)>();
        var singles = new Dictionary<int, IReadOnlyList<OpenFigiAnswer>>();
        RememberMismatch(0, jobs.Count, firstReply);
        RememberMismatch(0, jobs.Count, secondReply);

        var answers = new OpenFigiAnswer[jobs.Count];
        var reason = WrongCount;
        // Split failing groups within the cost of asking each job alone.
        var groups = new Stack<(int Start, int Count)>();
        Halve(0, jobs.Count);
        for (var request = 0; request < jobs.Count && groups.TryPop(out var group); request++)
        {
            IReadOnlyList<OpenFigiAnswer> reply;
            try
            {
                reply = await Ask(jobs.Skip(group.Start).Take(group.Count).ToList(), token);
            }
            catch (Exception exception)
                when (!token.IsCancellationRequested
                    && answers.Any(answer => answer != null)
                    && exception
                        is HttpRequestException
                            or InvalidDataException
                            or OperationCanceledException
                )
            {
                // An outage ends the narrowing, and what it already settled stands.
                reason = exception.Message;
                break;
            }
            if (group.Count == 1)
                singles[group.Start] = reply;
            if (reply.Count != group.Count)
            {
                RememberMismatch(group.Start, group.Count, reply);
                Halve(group.Start, group.Count);
                continue;
            }
            for (var index = 0; index < reply.Count; index++)
                answers[group.Start + index] = reply[index];
        }

        // A later short reply can expose a constant response. Only the containing pair and an
        // independent answer (or omission) for its other job can corroborate a repeated mapping.
        var ambiguous = 0;
        foreach (var (index, single) in singles)
        {
            if (single.Count != 1 || single[0].FailedForNow)
                continue;
            if (
                mismatches.Any(m =>
                    Same(m.Only, single[0]) && !Corroborates(m.Start, m.Count, index, single[0])
                )
            )
            {
                answers[index] = new(null, WrongCount, FailedForNow: true);
                ambiguous++;
            }
        }
        if (ambiguous > 0)
            LogAmbiguous(logger, ambiguous);
        return answers.Select(answer => answer ?? new(null, reason, FailedForNow: true)).ToList();

        void RememberMismatch(int start, int count, IReadOnlyList<OpenFigiAnswer> reply)
        {
            if (reply.Count == 1)
                mismatches.Add((start, count, reply[0]));
        }

        bool Corroborates(int start, int count, int index, OpenFigiAnswer answer)
        {
            if (
                count != 2
                || (index != start && index != start + 1)
                || answer.Instruments is not { Count: > 0 }
            )
                return false;
            var sibling = index == start ? start + 1 : start;
            return singles.TryGetValue(sibling, out var other)
                && (
                    other.Count == 0
                    || (other.Count == 1 && !other[0].FailedForNow && !Same(other[0], answer))
                );
        }

        void Halve(int start, int count)
        {
            if (count == 1)
                return;
            var first = (count + 1) / 2;
            groups.Push((start + first, count - first));
            groups.Push((start, first));
        }
    }

    private static bool Same(OpenFigiAnswer left, OpenFigiAnswer right) =>
        left.Error == right.Error && JToken.DeepEquals(left.Instruments, right.Instruments);

    private async Task<IReadOnlyList<OpenFigiAnswer>> Ask(
        IReadOnlyList<OpenFigiJob> jobs,
        CancellationToken token
    )
    {
        var body = new JArray(
            jobs.Select(job => new JObject
            {
                ["idType"] = job.IdType,
                ["idValue"] = job.IdValue,
                ["exchCode"] = job.ExchangeCode,
            })
        ).ToString(Formatting.None);
        using var response = await HttpRetry.Send(
            async () =>
            {
                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                return await http.PostAsync(MappingUrl, content, token);
            },
            Pace,
            3,
            "OpenFIGI kept failing.",
            (_, delay) => LogThrottled(logger, delay),
            (status, _, delay) => LogServerError(logger, status, delay),
            token
        );
        var reply = await response.Content.ReadAsStringAsync(token);
        JArray answers;
        try
        {
            answers = JArray.Parse(reply);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("OpenFIGI did not return a JSON array.", exception);
        }
        var outcomes = answers.Select(Answer).ToList();
        if (outcomes.Count != jobs.Count)
            LogWrongCount(
                logger,
                outcomes.Count,
                jobs.Count,
                (int)response.StatusCode,
                outcomes.Count(a => a.Instruments is { Count: > 0 }),
                outcomes.Count(a => a.Instruments is { Count: 0 }),
                outcomes.Count(a => a.Error != null && !a.FailedForNow),
                outcomes.Count(a => a.FailedForNow)
            );
        return outcomes;
    }

    private static OpenFigiAnswer Answer(JToken answer)
    {
        if (answer is JObject row)
        {
            var data = row["data"];
            var warning = row["warning"];
            var error = row["error"];
            if (
                data is JArray instruments
                && warning == null
                && error == null
                && instruments.All(IsInstrument)
            )
                return new(instruments, null);
            if (data == null && error == null && warning is JValue { Value: NoIdentifier })
                return new([], null);
            if (data == null && warning == null && error is JValue { Value: InvalidId })
                return new(null, InvalidId);
        }
        return new(null, "OpenFIGI gave no definitive answer.", FailedForNow: true);
    }

    private static bool IsInstrument(JToken item) =>
        item is JObject instrument
        && instrument["figi"] is JValue { Value: string figi }
        && !string.IsNullOrWhiteSpace(figi)
        && instrument
            .Properties()
            .All(property => property.Value.Type is JTokenType.String or JTokenType.Null);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "OpenFIGI answered {Answered} of {Asked} jobs with status {Status} ({Populated} populated, {Empty} empty, {Refused} refused, {Invalid} invalid)"
    )]
    private static partial void LogWrongCount(
        ILogger logger,
        int answered,
        int asked,
        int status,
        int populated,
        int empty,
        int refused,
        int invalid
    );

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "OpenFIGI left {Count} singleton answers ambiguous"
    )]
    private static partial void LogAmbiguous(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "OpenFIGI throttled; retrying in {Delay}")]
    private static partial void LogThrottled(ILogger logger, TimeSpan delay);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "OpenFIGI returned {Status}; retrying in {Delay}"
    )]
    private static partial void LogServerError(ILogger logger, int status, TimeSpan delay);
}
