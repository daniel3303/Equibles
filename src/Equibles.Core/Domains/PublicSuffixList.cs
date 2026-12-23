using System.Globalization;
using System.Text.RegularExpressions;

namespace Equibles.Core.Domains;

/// <summary>
/// The public suffix list (publicsuffix.org): the names under which strangers register names of
/// their own. Its first part lists the registries' suffixes (co.jp, bank.in), its second the
/// platforms that hand a name to each customer (cloudfront.net, webflow.io).
/// </summary>
internal sealed partial class PublicSuffixList
{
    private const string Resource = "Equibles.Core.Domains.public_suffix_list.dat";

    // The lines that open and close the two parts, in the order they must come.
    private static readonly string[] Marks =
    [
        "// ===BEGIN ICANN DOMAINS===",
        "// ===END ICANN DOMAINS===",
        "// ===BEGIN PRIVATE DOMAINS===",
        "// ===END PRIVATE DOMAINS===",
    ];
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
        return Read(reader);
    }

    /// <summary>
    /// Refuses an incomplete or damaged list: a missing part or rule would silently make strangers
    /// one owner, or one platform many.
    /// </summary>
    internal static PublicSuffixList Read(TextReader reader)
    {
        var list = new PublicSuffixList { FirstLine = reader.ReadLine() };
        HashSet<string>[] parts = [list._registries, list._platforms];
        var passed = 0;
        for (var number = 2; reader.ReadLine() is { } text; number++)
        {
            var line = text.Trim();
            if (line.StartsWith("// ===", StringComparison.Ordinal))
            {
                if (passed == Marks.Length || line != Marks[passed])
                    throw Damaged($"line {number} is out of place: {line}");
                passed++;
                if (passed % 2 == 0 && parts[passed / 2 - 1].Count == 0)
                    throw Damaged($"the part that ends on line {number} is empty");
            }
            else if (line.Length > 0 && !line.StartsWith("//", StringComparison.Ordinal))
            {
                var rule = AsciiRule(line);
                if (passed % 2 == 0 || !RuleShape().IsMatch(rule))
                    throw Damaged($"line {number} is no rule of a part: {line}");
                parts[passed / 2].Add(rule);
            }
        }
        return passed == Marks.Length ? list : throw Damaged("it ends early");
    }

    private static InvalidDataException Damaged(string what) =>
        new($"The public suffix list is damaged: {what}");

    [GeneratedRegex(@"^(!|\*\.)?[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)*$")]
    private static partial Regex RuleShape();

    private static string AsciiRule(string rule)
    {
        var prefix =
            rule[0] == '!' ? "!"
            : rule.StartsWith("*.", StringComparison.Ordinal) ? "*."
            : "";
        return prefix + ToAscii(rule[prefix.Length..]);
    }
}
