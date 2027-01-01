using System.Xml;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

internal static class EsefInlineNamespaces
{
    /// <summary>The rule the report breaks, or null when the shared parser reads its names faithfully.</summary>
    public static EsefRefusal Check(string html)
    {
        var bindings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var measures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var input = new StringReader(html);
            using var reader = XmlReader.Create(
                input,
                new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Ignore,
                    XmlResolver = null,
                    MaxCharactersInDocument = 300 * 1024 * 1024,
                }
            );
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element)
                    continue;
                if (
                    reader.Depth == 0
                    && (
                        reader.LocalName != "html"
                        || reader.NamespaceURI != "http://www.w3.org/1999/xhtml"
                    )
                )
                    return EsefRefusal.WrongRoot();

                // The shared HTML parser has one prefix map for the entire document.
                // A scoped rebinding cannot be represented faithfully in that map, nor can two
                // prefixes that differ only by case until EsefCaseOnlyPrefixes separates them.
                while (reader.MoveToNextAttribute())
                {
                    if (reader.Prefix != "xmlns" && reader.Name != "xmlns")
                        continue;
                    var prefix = reader.Prefix == "xmlns" ? reader.LocalName : "";
                    var value = reader.Value;
                    if (prefix.Length == 0)
                        continue;
                    if (!ValidReservedBinding(prefix, value))
                        return EsefRefusal.ReservedPrefix(prefix);
                    if (bindings.TryGetValue(prefix, out var previous) && previous != value)
                        return EsefRefusal.ReboundPrefix(prefix);
                    bindings[prefix] = value;
                }
                reader.MoveToElement();
                if (!HasSupportedPrefix(reader.Prefix, reader.NamespaceURI, reader.LocalName))
                    return EsefRefusal.AliasedElement(reader.Prefix);
                // The shared parser matches element names in any case.
                if (
                    reader.NamespaceURI == "http://www.xbrl.org/2003/instance"
                    && string.Equals(
                        reader.LocalName,
                        "measure",
                        StringComparison.OrdinalIgnoreCase
                    )
                    && CheckMeasure(reader, measures) is { } unit
                )
                    return unit;
                // The shared parser finds numeric facts by their literal ix prefix, so one
                // reached through a default or aliased inline binding would vanish silently.
                if (
                    IsInlineNamespace(reader.NamespaceURI)
                    && string.Equals(
                        reader.LocalName,
                        "nonFraction",
                        StringComparison.OrdinalIgnoreCase
                    )
                    && !string.Equals(reader.Prefix, "ix", StringComparison.OrdinalIgnoreCase)
                )
                    return EsefRefusal.AliasedElement(reader.Prefix);
                if (
                    string.Equals(reader.Prefix, "ix", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(
                        reader.LocalName,
                        "nonFraction",
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                {
                    var name = reader.GetAttribute("name")?.Split(':');
                    if (name?.Length != 2)
                        return EsefRefusal.InvalidName();
                    if (string.IsNullOrEmpty(reader.LookupNamespace(name[0])))
                        return EsefRefusal.UndeclaredPrefix(name[0]);
                }
            }
            if (!bindings.ContainsKey("ix"))
                return EsefRefusal.MissingBinding("ix");
            return bindings.ContainsKey("xbrli") ? null : EsefRefusal.MissingBinding("xbrli");
        }
        catch (XmlException exception)
        {
            return EsefRefusal.NotXml(exception.Message);
        }
    }

    private static EsefRefusal CheckMeasure(XmlReader reader, Dictionary<string, string> measures)
    {
        var namespaces = ((IXmlNamespaceResolver)reader).GetNamespacesInScope(
            XmlNamespaceScope.All
        );
        using var measure = reader.ReadSubtree();
        measure.MoveToContent();
        var parts = measure.ReadElementContentAsString().Trim().Split(':');
        if (parts.Length != 2 || parts.Any(string.IsNullOrEmpty))
            return EsefRefusal.UnsupportedUnit();
        if (!namespaces.TryGetValue(parts[0], out var ns))
            return EsefRefusal.UndeclaredPrefix(parts[0]);
        if (!IsName(parts[0]) || !IsName(parts[1]))
            return EsefRefusal.UnsupportedUnit();
        // The shared parser drops unit prefixes, so two namespaces sharing a bare name
        // would merge into one unit.
        if (measures.TryGetValue(parts[1], out var previous) && previous != ns)
            return EsefRefusal.UnsupportedUnit(parts[0]);
        measures[parts[1]] = ns;
        // Only these namespaces give that abbreviated unit an unambiguous currency,
        // ratio or share-count identity.
        if (ns == "http://www.xbrl.org/2003/iso4217")
            return null;
        if (ns == "http://www.xbrl.org/2003/instance")
            return parts[1] is "pure" or "shares" ? null : EsefRefusal.UnsupportedUnit(parts[0]);
        // A registry or issuer unit such as utr:tCO2e or an extension's employee keeps its
        // identity without the prefix, unless the bare name would read downstream as a
        // currency code, ratio or share count.
        return ReadsAsReservedUnit(parts[1]) ? EsefRefusal.UnsupportedUnit(parts[0]) : null;
    }

    private static bool IsName(string text)
    {
        try
        {
            XmlConvert.VerifyNCName(text);
            return true;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    // ISO 4217 list one (2026-09-17) plus retired codes ICU still recognises. Readers uppercase units,
    // so a code matches in any case.
    private static readonly HashSet<string> CurrencyCodes = new(
        (
            "AED AFN ALL AMD AOA ARS AUD AWG AZN BAM BBD BDT BHD BIF BMD BND BOB BOV BRL BSD BTN BWP "
            + "BYN BZD CAD CDF CHE CHF CHW CLF CLP CNY COP COU CRC CUP CVE CZK DJF DKK DOP DZD EGP ERN "
            + "ETB EUR FJD FKP GBP GEL GHS GIP GMD GNF GTQ GYD HKD HNL HTG HUF IDR ILS INR IQD IRR ISK "
            + "JMD JOD JPY KES KGS KHR KMF KPW KRW KWD KYD KZT LAK LBP LKR LRD LSL LYD MAD MDL MGA MKD "
            + "MMK MNT MOP MRU MUR MVR MWK MXN MXV MYR MZN NAD NGN NIO NOK NPR NZD OMR PAB PEN PGK PHP "
            + "PKR PLN PYG QAR RON RSD RUB RWF SAR SBD SCR SDG SEK SGD SHP SLE SOS SRD SSP STN SVC SYP "
            + "SZL THB TJS TMT TND TOP TRY TTD TWD TZS UAH UGX USD USN UYI UYU UYW UZS VED VES VND VUV "
            + "WST XAD XAF XAG XAU XBA XBB XBC XBD XCD XCG XDR XOF XPD XPF XPT XSU XTS XUA XXX YER ZAR "
            + "ZMW ZWG ANG BGN BYR CUC HRK MRO SLL STD VEF ZWL"
        ).Split(' '),
        StringComparer.OrdinalIgnoreCase
    );

    private static bool ReadsAsReservedUnit(string name) =>
        name.Equals("pure", StringComparison.OrdinalIgnoreCase)
        || name.Equals("shares", StringComparison.OrdinalIgnoreCase)
        || (name.Length == 3 && name.All(char.IsAsciiLetterUpper))
        || CurrencyCodes.Contains(name);

    // The HTML parser identifies these elements by their literal prefixes, so an element
    // reached through an alias could hide a segment/scenario qualifier and turn it into
    // consolidated evidence. An alias that no element uses is harmless: measure text resolves
    // through declared namespaces. A default inline binding only wraps text blocks:
    // unprefixed numeric facts are refused. A default dimension binding is read only on an
    // explicit member, which the parser resolves through its in-scope default namespace.
    private static bool HasSupportedPrefix(string prefix, string value, string localName)
    {
        var expected = value switch
        {
            "http://www.xbrl.org/2013/inlineXBRL" or "http://www.xbrl.org/2008/inlineXBRL" => "ix",
            "http://www.xbrl.org/2003/instance" => "xbrli",
            "http://xbrl.org/2006/xbrldi" => "xbrldi",
            "http://www.xbrl.org/2003/iso4217" => "iso4217",
            _ => null,
        };
        return expected == null
            || string.Equals(prefix, expected, StringComparison.OrdinalIgnoreCase)
            || (prefix.Length == 0 && IsInlineNamespace(value))
            || (
                prefix.Length == 0
                && value == "http://xbrl.org/2006/xbrldi"
                && string.Equals(localName, "explicitMember", StringComparison.OrdinalIgnoreCase)
            );
    }

    private static bool IsInlineNamespace(string value) =>
        value is "http://www.xbrl.org/2013/inlineXBRL" or "http://www.xbrl.org/2008/inlineXBRL";

    private static bool ValidReservedBinding(string prefix, string value) =>
        prefix.ToLowerInvariant() switch
        {
            "ix" => value
                is "http://www.xbrl.org/2013/inlineXBRL"
                    or "http://www.xbrl.org/2008/inlineXBRL",
            "xbrli" => value == "http://www.xbrl.org/2003/instance",
            "xbrldi" => value == "http://xbrl.org/2006/xbrldi",
            "iso4217" => value == "http://www.xbrl.org/2003/iso4217",
            _ => true,
        };
}
