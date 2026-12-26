using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

// ESEF is XML. The shared HTML parser is also used for tolerant SEC envelopes,
// so only this entry point can establish faithful European namespace evidence.
public static class EsefInlineXbrlParser
{
    public static List<ParsedXbrlFact> Parse(string html) => Required(Read(html, false)).Facts;

    /// <summary>
    /// The report's facts, the figures it states unreadably and what its printed units say about the money tags.
    /// </summary>
    public static InlineXbrlParseResult ParseEnvelope(string html) => Required(Read(html, true));

    private static InlineXbrlParseResult Required(InlineXbrlParseResult result) =>
        result
        ?? throw new InvalidDataException(
            "ESEF inline namespace bindings cannot be represented faithfully by the parser."
        );

    public static bool TryParse(string html, out List<ParsedXbrlFact> facts)
    {
        var result = Read(html, false);
        facts = result?.Facts ?? [];
        return result != null;
    }

    private static InlineXbrlParseResult Read(string html, bool judgesPrintedMoneyScale)
    {
        // UTF-8 byte decoders preserve the signature; StringReader expects XML text.
        if (html?.StartsWith('\uFEFF') == true)
            html = html[1..];
        if (string.IsNullOrWhiteSpace(html) || !EsefInlineNamespaces.AreUnambiguous(html))
            return null;
        return new InlineXbrlParser().ParseEnvelope(html, judgesPrintedMoneyScale);
    }
}
