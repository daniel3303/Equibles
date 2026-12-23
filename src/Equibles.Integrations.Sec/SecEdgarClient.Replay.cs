using System.Net.Http;
using System.Text.RegularExpressions;
using Equibles.Integrations.Sec.Models;

namespace Equibles.Integrations.Sec;

public partial class SecEdgarClient
{
    private const int RefusalWords = 300;
    private static readonly TimeSpan ShortestReplayRetry = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LongestReplayRetry = TimeSpan.FromSeconds(30);

    private static readonly Regex Markup = new(
        "<(style|script)[^>]*>.*?</\\1>|<[^>]+>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled
    );
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    public async Task<string> GetDocumentContentForReplay(
        string accessionNumber,
        string cik,
        CancellationToken cancellationToken = default
    )
    {
        using var response = await SendWithRetryAsync(
            GetDocumentUrl(cik, accessionNumber),
            HttpCompletionOption.ResponseContentRead,
            cancellationToken,
            behindOthers: true,
            replay: true
        );
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    private static TimeSpan RetryPause(TimeSpan delay, bool replay) =>
        replay
            ? TimeSpan.FromTicks(
                Math.Clamp(delay.Ticks, ShortestReplayRetry.Ticks, LongestReplayRetry.Ticks)
            )
            : delay;

    // Reads SEC's words before the response goes, so the run that stops can say why.
    private static async Task<SecRefusedException> Refusal(
        HttpResponseMessage response,
        string url,
        CancellationToken cancellationToken
    )
    {
        using (response)
        {
            var body = await ReadDecodedBody(response, cancellationToken);
            var words = Whitespace.Replace(Markup.Replace(body, " "), " ").Trim();
            return new SecRefusedException(
                response.StatusCode,
                words.Length > RefusalWords ? words[..RefusalWords] : words,
                url
            );
        }
    }
}
