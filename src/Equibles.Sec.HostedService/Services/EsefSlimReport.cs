using System.Text;
using System.Xml;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// A tagged report without its page layout: the form a report is read for figures in when its ordinary extraction copy
/// passes the envelope limit. Only XHTML elements lose anything (class, style, id and stylesheet text); every element of
/// another namespace keeps every attribute, since contexts, units, continuations and hidden facts are found by theirs.
/// It no longer says what a reader sees, so it is never shown as the original and never read for search text.
/// </summary>
public static class EsefSlimReport
{
    private const string Xhtml = "http://www.w3.org/1999/xhtml";
    private const string HiddenFigure = "-ix-hidden";

    public static byte[] Write(byte[] source)
    {
        using var input = new MemoryStream(source, writable: false);
        using var reader = XmlReader.Create(
            input,
            new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Ignore,
                XmlResolver = null,
                MaxCharactersInDocument = EsefReportEnvelope.MaximumSourceBytes,
                IgnoreComments = true,
            }
        );
        using var output = new MemoryStream();
        // Carriage returns stay references, or the reader of this copy would see other text than the reader of the original.
        using (
            var writer = XmlWriter.Create(
                output,
                new XmlWriterSettings
                {
                    Encoding = new UTF8Encoding(false),
                    CloseOutput = false,
                    NewLineHandling = NewLineHandling.Entitize,
                }
            )
        )
            while (reader.Read())
                WriteNode(reader, writer);
        return output.ToArray();
    }

    private static void WriteNode(XmlReader reader, XmlWriter writer)
    {
        switch (reader.NodeType)
        {
            case XmlNodeType.Element:
                WriteElement(reader, writer);
                break;
            case XmlNodeType.EndElement:
                writer.WriteFullEndElement();
                break;
            case XmlNodeType.Text:
            case XmlNodeType.CDATA:
                writer.WriteString(reader.Value);
                break;
            case XmlNodeType.SignificantWhitespace:
            case XmlNodeType.Whitespace:
                writer.WriteWhitespace(reader.Value);
                break;
            case XmlNodeType.ProcessingInstruction:
                writer.WriteProcessingInstruction(reader.Name, reader.Value);
                break;
        }
    }

    private static void WriteElement(XmlReader reader, XmlWriter writer)
    {
        var page = reader.NamespaceURI == Xhtml;
        var stylesheet = page && reader.LocalName == "style";
        var empty = reader.IsEmptyElement;
        writer.WriteStartElement(reader.Prefix, reader.LocalName, reader.NamespaceURI);
        while (reader.MoveToNextAttribute())
            if (!page || !IsLayout(reader))
                writer.WriteAttributeString(
                    reader.Prefix,
                    reader.LocalName,
                    reader.NamespaceURI,
                    reader.Value
                );
        reader.MoveToElement();
        if (empty)
        {
            writer.WriteEndElement();
        }
        else if (stylesheet)
        {
            SkipStylesheet(reader);
            writer.WriteFullEndElement();
        }
    }

    // A style that names a hidden figure ties the figure to its place on the page.
    private static bool IsLayout(XmlReader reader) =>
        reader.NamespaceURI.Length == 0
        && (
            reader.LocalName is "class" or "id"
            || reader.LocalName == "style"
                && !reader.Value.Contains(HiddenFigure, StringComparison.OrdinalIgnoreCase)
        );

    // Markup inside a stylesheet could hold figures, so it is refused, as the ordinary copy refuses it.
    private static void SkipStylesheet(XmlReader reader)
    {
        while (reader.Read() && reader.NodeType != XmlNodeType.EndElement)
            if (reader.NodeType is XmlNodeType.Element or XmlNodeType.ProcessingInstruction)
                throw new InvalidDataException("Unexpected markup inside stylesheet.");
    }
}
