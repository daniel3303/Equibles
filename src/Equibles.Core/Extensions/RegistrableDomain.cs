using System.Net;
using Equibles.Core.Domains;

namespace Equibles.Core.Extensions;

/// <summary>
/// The one rule for whether two web hosts belong together, read off the public suffix list. "Same
/// owner" and "same server operator" differ on a hosting platform: two shops on webflow.io are
/// strangers, yet one company answers for both servers.
/// </summary>
public static class RegistrableDomain
{
    /// <summary>
    /// The name the host's owner registered, so ir.acme.com and www.acme.com are one site while
    /// amada.co.jp and toei-anim.co.jp, or two buckets on one storage platform, are two. A host that
    /// is itself a listed suffix (cloudflare.net) is its operator's own site.
    /// </summary>
    public static string Of(string host) => Name(host, platforms: true);

    /// <summary>
    /// The site of whoever runs the server: like <see cref="Of"/>, but every customer of a hosting
    /// platform counts as that platform. For request pacing, bans, and wherever "different" must
    /// hold even when one company uses two of a platform's names.
    /// </summary>
    public static string OperatorOf(string host) => Name(host, platforms: false);

    /// <summary>True when both hosts are one owner's; false for a blank or single-label host.</summary>
    public static bool Share(string hostA, string hostB) =>
        IsDotted(hostA) && IsDotted(hostB) && Of(hostA) == Of(hostB);

    /// <summary><see cref="Share"/> for the company that runs the servers.</summary>
    public static bool ShareOperator(string hostA, string hostB) =>
        IsDotted(hostA) && IsDotted(hostB) && OperatorOf(hostA) == OperatorOf(hostB);

    private static bool IsDotted(string host) => host?.Trim().Trim('.').Contains('.') == true;

    private static string Name(string host, bool platforms)
    {
        if (string.IsNullOrWhiteSpace(host))
            return host;
        var name = host.Trim().Trim('.');
        if (IPAddress.TryParse(name.Trim('[', ']'), out _))
            return name.ToLowerInvariant();
        name = PublicSuffixList.ToAscii(name);

        var list = PublicSuffixList.Current;
        var suffix = list.SuffixStart(name, platforms);
        // Nobody rents "www" from a platform: www.webflow.io is the platform's own front page.
        if (
            suffix == 0
            || suffix == 4
                && name.StartsWith("www.", StringComparison.Ordinal)
                && list.IsPlatform(name[4..])
        )
            return name[suffix..];
        return name[(name.LastIndexOf('.', suffix - 2) + 1)..];
    }
}
