using System.Text.RegularExpressions;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// The prefixes the shared parser gives a fixed meaning, and the namespaces that are authoritatively that vocabulary. A
/// host publishes several taxonomies, so a taxonomy is known by its whole address with its release, never by its host.
/// </summary>
internal static partial class StandardXbrlPrefixes
{
    private static readonly Dictionary<string, Func<string, bool>> Owners = new(
        StringComparer.OrdinalIgnoreCase
    )
    {
        ["ix"] = ns =>
            ns is "http://www.xbrl.org/2013/inlineXBRL" or "http://www.xbrl.org/2008/inlineXBRL",
        ["xbrli"] = ns => ns == "http://www.xbrl.org/2003/instance",
        ["xbrldi"] = ns => ns == "http://xbrl.org/2006/xbrldi",
        ["iso4217"] = ns => ns == "http://www.xbrl.org/2003/iso4217",
        ["xsi"] = ns => ns == "http://www.w3.org/2001/XMLSchema-instance",
        ["ifrs-full"] = ns => IfrsFull().IsMatch(ns),
        ["us-gaap"] = ns => UsGaap().IsMatch(ns),
        ["srt"] = ns => Srt().IsMatch(ns),
        ["dei"] = ns => Dei().IsMatch(ns),
        ["invest"] = ns => Invest().IsMatch(ns),
    };

    /// <summary>The prefixes in the spelling the parser compares.</summary>
    public static IEnumerable<string> Names => Owners.Keys;

    public static bool IsStandard(string prefix) => Owners.ContainsKey(prefix);

    /// <summary>Whether the namespace is the vocabulary the prefix stands for.</summary>
    public static bool Owns(string prefix, string namespaceUri) =>
        Owners.TryGetValue(prefix, out var owns) && owns(namespaceUri);

    [GeneratedRegex(@"\Ahttps?://xbrl\.ifrs\.org/taxonomy/\d{4}(-\d{2}-\d{2})?/ifrs-full\z")]
    private static partial Regex IfrsFull();

    [GeneratedRegex(@"\Ahttps?://fasb\.org/us-gaap/\d{4}(q\d|-\d{2}-\d{2})?\z")]
    private static partial Regex UsGaap();

    [GeneratedRegex(@"\Ahttps?://fasb\.org/srt/\d{4}(q\d|-\d{2}-\d{2})?\z")]
    private static partial Regex Srt();

    [GeneratedRegex(@"\Ahttps?://xbrl\.sec\.gov/dei/\d{4}(q\d|-\d{2}-\d{2})?\z")]
    private static partial Regex Dei();

    [GeneratedRegex(@"\Ahttps?://xbrl\.sec\.gov/invest/\d{4}(q\d|-\d{2}-\d{2})?\z")]
    private static partial Regex Invest();
}
