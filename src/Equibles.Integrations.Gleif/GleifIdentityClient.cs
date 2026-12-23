using System.Net;
using System.Text;
using System.Text.Json;
using Equibles.Core.Identity;
using Equibles.Integrations.Gleif.Models;
using Microsoft.Extensions.Logging;

namespace Equibles.Integrations.Gleif;

// Exact identifier relationships only; legal names are descriptive, never matching keys.
public class GleifIdentityClient
{
    private const int MaxRelatedPages = 100;

    // The related-securities page size GLEIF honours; its default of 15 cost most issuers several calls.
    internal const int RelatedPageSize = 200;

    // Above this total an issuer (BNP Paribas lists 42,020 ISINs, mostly notes) is not enumerated: only the
    // requested ISIN, which the lookup itself confirmed, and the reported total are recorded.
    internal const int MaxRelatedIsins = 2_000;

    private static readonly Uri Origin = GleifHttp.Origin;

    private readonly HttpClient _httpClient;
    private readonly ILogger<GleifIdentityClient> _logger;

    // One constructor only: typed-client activation refuses a class whose constructors are ambiguous.
    public GleifIdentityClient(HttpClient httpClient, ILogger<GleifIdentityClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public virtual async Task<GleifIssuerIdentity> GetIssuerForIsin(
        string isin,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            return await ReadIssuerForIsin(isin, cancellationToken);
        }
        catch (Exception exception)
            when (exception is KeyNotFoundException or InvalidOperationException or JsonException)
        {
            throw new InvalidDataException(
                "GLEIF identity response has an invalid structure.",
                exception
            );
        }
    }

    private async Task<GleifIssuerIdentity> ReadIssuerForIsin(
        string isin,
        CancellationToken cancellationToken
    )
    {
        if (!InternationalSecurityIdentifiers.IsValidIsin(isin))
            throw new ArgumentException("A complete ISIN is required.", nameof(isin));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var source = new Uri(
            Origin,
            "/api/v1/lei-records?filter%5Bisin%5D=" + Uri.EscapeDataString(isin)
        );
        var result = new GleifIssuerIdentity { RequestedIsin = isin, SourceUrl = source };
        var body = await Read(source, timeout.Token);
        result.ResponseBodies.Add(body);
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        var total = Total(root);
        var records = Records(root);
        if (total == 0 && records.GetArrayLength() == 0)
            return result;
        if (total != 1 || records.GetArrayLength() != 1)
            throw new InvalidDataException("GLEIF must identify exactly one issuer for this ISIN.");
        var record = records[0];
        var attributes = record.GetProperty("attributes");
        var lei = Text(attributes, "lei");
        if (
            !InternationalSecurityIdentifiers.IsValidLei(lei)
            || Text(record, "id") != lei
            || Text(record, "type") != "lei-records"
        )
            throw new InvalidDataException("GLEIF issuer identifiers disagree.");
        result.LegalEntityIdentifier = lei;
        var entity = attributes.GetProperty("entity");
        result.LegalName = Text(entity.GetProperty("legalName"), "name");
        result.Jurisdiction = Text(entity, "jurisdiction");
        result.Country = OptionalText(entity, "legalAddress", "country");
        result.Category = OptionalText(entity, "category");
        result.LegalForm = OptionalText(entity, "legalForm", "id");
        result.EntityStatus = Text(entity, "status");
        result.RegistrationStatus = Text(attributes.GetProperty("registration"), "status");
        var related = record.GetProperty("relationships").GetProperty("isins").GetProperty("links");
        var path = $"/api/v1/lei-records/{lei}/isins";
        var next = WithPageSize(ValidateRelatedUrl(Text(related, "related"), path));
        var publishDate = Text(root.GetProperty("meta").GetProperty("goldenCopy"), "publishDate");
        await ReadRelatedIsins(result, next, path, publishDate, timeout.Token);
        if (!result.RelatedIsins.Contains(isin, StringComparer.Ordinal))
            throw new InvalidDataException(
                "GLEIF related securities do not confirm the requested ISIN."
            );
        return result;
    }

    public virtual async Task<GleifIssuerIdentity> GetIssuerForLei(
        string lei,
        CancellationToken cancellationToken = default
    )
    {
        if (!InternationalSecurityIdentifiers.IsValidLei(lei))
            throw new ArgumentException("A complete LEI is required.", nameof(lei));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var source = new Uri(Origin, "/api/v1/lei-records/" + Uri.EscapeDataString(lei));
        var body = await Read(source, timeout.Token);
        try
        {
            using var json = JsonDocument.Parse(body);
            var record = json.RootElement.GetProperty("data");
            var attributes = record.GetProperty("attributes");
            if (
                Text(record, "id") != lei
                || Text(attributes, "lei") != lei
                || Text(record, "type") != "lei-records"
            )
                throw new InvalidDataException("GLEIF did not confirm the requested LEI.");
            var entity = attributes.GetProperty("entity");
            return new GleifIssuerIdentity
            {
                RequestedLei = lei,
                LegalEntityIdentifier = lei,
                LegalName = Text(entity.GetProperty("legalName"), "name"),
                Jurisdiction = Text(entity, "jurisdiction"),
                Country = OptionalText(entity, "legalAddress", "country"),
                Category = OptionalText(entity, "category"),
                LegalForm = OptionalText(entity, "legalForm", "id"),
                EntityStatus = Text(entity, "status"),
                RegistrationStatus = Text(attributes.GetProperty("registration"), "status"),
                SourceUrl = source,
                ResponseBodies = [body],
            };
        }
        catch (Exception exception)
            when (exception is KeyNotFoundException or InvalidOperationException or JsonException)
        {
            throw new InvalidDataException(
                "GLEIF legal entity response has an invalid structure.",
                exception
            );
        }
    }

    // The umbrella company a sub-fund belongs to (iShares Core S&P 500 UCITS ETF to iShares VII plc), or null when
    // GLEIF records none; GLEIF answers 404 both for an entity without an umbrella and for an LEI it does not hold.
    public virtual async Task<string> GetUmbrellaFundLei(
        string lei,
        CancellationToken cancellationToken = default
    )
    {
        if (!InternationalSecurityIdentifiers.IsValidLei(lei))
            throw new ArgumentException("A complete LEI is required.", nameof(lei));
        var source = new Uri(
            Origin,
            "/api/v1/lei-records/" + Uri.EscapeDataString(lei) + "/umbrella-fund"
        );
        string body;
        try
        {
            body = await Read(source, cancellationToken);
        }
        catch (HttpRequestException exception)
            when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        try
        {
            using var json = JsonDocument.Parse(body);
            var record = json.RootElement.GetProperty("data");
            var umbrella = Text(record.GetProperty("attributes"), "lei");
            if (
                !InternationalSecurityIdentifiers.IsValidLei(umbrella)
                || Text(record, "id") != umbrella
                || Text(record, "type") != "lei-records"
                || umbrella == lei
            )
                throw new InvalidDataException(
                    "GLEIF umbrella-fund response does not name another legal entity."
                );
            return umbrella;
        }
        catch (Exception exception)
            when (exception is KeyNotFoundException or InvalidOperationException or JsonException)
        {
            throw new InvalidDataException(
                "GLEIF umbrella-fund response has an invalid structure.",
                exception
            );
        }
    }

    // The legal entity and every ISIN GLEIF relates to it, such as Toyota Motor's ordinary share and its bonds. An
    // entity GLEIF relates no ISIN to has none; above the enumeration bound only the reported total is recorded.
    public virtual async Task<GleifIssuerIdentity> GetIsinsForLei(
        string lei,
        CancellationToken cancellationToken = default
    )
    {
        return await ReadIsinsForIssuer(
            await GetIssuerForLei(lei, cancellationToken),
            cancellationToken
        );
    }

    public virtual async Task<GleifIssuerIdentity> ReadIsinsForIssuer(
        GleifIssuerIdentity result,
        CancellationToken cancellationToken = default
    )
    {
        var lei = result.RequestedLei;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            using var json = JsonDocument.Parse(result.ResponseBodies[0]);
            var root = json.RootElement;
            var relationships = root.GetProperty("data").GetProperty("relationships");
            var path = $"/api/v1/lei-records/{lei}/isins";
            // GLEIF leaves the relationship out of the record of an entity it relates no ISIN to; its securities
            // page is read all the same, so "none" is what GLEIF states rather than what a missing link implies.
            var next = WithPageSize(
                relationships.TryGetProperty("isins", out var isins)
                    ? ValidateRelatedUrl(Text(isins.GetProperty("links"), "related"), path)
                    : new Uri(Origin, path)
            );
            var publishDate = Text(
                root.GetProperty("meta").GetProperty("goldenCopy"),
                "publishDate"
            );
            await ReadRelatedIsins(result, next, path, publishDate, timeout.Token);
        }
        catch (Exception exception)
            when (exception is KeyNotFoundException or InvalidOperationException or JsonException)
        {
            throw new InvalidDataException(
                "GLEIF related securities response has an invalid structure.",
                exception
            );
        }
        return result;
    }

    private async Task ReadRelatedIsins(
        GleifIssuerIdentity result,
        Uri next,
        string path,
        string publishDate,
        CancellationToken token
    )
    {
        var visited = new HashSet<string>();
        var seen = new HashSet<string>();
        int? expected = null;
        var bytes = Encoding.UTF8.GetByteCount(result.ResponseBodies[0]);
        for (var page = 0; next != null && page < MaxRelatedPages; page++)
        {
            if (!visited.Add(next.AbsoluteUri))
                throw new InvalidDataException("GLEIF pagination repeated a page.");
            var body = await Read(next, token);
            bytes += Encoding.UTF8.GetByteCount(body);
            if (bytes > 10_000_000)
                throw new InvalidDataException(
                    "GLEIF identity capture exceeds its aggregate limit."
                );
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            var total = Total(root);
            expected ??= total;
            if (
                total != expected
                || Text(root.GetProperty("meta").GetProperty("goldenCopy"), "publishDate")
                    != publishDate
            )
                throw new InvalidDataException("GLEIF identity changed during pagination.");
            var rows = Records(root);
            // Only an entity looked up by LEI can relate no ISIN; an ISIN lookup always relates the requested one.
            if (
                page == 0
                && total == 0
                && rows.GetArrayLength() == 0
                && result.RequestedIsin == null
            )
            {
                result.ResponseBodies.Add(body);
                return;
            }
            if (rows.GetArrayLength() == 0)
                throw new InvalidDataException("GLEIF returned an incomplete securities page.");
            var isins = new List<string>();
            foreach (var row in rows.EnumerateArray())
            {
                var attributes = row.GetProperty("attributes");
                var isin = Text(attributes, "isin");
                if (
                    Text(row, "type") != "isins"
                    || Text(attributes, "lei") != result.LegalEntityIdentifier
                    || !InternationalSecurityIdentifiers.IsValidIsin(isin)
                    || !seen.Add(isin)
                )
                    throw new InvalidDataException(
                        "GLEIF related security identity is invalid, conflicting, or repeated."
                    );
                isins.Add(isin);
            }
            result.ResponseBodies.Add(body);
            if (page == 0)
            {
                result.RelatedIsinCount = total;
                if (total > MaxRelatedIsins)
                {
                    _logger.LogInformation(
                        "GLEIF issuer {Lei} lists {Total} ISINs, above the {Bound} enumeration bound; only {Isin} is recorded as related",
                        result.LegalEntityIdentifier,
                        total,
                        MaxRelatedIsins,
                        result.RequestedIsin
                    );
                    if (result.RequestedIsin != null)
                        result.RelatedIsins.Add(result.RequestedIsin);
                    return;
                }
            }
            result.RelatedIsins.AddRange(isins);
            var links = root.GetProperty("links");
            next =
                links.TryGetProperty("next", out var value) && value.ValueKind != JsonValueKind.Null
                    ? ValidateRelatedUrl(value.GetString(), path)
                    : null;
            if (
                result.RelatedIsins.Count > expected
                || (next == null && result.RelatedIsins.Count != expected)
            )
                throw new InvalidDataException(
                    "GLEIF related securities do not match the reported total."
                );
        }
        if (next != null)
            throw new InvalidDataException("GLEIF pagination exceeded its page limit.");
    }

    // The first page is requested at our page size when the source's link states none; later pages follow
    // the served links as they are.
    private static Uri WithPageSize(Uri uri)
    {
        var stated = uri
            .Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Any(part => Uri.UnescapeDataString(part.Split('=', 2)[0]) == "page[size]");
        if (stated)
            return uri;
        var separator = uri.Query.Length == 0 ? "?" : "&";
        return new Uri(uri.AbsoluteUri + separator + "page%5Bsize%5D=" + RelatedPageSize);
    }

    private static Uri ValidateRelatedUrl(string value, string path)
    {
        if (
            !Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme != "https"
            || uri.Host != Origin.Host
            || !uri.IsDefaultPort
            || uri.UserInfo.Length != 0
            || uri.AbsolutePath != path
            || uri.Fragment.Length != 0
        )
            throw new InvalidDataException(
                "GLEIF related URL does not identify the requested issuer's securities."
            );
        var keys = new HashSet<string>();
        foreach (
            var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
        )
        {
            var pair = part.Split('=', 2);
            var key = Uri.UnescapeDataString(pair[0]);
            if (
                pair.Length != 2
                || key is not ("page[number]" or "page[size]")
                || !keys.Add(key)
                || !int.TryParse(pair[1], out var number)
                || number <= 0
                || number > 10_000
            )
                throw new InvalidDataException(
                    "GLEIF related pagination contains unsupported filters."
                );
        }
        return uri;
    }

    private Task<string> Read(Uri uri, CancellationToken token) =>
        GleifHttp.Read(_httpClient, uri, _logger, token);

    private static string Text(JsonElement element, string name)
    {
        if (
            !element.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(value.GetString())
        )
            throw new InvalidDataException($"GLEIF identity lacks {name}.");
        return value.GetString();
    }

    private static string OptionalText(JsonElement element, string property, string nested = null)
    {
        if (!element.TryGetProperty(property, out var value))
            return null;
        if (
            nested != null
            && (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(nested, out value))
        )
            return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static int Total(JsonElement root)
    {
        var value = root.GetProperty("meta").GetProperty("pagination").GetProperty("total");
        if (!value.TryGetInt32(out var total) || total < 0)
            throw new InvalidDataException("GLEIF total is invalid.");
        return total;
    }

    private static JsonElement Records(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("GLEIF data must be an array.");
        return data;
    }
}
