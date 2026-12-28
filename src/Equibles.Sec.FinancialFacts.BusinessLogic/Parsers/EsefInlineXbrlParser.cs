using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

// ESEF is XML. The shared HTML parser is also used for tolerant SEC envelopes,
// so only this entry point can establish faithful European namespace evidence.
public static class EsefInlineXbrlParser
{
    public static List<ParsedXbrlFact> Parse(string html) => ParseEnvelope(html).Facts;

    /// <summary>The report's facts and the figures it states unreadably.</summary>
    public static InlineXbrlParseResult ParseEnvelope(string html) =>
        Read(html, out var refusal) ?? throw refusal.ToException();

    /// <summary>The rule that keeps the report's figures unread, or null when they are readable.</summary>
    public static EsefRefusal Refusal(string html)
    {
        Readable(html, out var refusal);
        return refusal;
    }

    public static bool TryParse(string html, out List<ParsedXbrlFact> facts)
    {
        var result = Read(html, out _);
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
        html = Readable(html, out var refusal);
        if (refusal != null)
            throw refusal.ToException();
        return html;
    }

    /// <summary>
    /// The markup the shared parser reads faithfully: the report itself, or a copy with its prefixes told apart when two
    /// of them differ only by letter case.
    /// </summary>
    internal static string Readable(string html, out EsefRefusal refusal)
    {
        // UTF-8 byte decoders preserve the signature; StringReader expects XML text.
        if (html?.StartsWith('\uFEFF') == true)
            html = html[1..];
        if (string.IsNullOrWhiteSpace(html))
        {
            refusal = EsefRefusal.Empty();
            return html;
        }
        refusal = EsefInlineNamespaces.Check(html);
        if (refusal?.MayBeCaseOnly != true)
            return html;
        if (EsefCaseOnlyPrefixes.Separate(html, out var clash) is not { } copy)
        {
            refusal = clash ?? refusal;
            return html;
        }
        refusal = EsefInlineNamespaces.Check(copy);
        return copy;
    }

    private static InlineXbrlParseResult Read(string html, out EsefRefusal refusal)
    {
        html = Readable(html, out refusal);
        if (refusal != null)
            return null;
        return new InlineXbrlParser().ParseEnvelope(html, readPrintedCurrency: true);
    }
}
