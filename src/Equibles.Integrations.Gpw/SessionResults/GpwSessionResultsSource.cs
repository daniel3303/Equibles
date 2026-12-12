using System.Globalization;
using System.Security.Cryptography;
using Equibles.Integrations.Common.Http;
using Equibles.Integrations.DelayedTrades;

namespace Equibles.Integrations.Gpw.SessionResults;

// The exchange's session archive of its main market, read with one plain GET per date (GpwClient's conventions).
public class GpwSessionResultsSource(HttpClient httpClient) : ISessionResultsSource
{
    public const string Key = "gpw";
    public const string Terms = "https://www.gpw.pl/zastrzezenia-prawne";

    private static readonly Uri Origin = new("https://www.gpw.pl");
    private const int MaxPageBytes = 4_000_000;

    public string SourceKey => Key;
    public string TermsUrl => Terms;

    public static Uri ArchiveUrl(DateOnly sessionDate) =>
        new(
            Origin,
            $"/archiwum-notowan-full?type=10&instrument=&date={sessionDate.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture)}"
        );

    public string SourceUrl(DateOnly sessionDate) => ArchiveUrl(sessionDate).ToString();

    public async Task<SessionResultsPage> Fetch(
        DateOnly sessionDate,
        CancellationToken cancellationToken
    )
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var url = ArchiveUrl(sessionDate);
        var payload = await SameOriginBinaryReader.Read(
            httpClient,
            Origin,
            url,
            MaxPageBytes,
            timeout.Token
        );
        var rows = GpwSessionArchiveParser.Read(
            SameOriginTextReader.Decode(payload.CharSet, payload.Bytes),
            sessionDate
        );
        return new SessionResultsPage(
            sessionDate,
            rows != null,
            rows ?? [],
            url.ToString(),
            Convert.ToHexStringLower(SHA256.HashData(payload.Bytes)),
            payload.Bytes.Length,
            DateTime.UtcNow
        );
    }
}
