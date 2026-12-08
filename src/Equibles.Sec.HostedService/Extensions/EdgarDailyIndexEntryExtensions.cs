using Equibles.Integrations.Sec.Models;

namespace Equibles.Sec.HostedService.Extensions;

public static class EdgarDailyIndexEntryExtensions
{
    // A re-disseminated filing is listed again on a later index day; the row's stated date is its filing date.
    public static FilingData ToFilingData(this EdgarDailyIndexEntry entry) =>
        new()
        {
            Cik = entry.Cik,
            AccessionNumber = entry.AccessionNumber,
            FilingDate = entry.StatedFilingDate ?? entry.DateFiled,
            ReportDate = entry.StatedFilingDate ?? entry.DateFiled,
            Form = entry.FormType,
        };
}
