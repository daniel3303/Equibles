using System.Net;
using System.Net.Sockets;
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
    public static bool Share(string hostA, string hostB) => Same(Of(hostA), Of(hostB));

    /// <summary><see cref="Share"/> for the company that runs the servers.</summary>
    public static bool ShareOperator(string hostA, string hostB) =>
        Same(OperatorOf(hostA), OperatorOf(hostB));

    private static bool Same(string nameA, string nameB) =>
        nameA == nameB
        && (nameA?.Contains('.') == true || Uri.CheckHostName(nameA) == UriHostNameType.IPv6);

    private static string Name(string host, bool platforms)
    {
        if (string.IsNullOrWhiteSpace(host))
            return host;
        var name = host.Trim().Trim('.');
        // One address has several spellings. A dotted number that is not four parts is no address
        // here, though the parser would read "1.2" as 1.0.0.2.
        if (
            IPAddress.TryParse(name, out var address)
            && (
                address.AddressFamily == AddressFamily.InterNetworkV6
                || name.Count(c => c == '.') == 3
            )
        )
            return address.ToString();
        name = PublicSuffixList.ToAscii(name);

        // A listed name owns nothing under it by its name alone, "www" included: a platform's
        // www name can be a customer's like any other.
        var suffix = PublicSuffixList.Current.SuffixStart(name, platforms);
        return suffix == 0 ? name : name[(name.LastIndexOf('.', suffix - 2) + 1)..];
    }
}
