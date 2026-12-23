using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.Media.Data.Models;
using Equibles.Sec.Data.Models;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Helpers;

internal static class FactDocumentSeed
{
    public static Document Filing(EquityIssuer issuer, DocumentType form, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return new Document
        {
            EquityIssuerId = issuer.Id,
            DocumentType = form,
            LineCount = 1,
            Content = new File
            {
                Name = "filing",
                Extension = "txt",
                ContentType = "text/plain",
                Size = bytes.Length,
                FileContent = new FileContent { Bytes = bytes },
            },
        };
    }
}
