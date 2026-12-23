using System.Security.Cryptography;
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
    private const string ApiKeyHeader = "X-OPENFIGI-APIKEY";
    private const int LoggedBodyLength = 500;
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
        return await Ask(jobs, token) ?? await Ask(jobs, token) ?? await Narrow(jobs, token);
    }

    // Asks the jobs in halves, each failing half in halves again, in at most as many requests as asking every job alone.
    // Jobs no request settled failed for now.
    private async Task<IReadOnlyList<OpenFigiAnswer>> Narrow(
        IReadOnlyList<OpenFigiJob> jobs,
        CancellationToken token
    )
    {
        var answers = new OpenFigiAnswer[jobs.Count];
        var reason = WrongCount;
        var groups = new Stack<(int Start, int Count)>();
        Halve(0, jobs.Count);
        for (var request = 0; request < jobs.Count && groups.TryPop(out var group); request++)
        {
            IReadOnlyList<OpenFigiAnswer> settled;
            try
            {
                settled = await Ask(jobs.Skip(group.Start).Take(group.Count).ToList(), token);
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
            if (settled == null)
                Halve(group.Start, group.Count);
            for (var index = 0; index < (settled?.Count ?? 0); index++)
                answers[group.Start + index] = settled[index];
        }
        return answers.Select(answer => answer ?? new(null, reason, FailedForNow: true)).ToList();

        void Halve(int start, int count)
        {
            if (count == 1)
                return;
            var first = (count + 1) / 2;
            groups.Push((start + first, count - first));
            groups.Push((start, first));
        }
    }

    // The answers in job order, or null when OpenFIGI answered another number of jobs.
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
        if (answers.Count != jobs.Count)
        {
            LogWrongCount(
                logger,
                answers.Count,
                jobs.Count,
                (int)response.StatusCode,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(reply))),
                string.Join(", ", jobs.Select(job => job.Key)),
                Sample(reply)
            );
            return null;
        }
        return answers.Select(Answer).ToList();
    }

    private static OpenFigiAnswer Answer(JToken answer)
    {
        if (answer is not JObject row)
            return new(null, "OpenFIGI answered a job with a non-object.", FailedForNow: true);
        if (row["data"] is JArray data && data.All(item => item is JObject))
            return new(data, null);
        if ((string)row["warning"] == NoIdentifier && row["data"] == null)
            return new([], null);
        return ((string)row["error"] ?? (string)row["warning"]) is { } refusal
            ? new(null, refusal)
            : new(null, "OpenFIGI gave no answer.", FailedForNow: true);
    }

    // The start of a reply on one log line, without the API key a host may have configured.
    private string Sample(string reply)
    {
        if (http.DefaultRequestHeaders.TryGetValues(ApiKeyHeader, out var keys))
            reply = keys.Where(key => key.Length > 0)
                .Aggregate(reply, (text, key) => text.Replace(key, "[key]"));
        return reply[..Math.Min(reply.Length, LoggedBodyLength)].ReplaceLineEndings(" ");
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "OpenFIGI answered {Answered} of {Asked} jobs with status {Status}, SHA-256 {Hash}, for {Jobs}: {Reply}"
    )]
    private static partial void LogWrongCount(
        ILogger logger,
        int answered,
        int asked,
        int status,
        string hash,
        string jobs,
        string reply
    );

    [LoggerMessage(Level = LogLevel.Warning, Message = "OpenFIGI throttled; retrying in {Delay}")]
    private static partial void LogThrottled(ILogger logger, TimeSpan delay);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "OpenFIGI returned {Status}; retrying in {Delay}"
    )]
    private static partial void LogServerError(ILogger logger, int status, TimeSpan delay);
}
