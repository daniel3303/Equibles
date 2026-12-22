namespace Equibles.Integrations.NasdaqNordic.Notices;

// One notice in one language. Its address is rebuilt from the two parts that name it, so a tracking parameter never makes
// one notice two and only the publisher's own host is ever asked.
public sealed record NasdaqNordicNoticeAddress
{
    public static readonly Uri Origin = new("https://view.news.eu.nasdaq.com");
    private const string ViewPath = "/view";

    public string Id { get; }
    public string Language { get; }

    private NasdaqNordicNoticeAddress(string id, string language)
    {
        Id = id;
        Language = language;
    }

    public Uri Uri => new(Origin, $"{ViewPath}?id={Id}&lang={Language}");

    public override string ToString() => Uri.AbsoluteUri;

    // The page of the notice the search numbers; null when either part could not name one.
    public static NasdaqNordicNoticeAddress For(long disclosureId, string language) =>
        TryParse($"{Origin}view?id={disclosureId}&lang={language}");

    // Null for anything but a notice page on the publisher's own host.
    public static NasdaqNordicNoticeAddress TryParse(string address)
    {
        if (
            !Uri.TryCreate(address?.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || uri.Host != Origin.Host
            || !uri.IsDefaultPort
            || uri.UserInfo.Length != 0
            || uri.AbsolutePath != ViewPath
        )
            return null;
        var parameters = uri
            .Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .Where(pair => pair.Length == 2)
            .ToLookup(
                pair => Uri.UnescapeDataString(pair[0]),
                pair => Uri.UnescapeDataString(pair[1]),
                StringComparer.Ordinal
            );
        var ids = parameters["id"].ToList();
        var languages = parameters["lang"].ToList();
        return
            ids is [{ Length: > 0 and <= 64 } id]
            && id.All(char.IsAsciiLetterOrDigit)
            && languages is [{ Length: 2 } language]
            && language.All(char.IsAsciiLetterLower)
            ? new(id, language)
            : null;
    }
}
