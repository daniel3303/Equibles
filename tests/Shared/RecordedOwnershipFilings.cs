using System.Globalization;
using System.Xml.Linq;
using Equibles.InsiderTrading.BusinessLogic;
using Equibles.InsiderTrading.Data.Models;
using Equibles.Integrations.Sec.Models;

namespace Equibles.TestSupport;

/// <summary>
/// Recorded Forms 4 and 4/A, as SEC published them. Each file is the filing's ownership document,
/// named by its accession number and the day it was filed, which the document itself does not state.
/// </summary>
internal static class RecordedOwnershipFilings
{
    private static string Folder =>
        Path.Combine(AppContext.BaseDirectory, "TestAssets", "InsiderTrading", "Amendments");

    private static string PathOf(string accession) =>
        Directory.GetFiles(Folder, accession + "_*.xml").Single();

    public static string Xml(string accession) => File.ReadAllText(PathOf(accession));

    public static XElement Root(string accession) => XElement.Parse(Xml(accession));

    public static FilingData Filing(string accession)
    {
        var root = Root(accession);
        return new FilingData
        {
            AccessionNumber = accession,
            Form = root.Element("documentType").Value.Trim(),
            FilingDate = DateOnly.ParseExact(
                Path.GetFileNameWithoutExtension(PathOf(accession)).Split('_')[1],
                "yyyyMMdd",
                CultureInfo.InvariantCulture
            ),
            // The submission header's period, which the document repeats.
            ReportDate = DateOnly.ParseExact(
                root.Element("periodOfReport").Value.Trim()[..10],
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture
            ),
            Cik = InsiderFilingParser.GetIssuerCik(root),
        };
    }

    public static InsiderFamilyFiling FamilyFiling(
        string accession,
        InsiderOwner owner = null,
        Guid issuerId = default,
        Action<XElement> edit = null
    )
    {
        var root = Root(accession);
        edit?.Invoke(root);
        var filing = Filing(accession);
        var isAmendment = filing.Form.EndsWith("/A", StringComparison.Ordinal);
        var rows = InsiderFilingParser.ParseTransactions(
            root,
            owner ?? new InsiderOwner(),
            issuerId,
            filing,
            isAmendment
        );
        foreach (var row in rows)
            row.ReportedPricePerShare = row.PricePerShare;
        return new InsiderFamilyFiling(
            accession,
            filing.FilingDate,
            isAmendment,
            InsiderFilingParser.DeclaresNoSecuritiesOwned(root),
            rows
        );
    }
}
