using System.Globalization;
using System.Text.Json;
using Equibles.Core.Identity;
using Equibles.Integrations.Esma.Models;

namespace Equibles.Integrations.Esma;

// ESMA's FIRDS register core, the one its public register search reads: one record per (ISIN, venue) and version. The
// query is narrowed by filters, which the core caches, and left unsorted: a listing sorted by ISIN or document id times
// out at the register's gateway, while the unsorted one answers at once. An unsorted listing has no order that holds
// from one page to the next, so a page is sized to hold a venue's whole listing, and a listing read over several pages
// is kept only when the register's total held and its distinct documents count that total. Only the latest version of
// a terminated record counts.
public class EsmaTerminatedLineRegister(HttpClient httpClient) : ITerminatedLineRegister
{
    private const int PageSize = 500;
    private const int MaxPages = 20;
    private const int MaxResponseBytes = 8_000_000;
    private static readonly Uri Origin = new("https://registers.esma.europa.eu");

    // A pause between two pages of one listing, so a long listing never bursts the register.
    internal TimeSpan PageDelay { get; init; } = TimeSpan.FromSeconds(3);

    public string Authority => EsmaFirdsClient.AuthorityCode;

    public static Uri QueryUrl(
        IReadOnlyCollection<string> venueCodes,
        DateOnly terminatedSince,
        int start
    )
    {
        if (
            venueCodes == null
            || venueCodes.Count == 0
            || venueCodes.Any(code =>
                code is not { Length: 4 }
                || !code.All(character => character is >= 'A' and <= 'Z' or >= '0' and <= '9')
            )
        )
            throw new ArgumentException(
                "Four-character venue codes are required.",
                nameof(venueCodes)
            );
        var since = terminatedSince.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return new Uri(
            Origin,
            "/solr/esma_registers_firds/select?q="
                + Uri.EscapeDataString($"mic:({string.Join(" OR ", venueCodes)})")
                + "&fq="
                + Uri.EscapeDataString("status:TERM")
                + "&fq="
                + Uri.EscapeDataString("gnr_cfi_code:(ES* OR EP*)")
                + "&fq="
                + Uri.EscapeDataString($"mrkt_trdng_trmination_date:[{since}T00:00:00Z TO *]")
                + $"&rows={PageSize}&start={start}&wt=json"
        );
    }

    public async Task<IReadOnlyList<TerminatedLineRecord>> ListTerminatedShares(
        IReadOnlyCollection<string> venueCodes,
        DateOnly terminatedSince,
        CancellationToken cancellationToken
    )
    {
        var records = new List<TerminatedLineRecord>();
        var documents = new HashSet<string>(StringComparer.Ordinal);
        int? stated = null;
        var start = 0;
        for (var page = 0; ; page++)
        {
            if (page >= MaxPages)
                throw new InvalidDataException("ESMA register listing exceeds its page limit.");
            if (page > 0 && PageDelay > TimeSpan.Zero)
                await Task.Delay(PageDelay, cancellationToken);
            var url = QueryUrl(venueCodes, terminatedSince, start);
            var (found, returned) = Parse(
                await Read(url, cancellationToken),
                url,
                venueCodes,
                records,
                documents
            );
            if (stated is { } total && total != found)
                throw new InvalidDataException("ESMA register changed while it was listed.");
            stated = found;
            // The register may answer fewer rows than asked; the cursor advances by what it returned.
            start += returned;
            if (returned == 0 && start < found)
                throw new InvalidDataException("ESMA register stopped short of its stated total.");
            if (start < found)
                continue;
            if (documents.Count != found)
                throw new InvalidDataException("ESMA register listing repeated a record.");
            return records;
        }
    }

    // Adds the page's latest terminated share records and the id of every document it holds, and returns the stated
    // total and the documents read. A record whose identifiers or dates are unreadable refuses the page: a listing is
    // read whole or not at all.
    internal static (int Found, int Returned) Parse(
        string body,
        Uri url,
        IReadOnlyCollection<string> venueCodes,
        List<TerminatedLineRecord> records,
        HashSet<string> documents
    )
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var response = document.RootElement.GetProperty("response");
            var found = response.GetProperty("numFound").GetInt32();
            var docs = response.GetProperty("docs");
            var ids = docs.EnumerateArray().Select(entry => Text(entry, "id")).ToList();
            if (ids.Contains(null))
                throw new InvalidDataException("ESMA register record lacks its document id.");
            documents.UnionWith(ids);
            // An older version of a record the register has since replaced, as when its relevant venue moved, is no
            // record of the line.
            var latest = docs.EnumerateArray()
                .Where(entry => Text(entry, "latest_received_flag") == "1");
            foreach (var entry in latest)
            {
                var isin = Text(entry, "isin");
                var mic = Text(entry, "mic");
                var cfi = Text(entry, "gnr_cfi_code");
                var lei = Text(entry, "lei");
                var identified =
                    InternationalSecurityIdentifiers.IsValidIsin(isin)
                    && venueCodes.Contains(mic)
                    && cfi is { Length: 6 };
                var legalIdentity = lei == null || InternationalSecurityIdentifiers.IsValidLei(lei);
                if (
                    !identified
                    || !legalIdentity
                    || Text(entry, "status") != "TERM"
                    || Date(entry, "mrkt_trdng_trmination_date") is not { } terminatedAt
                )
                    throw new InvalidDataException(
                        "ESMA register record lacks a valid identifier, venue, status or termination date."
                    );
                records.Add(
                    new TerminatedLineRecord(
                        isin,
                        mic,
                        cfi,
                        lei,
                        Text(entry, "gnr_full_name"),
                        Text(entry, "gnr_short_name"),
                        Text(entry, "gnr_notional_curr_code"),
                        Text(entry, "mrkt_issr_trdng_rqst_flag") switch
                        {
                            "Yes" => true,
                            "No" => false,
                            _ => null,
                        },
                        Date(entry, "mrkt_trdng_start_date"),
                        terminatedAt,
                        Text(entry, "rca_mic"),
                        url.AbsoluteUri
                    )
                );
            }
            return (found, docs.GetArrayLength());
        }
        catch (Exception exception)
            when (exception is KeyNotFoundException or InvalidOperationException or JsonException)
        {
            throw new InvalidDataException(
                "ESMA register response has an invalid structure.",
                exception
            );
        }
    }

    private static string Text(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() is { Length: > 0 } text
                ? text.Trim()
                : null
            : null;

    private static DateTime? Date(JsonElement entry, string name) =>
        Text(entry, name) is { } text
        && DateTime.TryParse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var value
        )
            ? value
            : null;

    private async Task<string> Read(Uri uri, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            timeout.Token
        );
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri is not { } final || final.Host != Origin.Host)
            throw new InvalidDataException("ESMA register answered from another host.");
        if (response.Content.Headers.ContentLength > MaxResponseBytes)
            throw new InvalidDataException("ESMA register response exceeds its capture limit.");
        var body = await response.Content.ReadAsStringAsync(timeout.Token);
        if (body.Length > MaxResponseBytes)
            throw new InvalidDataException("ESMA register response exceeds its capture limit.");
        return body;
    }
}
