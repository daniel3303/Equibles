using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.Core.AutoWiring;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.CusipHandover;

/// <summary>
/// Reads the two facts of the handover rules that only EDGAR's own filing lists hold whole. A list is
/// used only when it was read for every CIK of the issuer; a failed read throws and proves nothing.
/// </summary>
[Service]
public class CusipHandoverFilingLists
{
    private static readonly string[] EightKForms = ["8-K", "8-K/A"];

    // Forms a company files as a registrant. Those others file about it, private placements and draft
    // or withdrawn paperwork can all come before it has shares outstanding.
    private static readonly string[] ReportFormFamilies =
    [
        "10-",
        "10SB",
        "20-F",
        "20FR",
        "40-F",
        "6-K",
        "8-K",
        "S-",
        "SB-",
        "F-",
        "1-A",
        "1-K",
        "1-U",
        "1-SA",
        "N-1",
        "N-2",
        "N-CSR",
        "485",
    ];

    private static readonly string[] PeriodicForms =
    [
        "10-K",
        "10-KT",
        "10-Q",
        "20-F",
        "40-F",
        "N-CSR",
        "N-CSRS",
    ];

    private static readonly string[] SuccessionForms = ["8-K12B", "8-K12G3"];

    private readonly ISecEdgarClient _secEdgarClient;
    private readonly TimeProvider _timeProvider;

    public CusipHandoverFilingLists(ISecEdgarClient secEdgarClient, TimeProvider timeProvider)
    {
        _secEdgarClient = secEdgarClient;
        _timeProvider = timeProvider;
    }

    public async Task<BankruptcyListRead> ReadBankruptcies(
        IReadOnlyCollection<string> ciks,
        DateOnly from
    )
    {
        // Taken before the reads: a filing made during them is not covered.
        var through = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime).AddDays(-1);
        var dates = new List<DateOnly>();
        foreach (var cik in ciks)
        {
            var filings = await _secEdgarClient.GetCompanyFilings(cik, fromDate: from);
            dates.AddRange(
                filings
                    .Where(filing => EightKForms.Contains(filing.Form) && ReportsBankruptcy(filing))
                    .Select(filing => filing.FilingDate)
            );
        }
        return new(from, through, dates);
    }

    public async Task<FirstReportRead> ReadFirstReport(IReadOnlyCollection<string> ciks)
    {
        DateOnly? first = null;
        foreach (var cik in ciks)
        {
            var filings = await _secEdgarClient.GetCompanyFilings(cik);
            var earliest = filings.Where(IsReport).Min(filing => (DateOnly?)filing.FilingDate);
            if (first == null || earliest < first)
                first = earliest;
        }
        return new(ciks, first);
    }

    /// <summary>One registrant's list, read back to its first filing.</summary>
    public async Task<RegistrantFilingList> ReadWhole(string cik)
    {
        // Taken before the read: a filing made during it is not covered.
        var through = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime).AddDays(-1);
        var filings = await _secEdgarClient.GetCompanyFilings(cik);
        IReadOnlyCollection<DateOnly> Dates(Func<FilingData, bool> filter) =>
            filings.Where(filter).Select(filing => filing.FilingDate).Distinct().Order().ToList();
        return new(
            cik,
            DateOnly.MinValue,
            through,
            Dates(IsCurrentReport),
            Dates(filing => IsCurrentReport(filing) && ReportsBankruptcy(filing)),
            Dates(filing => SuccessionForms.Contains(filing.Form)),
            Dates(filing => StartsWith(filing, "25") || StartsWith(filing, "15-")),
            filings
                .Where(filing => PeriodicForms.Contains(filing.Form?.Split('/')[0]))
                .Min(filing => (DateOnly?)filing.FilingDate)
        );
    }

    private static bool IsCurrentReport(FilingData filing) => StartsWith(filing, "8-K");

    private static bool StartsWith(FilingData filing, string form) =>
        filing.Form?.StartsWith(form, StringComparison.Ordinal) == true;

    private static bool ReportsBankruptcy(FilingData filing) =>
        (filing.Items ?? string.Empty)
            .Split(',', StringSplitOptions.TrimEntries)
            .Contains(CusipHandoverEvidenceLoader.BankruptcyItem);

    private static bool IsReport(FilingData filing) =>
        ReportFormFamilies.Any(family =>
            (filing.Form ?? string.Empty).StartsWith(family, StringComparison.OrdinalIgnoreCase)
        );
}
