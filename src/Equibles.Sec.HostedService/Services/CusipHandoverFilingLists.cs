using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.Core.AutoWiring;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Reads the two facts of the handover rules that only EDGAR's own filing lists hold whole. A list is
/// used only when it was read for every CIK of the issuer; a failed read throws and proves nothing.
/// </summary>
[Service]
public class CusipHandoverFilingLists
{
    /// <summary>8-K item 1.03, bankruptcy or receivership.</summary>
    public const string BankruptcyItem = "1.03";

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

    private readonly ISecEdgarClient _secEdgarClient;

    public CusipHandoverFilingLists(ISecEdgarClient secEdgarClient)
    {
        _secEdgarClient = secEdgarClient;
    }

    public async Task<BankruptcyListRead> ReadBankruptcies(
        IReadOnlyCollection<string> ciks,
        DateOnly from
    )
    {
        // Taken before the reads: a filing made during them is not covered.
        var through = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1);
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

    /// <summary>The date of the first report the company filed; null when it never filed one.</summary>
    public async Task<DateOnly?> ReadFirstReport(IReadOnlyCollection<string> ciks)
    {
        DateOnly? first = null;
        foreach (var cik in ciks)
        {
            var filings = await _secEdgarClient.GetCompanyFilings(cik);
            foreach (var filing in filings.Where(IsReport))
            {
                if (first == null || filing.FilingDate < first)
                    first = filing.FilingDate;
            }
        }
        return first;
    }

    private static bool ReportsBankruptcy(FilingData filing) =>
        (filing.Items ?? string.Empty)
            .Split(',', StringSplitOptions.TrimEntries)
            .Contains(BankruptcyItem);

    private static bool IsReport(FilingData filing) =>
        ReportFormFamilies.Any(family =>
            (filing.Form ?? string.Empty).StartsWith(family, StringComparison.OrdinalIgnoreCase)
        );
}
