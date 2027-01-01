using System.Globalization;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.FinancialFactsReplay;

/// <summary>
/// Figures read from a store instead of the archive, one tab-separated line each and the lines of a filer together:
/// cik, name, tag, unit, period type, start, end, value, decimals, accession, form, amendment (1 or 0), filed. They keep
/// what the archive leaves out and the import's gate sees: the filed precision and the figures of captured filings.
/// </summary>
public static class StoredRows
{
    public static IEnumerable<FilerCounts> Read(string path)
    {
        FilerCounts filer = null;
        foreach (var line in File.ReadLines(path).Skip(1))
        {
            var cells = line.Split('\t');
            var cik = long.Parse(cells[0], CultureInfo.InvariantCulture);
            if (filer?.Cik != cik)
            {
                if (filer != null)
                    yield return filer;
                filer = new FilerCounts(cik, cells[1], [], []);
            }
            filer.Figures.Add(
                new ShareCountFigure(
                    cells[2],
                    cells[3],
                    Enum.Parse<FactPeriodType>(cells[4]),
                    Day(cells[5]),
                    Day(cells[6]),
                    decimal.Parse(cells[7], NumberStyles.Float, CultureInfo.InvariantCulture),
                    cells[8] == "" ? null : int.Parse(cells[8], CultureInfo.InvariantCulture),
                    cells[9],
                    Day(cells[12]),
                    IsAmendment: cells[11] == "1"
                )
            );
            filer.Forms[cells[9]] = cells[10];
        }
        if (filer != null)
            yield return filer;
    }

    private static DateOnly Day(string value) =>
        DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);
}
