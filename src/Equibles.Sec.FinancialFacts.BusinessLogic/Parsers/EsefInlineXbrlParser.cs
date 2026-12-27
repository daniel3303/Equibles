using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

// ESEF is XML. The shared HTML parser is also used for tolerant SEC envelopes,
// so only this entry point can establish faithful European namespace evidence.
public static class EsefInlineXbrlParser
{
    public static List<ParsedXbrlFact> Parse(string html) => ParseEnvelope(html).Facts;

    /// <summary>The report's facts and the figures it states unreadably.</summary>
    public static InlineXbrlParseResult ParseEnvelope(string html) =>
        Read(html)
        ?? throw new InvalidDataException(
            "ESEF inline namespace bindings cannot be represented faithfully by the parser."
        );

    public static bool TryParse(string html, out List<ParsedXbrlFact> facts)
    {
        var result = Read(html);
        facts = result?.Facts ?? [];
        return result != null;
    }

    /// <summary>
    /// What the report's printed units say about the scale of its money tags. Reading its facts does not judge them.
    /// </summary>
    public static PrintedMoneyScaleReading JudgePrintedMoneyScale(
        string html,
        CancellationToken cancellationToken
    ) => new InlineXbrlParser().JudgePrintedMoneyScale(CheckedMarkup(html), cancellationToken);

    public static PrintedPerShareReading ObservePerShare(
        string html,
        string issuerLei,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new InlineXbrlParser().ObservePerShare(
            CheckedMarkup(html),
            issuerLei,
            cancellationToken
        );
    }

    private static string CheckedMarkup(string html)
    {
        if (html?.StartsWith('\uFEFF') == true)
            html = html[1..];
        if (string.IsNullOrWhiteSpace(html) || !EsefInlineNamespaces.AreUnambiguous(html))
            throw new InvalidDataException(
                "The report is empty or its namespace bindings are ambiguous."
            );
        return html;
    }

    private static InlineXbrlParseResult Read(string html)
    {
        // UTF-8 byte decoders preserve the signature; StringReader expects XML text.
        if (html?.StartsWith('\uFEFF') == true)
            html = html[1..];
        if (string.IsNullOrWhiteSpace(html) || !EsefInlineNamespaces.AreUnambiguous(html))
            return null;
        return new InlineXbrlParser().ParseEnvelope(html);
    }
}
