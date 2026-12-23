using System.Globalization;

namespace Equibles.Core.Domains;

/// <summary>
/// The public suffix list (publicsuffix.org): the names under which strangers register names of
/// their own. Its first part lists the registries' suffixes (co.jp, bank.in), its second the
/// platforms that hand a name to each customer (cloudfront.net, webflow.io).
/// </summary>
internal sealed class PublicSuffixList
{
    private const string Resource = "Equibles.Core.Domains.public_suffix_list.dat";
    private const string PlatformPart = "===BEGIN PRIVATE DOMAINS===";
    private static readonly IdnMapping Idn = new();
    private static readonly Lazy<PublicSuffixList> Loaded = new(Load);

    private readonly HashSet<string> _registries = new(StringComparer.Ordinal);
    private readonly HashSet<string> _platforms = new(StringComparer.Ordinal);

    public static PublicSuffixList Current => Loaded.Value;

    /// <summary>How the copy opens: its first line carries the day it was taken.</summary>
    public string FirstLine { get; private init; }

    /// <summary>
    /// Where the public suffix of a lower-case ASCII host starts, 0 when the whole host is one. An
    /// unlisted ending counts as a suffix of one label.
    /// </summary>
    public int SuffixStart(string host, bool platforms)
    {
        for (var start = 0; ; )
        {
            var candidate = host[start..];
            var next = host.IndexOf('.', start) + 1;
            if (next == 0)
                return start;
            if (Lists("!" + candidate, platforms))
                return next;
            if (Lists(candidate, platforms) || Lists("*." + host[next..], platforms))
                return start;
            start = next;
        }
    }

    public bool IsPlatform(string host) => _platforms.Contains(host);

    /// <summary>The ASCII spelling the rules are compared in.</summary>
    public static string ToAscii(string name)
    {
        try
        {
            return Idn.GetAscii(name).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            // Not a name IDNA accepts (an empty or overlong label): compared as it is written.
            return name.ToLowerInvariant();
        }
    }

    private bool Lists(string rule, bool platforms) =>
        _registries.Contains(rule) || platforms && _platforms.Contains(rule);

    private static PublicSuffixList Load()
    {
        using var stream = typeof(PublicSuffixList).Assembly.GetManifestResourceStream(Resource);
        using var reader = new StreamReader(stream);
        var list = new PublicSuffixList { FirstLine = reader.ReadLine() };
        var part = list._registries;
        while (reader.ReadLine() is { } line)
        {
            if (line.Contains(PlatformPart, StringComparison.Ordinal))
                part = list._platforms;
            var rule = line.Trim();
            if (rule.Length > 0 && !rule.StartsWith("//", StringComparison.Ordinal))
                part.Add(AsciiRule(rule));
        }
        return list;
    }

    private static string AsciiRule(string rule)
    {
        var name = rule.TrimStart('!');
        var wildcard = name.StartsWith("*.", StringComparison.Ordinal);
        return (rule[0] == '!' ? "!" : "") + (wildcard ? "*." + ToAscii(name[2..]) : ToAscii(name));
    }
}
