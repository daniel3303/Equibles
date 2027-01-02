using Equibles.CommonStocks.Data.Helpers;
using Equibles.Mcp.Contracts;

namespace Equibles.Mcp.Helpers;

/// <summary>Verified names for one answer page, with the original presentation as the fallback.</summary>
public sealed class McpDisplayNames
{
    private static readonly McpDisplayNames Empty = new(
        new Dictionary<DisplayNameRequest, string>()
    );
    private readonly IReadOnlyDictionary<DisplayNameRequest, string> _names;

    private McpDisplayNames(IReadOnlyDictionary<DisplayNameRequest, string> names) =>
        _names = names;

    public static async Task<McpDisplayNames> Resolve(
        IDisplayNameSource source,
        IEnumerable<DisplayNameRequest> page,
        CancellationToken cancellationToken = default
    )
    {
        if (source == null || page == null)
            return Empty;
        var requests = page.Where(HasEvidence).ToHashSet();
        if (requests.Count == 0)
            return Empty;
        var verified = await source.Resolve(requests, cancellationToken);
        if (verified == null || verified.Count == 0)
            return Empty;
        // Use the request's exact equality even when the host uses a different dictionary comparer.
        var names = verified
            .Where(pair => requests.Contains(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
            .GroupBy(pair => pair.Key)
            .Where(matches => matches.Count() == 1)
            .ToDictionary(matches => matches.Key, matches => matches.Single().Value);
        return new McpDisplayNames(names);
    }

    public string Name(DisplayNameRequest request)
    {
        if (request == null)
            return null;
        var filed = request is DisplayNameRequest.InsiderOwner { SellerLabel: { } label }
            ? label
            : request.FiledName;
        return _names.GetValueOrDefault(request) ?? filed;
    }

    public static string PaddedOwnerCik(string cik) =>
        CikNormalizer.Canonicalize(cik) is { Length: <= 10 } digits
            ? digits.PadLeft(10, '0')
            : null;

    private static bool HasEvidence(DisplayNameRequest request) =>
        request switch
        {
            DisplayNameRequest.Company { IssuerId: var id } => id != Guid.Empty
                && !string.IsNullOrWhiteSpace(request.FiledName),
            DisplayNameRequest.InstitutionalHolder holder => !string.IsNullOrWhiteSpace(holder.Cik)
                && !string.IsNullOrWhiteSpace(holder.FiledName),
            DisplayNameRequest.InsiderOwner owner => owner.Cik?.Length == 10
                && owner.Cik.All(char.IsAsciiDigit)
                && owner.Cik.Any(digit => digit != '0')
                && !string.IsNullOrWhiteSpace(owner.SellerLabel ?? owner.FiledName),
            _ => false,
        };
}
