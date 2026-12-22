using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Equibles.Core.Documents;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.BusinessLogic;

public static class SecDocumentEnvelopeParser
{
    // Cap on a surfaced image filename, matching the DocumentImage.FileName column. The stitcher
    // skips longer names so the stored lookup key always equals the name left in the as-filed HTML.
    private const int MaxImageFileNameLength = 256;

    private const string DocumentStartTag = "<DOCUMENT>";
    private const string DocumentEndTag = "</DOCUMENT>";
    private const string TextStartTag = "<TEXT>";
    private const string TextEndTag = "</TEXT>";
    private const string XbrlWrapperTag = "<XBRL>";

    /// <summary>
    /// The largest inline document set captured whole, matching the fact parser's envelope
    /// ceiling; a larger set keeps only its primary so its cover still parses.
    /// </summary>
    public const long MaxInlineDocumentSetBytes = 50 * 1024 * 1024;

    private static readonly string[] InlineDocumentExtensions = [".htm", ".html", ".xhtml"];
    private const string FilingFeeExhibitType = "EX-FILING FEES";

    /// <summary>
    /// Some SEC filings (typically &lt;PAPER&gt; 6-K submissions and other digitized filings) are
    /// stored as an SGML envelope wrapping a single uuencoded PDF rather than HTML. The HTML
    /// normalizer rejects these by filename, leaving no extractable content. This method spots
    /// the PDF so the caller can fetch the standalone PDF artifact directly from
    /// /Archives/edgar/data/{cik}/{accession}/{filename}.
    /// </summary>
    /// <returns>True when a PDF filename was found; the filename is written to <paramref name="filename"/>.</returns>
    public static bool TryExtractPaperPdfFilename(string envelope, out string filename)
    {
        filename = string.Empty;

        foreach (var block in EnumerateDocumentBlocks(envelope))
        {
            if (!TryExtractSgmlTagValue(block, "FILENAME", out var candidate))
                continue;
            if (!candidate.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!IsSafeFilename(candidate))
                continue;

            filename = candidate;
            return true;
        }

        return false;
    }

    /// <summary>Whether <paramref name="filename"/> names the submission's primary document, its first block.</summary>
    public static bool IsPrimaryDocument(string envelope, string filename)
    {
        var primary = EnumerateDocumentBlocks(envelope).FirstOrDefault();
        return primary != null
            && TryExtractSgmlTagValue(primary, "FILENAME", out var primaryName)
            && string.Equals(primaryName, filename, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Extracts the raw XBRL envelope from a full SEC submission (the <c>{accession}.txt</c>
    /// file). Prefers the inline iXBRL document set, every document carrying inline markers
    /// joined primary first; when no document carries inline XBRL it falls back to the
    /// standalone XBRL instance — the <c>&lt;DOCUMENT&gt;</c> whose SGML <c>&lt;TYPE&gt;</c>
    /// ends in <c>.INS</c> (e.g. <c>EX-101.INS</c>). Reading the envelope already fetched for
    /// ingest means no extra EDGAR round-trip.
    /// </summary>
    /// <returns>True when an XBRL envelope was found; otherwise the filing carries no XBRL.</returns>
    public static bool TryExtractXbrlEnvelope(
        string envelope,
        string primaryDocumentFileName,
        out XbrlType type,
        out string sourceFileName,
        out string content
    )
    {
        type = default;
        sourceFileName = string.Empty;
        content = string.Empty;

        if (string.IsNullOrEmpty(envelope))
            return false;

        var inlineDocuments = new List<(string FileName, string Body, bool IsSetMember)>();
        string standaloneFileName = null;
        string standaloneBody = null;

        foreach (var block in EnumerateDocumentBlocks(envelope))
        {
            TryExtractSgmlTagValue(block, "FILENAME", out var blockFileName);
            primaryDocumentFileName ??= blockFileName;
            TryExtractSgmlTagValue(block, "TYPE", out var blockType);
            var isInstance = blockType.EndsWith(".INS", StringComparison.OrdinalIgnoreCase);

            // The filing-fee exhibit is fee metadata tagged in its own taxonomy, never the filing.
            if (
                SecSgmlEnvelope.TryGetTagLine(block, "TYPE", out var typeLine)
                && typeLine.Equals(FilingFeeExhibitType, StringComparison.OrdinalIgnoreCase)
            )
                continue;

            // Every markup block carrying inline markers belongs to the filing's one inline
            // document set. A uuencoded image or PDF can spell "<IX:" by chance, and taking it for
            // inline XBRL stores the binary as the capture and hides that the filing has none. The
            // cheap pre-check on the raw block avoids materializing bodies for other exhibits.
            // In an instance or its companion XBRL files, ix can be an issuer taxonomy prefix. EDGAR
            // puts the same <XBRL> wrapper around those and around an inline document, so the
            // wrapped root element decides, never the wrapper.
            if (
                !isInstance
                && ContainsInlineXbrl(block)
                && TryExtractTextBody(block, out var inlineBody)
                && !IsWrappedXbrlFile(inlineBody)
                && !IsUuencoded(inlineBody)
                && ContainsInlineXbrl(inlineBody)
            )
            {
                inlineDocuments.Add(
                    (
                        blockFileName,
                        inlineBody,
                        IsPrimary(blockFileName, primaryDocumentFileName)
                            || IsInlineDocumentFileName(blockFileName)
                    )
                );
            }

            // Older filings ship the instance as a separate EX-10x.INS document. Remember the
            // first one in case no block carries inline XBRL.
            if (
                standaloneBody == null
                && isInstance
                && TryExtractTextBody(block, out var instanceBody)
            )
            {
                standaloneFileName = blockFileName;
                standaloneBody = instanceBody;
            }
        }

        if (inlineDocuments.Count > 0)
        {
            // The named primary (or the first SGML document when unnamed) leads if it has tags;
            // a filing with an untagged cover takes its first tagged exhibit.
            var members = inlineDocuments.Where(document => document.IsSetMember).ToList();
            if (members.Count == 0)
                members = [inlineDocuments[0]];
            var primary = Math.Max(
                members.FindIndex(document =>
                    IsPrimary(document.FileName, primaryDocumentFileName)
                ),
                0
            );
            type = XbrlType.InlineIxbrl;
            sourceFileName = members[primary].FileName ?? string.Empty;
            content = JoinDocumentSet(
                members.Select(document => document.Body).ToList(),
                primary,
                MaxInlineDocumentSetBytes
            );
            return true;
        }

        if (standaloneBody != null)
        {
            type = XbrlType.StandaloneXbrl;
            sourceFileName = standaloneFileName ?? string.Empty;
            content = standaloneBody;
            return true;
        }

        return false;
    }

    private static bool IsPrimary(string fileName, string primaryDocumentFileName) =>
        !string.IsNullOrEmpty(primaryDocumentFileName)
        && string.Equals(fileName, primaryDocumentFileName, StringComparison.OrdinalIgnoreCase);

    private static bool IsInlineDocumentFileName(string fileName) =>
        !string.IsNullOrEmpty(fileName)
        && InlineDocumentExtensions.Any(extension =>
            fileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
        );

    // A 40-F or 6-K often tags only its cover in the primary and its statements in an exhibit;
    // the set is captured whole, primary first, so one parse reads every fact. Each document's
    // empty XHTML elements are expanded first, since the joined roots are no longer one XML document.
    internal static string JoinDocumentSet(List<string> bodies, int primary, long maxBytes)
    {
        if (bodies.Count == 1)
            return bodies[0];

        var ordered = bodies
            .Select((body, index) => (body, index))
            .OrderBy(entry => entry.index == primary ? 0 : 1)
            .ThenBy(entry => entry.index)
            .Select(entry => XhtmlCompatibility.ExpandEmptyElements(entry.body))
            .ToList();
        var bytes = ordered.Sum(body => (long)Encoding.UTF8.GetByteCount(body)) + ordered.Count - 1;
        return bytes <= maxBytes ? string.Join('\n', ordered) : bodies[primary];
    }

    /// <summary>
    /// True when the document carries inline XBRL — the <c>ix</c> namespace declaration or
    /// any element in that namespace.
    /// </summary>
    public static bool ContainsInlineXbrl(string content)
    {
        if (string.IsNullOrEmpty(content))
            return false;

        return content.Contains("xmlns:ix=", StringComparison.OrdinalIgnoreCase)
            || content.Contains("<ix:", StringComparison.OrdinalIgnoreCase);
    }

    // An instance, schema or linkbase inside EDGAR's <XBRL> wrapper: anything whose root element
    // is not html, the only root an inline XBRL document can have.
    private static bool IsWrappedXbrlFile(string body)
    {
        if (!body.StartsWith(XbrlWrapperTag, StringComparison.OrdinalIgnoreCase))
            return false;

        var markup = body.AsSpan(XbrlWrapperTag.Length).TrimStart(" \t\r\n\uFEFF");
        while (markup.StartsWith("<?") || markup.StartsWith("<!"))
        {
            var terminator =
                markup.StartsWith("<?") ? "?>"
                : markup.StartsWith("<!--") ? "-->"
                : ">";
            var end = markup.IndexOf(terminator, StringComparison.Ordinal);
            if (end < 0)
                return true;
            markup = markup[(end + terminator.Length)..].TrimStart();
        }

        if (!markup.StartsWith("<"))
            return true;
        var name = markup[1..];
        var nameEnd = name.IndexOfAny(" \t\r\n/>");
        if (nameEnd >= 0)
            name = name[..nameEnd];
        name = name[(name.IndexOf(':') + 1)..];
        return !name.Equals("html", StringComparison.OrdinalIgnoreCase);
    }

    // EDGAR can nest a PDF wrapper inside TEXT before the uuencode header. The header, rather
    // than the filename or wrapper alone, distinguishes the encoded bytes from real markup.
    private static bool IsUuencoded(string body)
    {
        const string pdfWrapper = "<PDF>";
        var encoded = body.AsSpan();
        if (encoded.StartsWith(pdfWrapper, StringComparison.OrdinalIgnoreCase))
            encoded = encoded[pdfWrapper.Length..].TrimStart();

        if (!encoded.StartsWith("begin ", StringComparison.Ordinal))
            return false;
        var mode = encoded[6..];
        var digits = 0;
        while (digits < mode.Length && char.IsAsciiDigit(mode[digits]))
            digits++;
        return digits >= 3 && digits < mode.Length && mode[digits] == ' ';
    }

    /// <summary>
    /// Enumerates the named files in a complete EDGAR SGML submission while preserving the
    /// source-stated type, sequence, description, and document boundary. Unsafe or unnamed
    /// filenames are refused because callers use the name to build an SEC artifact URL.
    /// </summary>
    public static IReadOnlyList<SecFilingArtifactDescriptor> EnumerateArtifacts(
        string envelope,
        string primaryDocumentFileName = null
    )
    {
        var artifacts = new List<SecFilingArtifactDescriptor>();
        foreach (var block in EnumerateDocumentBlocks(envelope))
        {
            if (!TryExtractSgmlTagValue(block, "FILENAME", out var fileName))
                continue;
            if (!IsSafeFilename(fileName))
                continue;
            if (!SecSgmlEnvelope.TryGetTagLine(block, "TYPE", out var type) || type.Length == 0)
                continue;

            TryExtractSgmlTagValue(block, "SEQUENCE", out var sequence);
            var sequenceNumber = int.TryParse(sequence, out var parsedSequence)
                ? parsedSequence
                : (int?)null;
            SecSgmlEnvelope.TryGetTagLine(block, "DESCRIPTION", out var description);
            TryExtractTextBody(block, out var body);

            artifacts.Add(
                new SecFilingArtifactDescriptor(
                    fileName,
                    type,
                    sequence,
                    sequenceNumber,
                    description,
                    body,
                    block,
                    !string.IsNullOrEmpty(primaryDocumentFileName)
                        && string.Equals(
                            fileName,
                            primaryDocumentFileName,
                            StringComparison.OrdinalIgnoreCase
                        )
                )
            );
        }

        if (artifacts.Count > 0 && !artifacts.Exists(artifact => artifact.IsPrimary))
        {
            var first = artifacts[0];
            artifacts[0] = new SecFilingArtifactDescriptor(
                first.FileName,
                first.Type,
                first.Sequence,
                first.SequenceNumber,
                first.Description,
                first.Body,
                first.RawBlock,
                isPrimary: true
            );
        }

        return artifacts;
    }

    // Walks the SGML envelope yielding each <DOCUMENT>...</DOCUMENT> block verbatim. Stops at
    // the first unterminated block, matching EDGAR's well-formed-or-nothing guarantee.
    private static IEnumerable<string> EnumerateDocumentBlocks(string envelope)
    {
        if (string.IsNullOrEmpty(envelope))
            yield break;

        var pos = 0;
        while (pos < envelope.Length)
        {
            var blockStart = envelope.IndexOf(
                DocumentStartTag,
                pos,
                StringComparison.OrdinalIgnoreCase
            );
            if (blockStart == -1)
                yield break;

            var blockEnd = envelope.IndexOf(
                DocumentEndTag,
                blockStart,
                StringComparison.OrdinalIgnoreCase
            );
            if (blockEnd == -1)
                yield break;

            yield return envelope.Substring(
                blockStart,
                blockEnd - blockStart + DocumentEndTag.Length
            );
            pos = blockEnd + DocumentEndTag.Length;
        }
    }

    // Returns the document body between <TEXT> and </TEXT>. The body may itself be large
    // (a full iXBRL primary document), so the substring is taken span-wise without copying tags.
    private static bool TryExtractTextBody(string block, out string body)
    {
        body = string.Empty;

        var start = block.IndexOf(TextStartTag, StringComparison.OrdinalIgnoreCase);
        if (start == -1)
            return false;

        var bodyStart = start + TextStartTag.Length;
        var end = block.LastIndexOf(TextEndTag, StringComparison.OrdinalIgnoreCase);
        if (end == -1 || end < bodyStart)
            return false;

        body = block.Substring(bodyStart, end - bodyStart).Trim();
        return body.Length > 0;
    }

    // Filename flows from an untrusted envelope body into a URL. EDGAR filenames are always
    // bare names ([A-Za-z0-9._-]+); reject anything that could traverse paths or escape the
    // expected directory even though the host is already locked to www.sec.gov.
    private static bool IsSafeFilename(string value)
    {
        if (value.Length == 0)
            return false;
        if (value[0] == '.')
            return false;
        // Enforce the bare-name allowlist rather than blocklisting only literal
        // separators: a name containing '%' (URL-encoded '../' = %2e%2e%2f) is
        // not a bare name and the remote server decodes it back to a traversal.
        foreach (var ch in value)
        {
            if (!IsBareNameChar(ch))
                return false;
        }
        return true;
    }

    private static bool IsBareNameChar(char ch)
    {
        return char.IsAsciiLetterOrDigit(ch) || ch == '.' || ch == '_' || ch == '-';
    }

    private static bool TryExtractSgmlTagValue(string block, string tagName, out string value) =>
        SecSgmlEnvelope.TryGetTagValue(block, tagName, out value);

    /// <summary>
    /// Builds a single "as-filed" HTML page from a full SEC submission envelope: the primary
    /// document followed by each displayable exhibit (a registered form or <c>EX-* &lt; 100</c>),
    /// each wrapped in an anchored <c>&lt;section&gt;</c>, with intra-filing links to those
    /// exhibits rewritten to in-page anchors. This lets the document viewer show the WHOLE
    /// filing — e.g. an 8-K cover page PLUS its Exhibit 99.1 press release — so a citation
    /// grounded in an exhibit resolves on the page and the cover page's exhibit links scroll
    /// in-page instead of dead-ending on a file we don't host. Reads only the in-hand submission,
    /// so it costs no extra EDGAR round-trip.
    /// </summary>
    /// <returns>
    /// True for a periodic report's HTML primary or a primary with a displayable exhibit;
    /// false when the submission has neither supported original shape.
    /// </returns>
    public static bool TryBuildAsFiledHtml(
        string envelope,
        string primaryDocumentFileName,
        out string content
    ) => TryBuildAsFiledHtml(envelope, primaryDocumentFileName, out content, out _);

    /// <summary>
    /// As <see cref="TryBuildAsFiledHtml(string,string,out string)"/>, but also surfaces the bare
    /// relative filenames of the images the stitched page references (e.g. an 8-K investor-deck's
    /// slide JPGs and the cover-page logo). Each such <c>&lt;img src&gt;</c> is normalized in the
    /// stored HTML to its bare filename so the viewer can rewrite it to a same-origin proxy by
    /// (document, filename); the caller downloads these from EDGAR and stores them. Inline
    /// <c>data:</c> images and non-image references are left untouched and not surfaced.
    /// </summary>
    public static bool TryBuildAsFiledHtml(
        string envelope,
        string primaryDocumentFileName,
        out string content,
        out IReadOnlyList<string> imageFileNames
    )
    {
        content = string.Empty;
        imageFileNames = [];
        if (string.IsNullOrEmpty(envelope))
            return false;

        var docs = new List<AsFiledBlock>();
        foreach (var block in EnumerateDocumentBlocks(envelope))
        {
            // The whole TYPE line: a multi-word form ("SC TO-T", "DEF 14A") read as its first
            // word never resolves.
            if (
                !SecSgmlEnvelope.TryGetTagLine(block, "TYPE", out var blockType)
                || string.IsNullOrEmpty(blockType)
                || !IsDisplayableDocumentType(blockType)
            )
                continue;

            TryExtractSgmlTagValue(block, "FILENAME", out var blockFileName);
            if (!IsHtmlFilename(blockFileName))
                continue;
            if (!TryExtractTextBody(block, out var body))
                continue;

            var isPrimary =
                !string.IsNullOrEmpty(primaryDocumentFileName)
                && string.Equals(
                    blockFileName,
                    primaryDocumentFileName,
                    StringComparison.OrdinalIgnoreCase
                );
            var isExhibit = blockType.StartsWith("EX-", StringComparison.OrdinalIgnoreCase);
            docs.Add(new AsFiledBlock(blockFileName, blockType, body, isPrimary, isExhibit));
        }

        var primary =
            docs.FirstOrDefault(d => d.IsPrimary && !d.IsExhibit)
            ?? docs.FirstOrDefault(d => !d.IsExhibit);
        if (primary == null)
            return false;

        // A standalone form needs its page even when no HTML exhibit is attached.
        var standalonePrimary = AsFiledHtmlDocumentTypes.Standalone.Contains(
            RegisteredTypeOf(primary.Type)
        );
        if (!standalonePrimary && (docs.Count < 2 || !docs.Exists(d => d.IsExhibit)))
            return false;

        // A backfill may know only the accession; EDGAR puts the primary form before exhibits.
        primary.IsPrimary = true;

        // Primary leads, exhibits follow in envelope order. Assign stable section ids and map
        // each filename to its section so links into the filing can target it.
        docs = docs.OrderByDescending(d => d.IsPrimary).ToList();
        var sectionByFile = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < docs.Count; i++)
        {
            docs[i].SectionId = $"asfiled-{i}";
            if (!string.IsNullOrEmpty(docs[i].FileName))
                sectionByFile[docs[i].FileName] = docs[i].SectionId;
        }

        var parser = new HtmlParser(
            new HtmlParserOptions { IsAcceptingCustomElementsEverywhere = true }
        );
        var head = new StringBuilder();
        var sections = new StringBuilder();
        var images = new List<string>();
        var seenImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var doc in docs)
        {
            var parsed = parser.ParseDocument(doc.Body);

            // Most SEC formatting is inline style attributes (kept on the elements when we take
            // the body inner HTML); hoist any explicit <head><style> blocks so they survive too.
            // The stitched documents share one cascade, so an exhibit's styles can in principle
            // restyle the cover-page section — acceptable inside the script-free sandboxed frame
            // this is served into (display only; no script/network via the page's CSP).
            if (parsed.Head != null)
            {
                foreach (var style in parsed.Head.QuerySelectorAll("style"))
                    head.Append(style.OuterHtml);
            }

            RewriteIntraFilingLinks(parsed, sectionByFile);
            CollectAndNormalizeImages(parsed, images, seenImages);

            sections.Append("<section id=\"").Append(doc.SectionId).Append('"');
            sections.Append(" data-asfiled-type=\"").Append(Escape(doc.Type)).Append('"');
            sections.Append(" data-asfiled-file=\"").Append(Escape(doc.FileName)).Append("\">");
            sections.Append(parsed.Body?.InnerHtml ?? string.Empty);
            sections.Append("</section>");
        }

        content =
            "<!DOCTYPE html><html><head><meta charset=\"utf-8\">"
            + head
            + "</head><body>"
            + sections
            + "</body></html>";
        imageFileNames = images;
        return true;
    }

    // Surfaces the images the page references and rewrites each such <img src> to the bare EDGAR
    // filename. A filing references its images by a relative name pointing at the SEC submission
    // folder (e.g. "ebs2026-03x31deck001.jpg"); normalizing to the bare name lets the viewer match
    // an image to its stored blob by (document, filename) however the filing wrote the src. Inline
    // data: images are left untouched (the viewer serves those directly); anything that isn't a
    // safe bare image filename is left as-is and not surfaced (the viewer drops the broken hotlink).
    private static void CollectAndNormalizeImages(
        IDocument document,
        List<string> imageFileNames,
        HashSet<string> seen
    )
    {
        foreach (var img in document.QuerySelectorAll("img[src]"))
        {
            var src = img.GetAttribute("src");
            if (
                string.IsNullOrEmpty(src)
                || src.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            )
                continue;

            var fileName = HrefFileName(src);
            if (
                fileName == null
                || fileName.Length > MaxImageFileNameLength
                || !IsSafeFilename(fileName)
                || !IsImageFilename(fileName)
            )
                continue;

            img.SetAttribute("src", fileName);
            if (seen.Add(fileName))
                imageFileNames.Add(fileName);
        }
    }

    private static bool IsImageFilename(string filename) =>
        filename.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
        || filename.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
        || filename.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
        || filename.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);

    // Rewrites every intra-filing anchor — one whose href resolves to a filename we kept as a
    // section — to the in-page fragment for that section, so the cover page's "Exhibit 99.1"
    // link scrolls to the stitched exhibit instead of pointing at a file we don't host.
    private static void RewriteIntraFilingLinks(
        IDocument document,
        IReadOnlyDictionary<string, string> sectionByFile
    )
    {
        foreach (var anchor in document.QuerySelectorAll("a[href]"))
        {
            var href = anchor.GetAttribute("href");
            if (string.IsNullOrEmpty(href) || href.StartsWith('#'))
                continue;

            var fileName = HrefFileName(href);
            if (fileName != null && sectionByFile.TryGetValue(fileName, out var section))
                anchor.SetAttribute("href", "#" + section);
        }
    }

    // The bare filename an href points at: drop any query/fragment, take the last path segment.
    // Handles a bare relative name ("ex99-1.htm"), a relative path ("./ex99-1.htm") and an
    // absolute EDGAR URL that self-references the same filing.
    private static string HrefFileName(string href)
    {
        var cut = href.IndexOfAny(['?', '#']);
        if (cut >= 0)
            href = href.Substring(0, cut);

        var slash = href.LastIndexOf('/');
        var name = slash >= 0 ? href.Substring(slash + 1) : href;
        return string.IsNullOrEmpty(name) ? null : name;
    }

    // Whether an SGML <TYPE> line names a document we render in the as-filed view: a registered
    // form (the primary) or a numbered exhibit below 100 (EX-99.1 etc.). Mirrors the allow rule
    // the markdown normalizer uses so the two representations cover the same documents.
    private static bool IsDisplayableDocumentType(string documentTypeLine)
    {
        if (RegisteredTypeOf(documentTypeLine) != null)
            return true;

        var tokens = documentTypeLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var documentType = tokens.Length > 0 ? tokens[0] : documentTypeLine;
        if (documentType.StartsWith("EX-", StringComparison.OrdinalIgnoreCase))
        {
            var exNumber = documentType.Substring(3).Split('.')[0];
            if (int.TryParse(exNumber, out var number) && number < 100)
                return true;
        }

        return false;
    }

    // The registered type a TYPE line names: its longest leading run of tokens that is a display name.
    private static DocumentType RegisteredTypeOf(string documentTypeLine)
    {
        var tokens = documentTypeLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var take = tokens.Length; take >= 1; take--)
        {
            var type = DocumentType.FromDisplayName(string.Join(' ', tokens[..take]));
            if (type != null)
                return type;
        }

        return null;
    }

    private static bool IsHtmlFilename(string filename) =>
        !string.IsNullOrEmpty(filename)
        && (
            filename.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)
            || filename.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
        );

    // Escaping for a value (an untrusted SGML FILENAME/TYPE) placed inside a double-quoted HTML
    // attribute. Escaping the quote is what prevents attribute breakout; & < > are escaped too so
    // the value can't start a tag or entity.
    private static string Escape(string value) =>
        string.IsNullOrEmpty(value)
            ? string.Empty
            : value
                .Replace("&", "&amp;")
                .Replace("\"", "&quot;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;");

    // One displayable document inside a filing while it's being stitched.
    private sealed class AsFiledBlock(
        string fileName,
        string type,
        string body,
        bool isPrimary,
        bool isExhibit
    )
    {
        public string FileName { get; } = fileName;
        public string Type { get; } = type;
        public string Body { get; } = body;
        public bool IsPrimary { get; set; } = isPrimary;
        public bool IsExhibit { get; } = isExhibit;
        public string SectionId { get; set; }
    }
}
