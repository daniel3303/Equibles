using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using Equibles.Core.Documents;
using Equibles.Sec.BusinessLogic;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Turns an ESEF report into the document's retrieval body. The report as served stays on the document as
/// its XBRL envelope; this is the text that chunks and embeds, so it carries no markup and no encoded bytes.
/// </summary>
public static class EsefReportContent
{
    // Most reports start with printable ASCII. Stop at the first non-space without
    // materializing a second, potentially very large, copy of the text.
    internal static bool IsBlank(ReadOnlySpan<byte> content) => SkipWhiteSpace(content).IsEmpty;

    private static ReadOnlySpan<byte> SkipWhiteSpace(ReadOnlySpan<byte> content)
    {
        while (
            Rune.DecodeFromUtf8(content, out var rune, out var length) == OperationStatus.Done
            && Rune.IsWhiteSpace(rune)
        )
            content = content[length..];
        return content;
    }

    /// <summary>
    /// The SHA-256 of a UTF-8 text, or null when it is blank: that two reports share such a text says
    /// nothing about them.
    /// </summary>
    internal static async Task<string> Digest(Stream text, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        var blank = true;
        // The bytes of a character that the end of the last read cut in two.
        var cut = 0;
        int read;
        while ((read = await text.ReadAsync(buffer.AsMemory(cut), cancellationToken)) > 0)
        {
            hash.AppendData(buffer, cut, read);
            if (!blank)
                continue;
            var rest = SkipWhiteSpace(buffer.AsSpan(0, cut + read));
            blank = Rune.DecodeFromUtf8(rest, out _, out _) == OperationStatus.NeedMoreData;
            cut = blank ? rest.Length : 0;
            rest[..cut].CopyTo(buffer);
        }
        return blank && cut == 0 ? null : Convert.ToHexString(hash.GetHashAndReset());
    }

    private const string Marker = "data:";
    private const string Encoded = ";base64,";

    /// <summary>
    /// How much of a report the document conversion takes. Parsing costs about twenty times the input in
    /// live memory and sixty-seven times it in total allocation, both measured, so a report whose readable
    /// half runs past this is never parsed: its text is written as its markup is read
    /// (<see cref="EsefStreamedText"/>), and a report that reader cannot take is stored with an empty body.
    /// It still keeps its envelope and still yields facts.
    /// </summary>
    public const int MaxRetrievalHtmlChars = 16 * 1024 * 1024;

    /// <summary>
    /// True when the report's markup is past <see cref="MaxRetrievalHtmlChars"/>, the one case in which
    /// <see cref="Build"/> may return no body by design rather than because nothing was readable.
    /// </summary>
    public static bool ExceedsRetrievalLimit(string html) =>
        PrepareRetrievalMarkup(html)?.Length > MaxRetrievalHtmlChars;

    // Small reports stay byte-identical; oversized XHTML sheds viewer scripts and unused layout metadata.
    // UTF-8 byte decoders keep a byte-order mark, and an XML reader refuses text that opens with one, so
    // an oversized report kept it and was neither compacted nor read.
    public static string PrepareRetrievalMarkup(string html) =>
        EsefRetrievalMarkup.Compact(
            StripEmbeddedData(html?.StartsWith('\uFEFF') == true ? html[1..] : html),
            MaxRetrievalHtmlChars
        );

    /// <summary>
    /// Drops every encoded payload the report embeds in itself. A European report carries its figures and
    /// its typefaces inline rather than beside it: in one sampled report a font in a style rule was 7.5 MB
    /// of 10.4 MB and the images a further 1.3 MB. None of it is readable text, so it goes before the
    /// document is parsed rather than after.
    /// </summary>
    public static string StripEmbeddedData(string html)
    {
        if (string.IsNullOrEmpty(html))
            return html;
        var builder = new StringBuilder(html.Length);
        var position = 0;
        while (true)
        {
            var marker = html.IndexOf(Marker, position, StringComparison.OrdinalIgnoreCase);
            if (marker <= 0)
                break;
            // An attribute closes on its own quote and a style rule's url() on its bracket. Anything else
            // is prose, and prose is kept.
            var closer = html[marker - 1] switch
            {
                '"' => '"',
                '\'' => '\'',
                '(' => ')',
                _ => '\0',
            };
            var end = closer == '\0' ? -1 : html.IndexOf(closer, marker);
            if (end < 0)
            {
                builder.Append(html, position, marker - position + Marker.Length);
                position = marker + Marker.Length;
                continue;
            }
            // Only an encoded payload is dropped. A quoted phrase is not an image just because it opens
            // with the word.
            if (html.IndexOf(Encoded, marker, end - marker, StringComparison.OrdinalIgnoreCase) < 0)
            {
                builder.Append(html, position, end - position);
                position = end;
                continue;
            }
            builder.Append(html, position, marker - position);
            position = end;
        }
        builder.Append(html, position, html.Length - position);
        return builder.ToString();
    }

    /// <summary>
    /// The report's text, as UTF-8 Markdown. The same two steps the SEC lane applies to a filing, so one
    /// retrieval corpus is written one way; only the envelope selection differs, because an ESEF report
    /// arrives on its own rather than inside a submission.
    /// </summary>
    public static byte[] Build(
        string html,
        ISecDocumentHtmlNormalizer normalizer,
        ISecDocumentHtmlToMarkdownConverter converter
    ) => Build(html, normalizer, converter, out _);

    /// <summary>As <see cref="Build(string, ISecDocumentHtmlNormalizer, ISecDocumentHtmlToMarkdownConverter)"/>, saying whether the markup was past the conversion limit.</summary>
    public static byte[] Build(
        string html,
        ISecDocumentHtmlNormalizer normalizer,
        ISecDocumentHtmlToMarkdownConverter converter,
        out bool pastConversionLimit
    )
    {
        pastConversionLimit = false;
        ArgumentNullException.ThrowIfNull(normalizer);
        ArgumentNullException.ThrowIfNull(converter);
        var stripped = PrepareRetrievalMarkup(html);
        if (string.IsNullOrEmpty(stripped))
            return [];
        if (stripped.Length > MaxRetrievalHtmlChars)
        {
            pastConversionLimit = true;
            return Encoding.UTF8.GetBytes(
                EsefStreamedText.Read(stripped, MaxRetrievalHtmlChars) ?? string.Empty
            );
        }
        var normalized = normalizer.NormalizeFragment(
            XhtmlCompatibility.ExpandEmptyElements(stripped)
        );
        return Encoding.UTF8.GetBytes(converter.Convert(normalized) ?? string.Empty);
    }
}
