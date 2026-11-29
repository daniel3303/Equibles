using Equibles.GovernmentContracts.Data;
using Equibles.Integrations.GovernmentContracts.Models;

namespace Equibles.GovernmentContracts.HostedService.Services;

/// <summary>
/// One federal fiscal year of subaward reports, counted into its prime contractor and
/// subcontractor pairs and the parties those pairs name.
/// </summary>
internal sealed class SubcontractSlice
{
    /// <summary>Every report the download held, counted or not.</summary>
    public int Reports { get; private set; }

    public Dictionary<(string Prime, string Subcontractor), SubcontractPairTotals> Pairs { get; } =
    [];

    public Dictionary<string, SubcontractPartySeen> Parties { get; } = new(StringComparer.Ordinal);

    internal static SubcontractSlice Read(IEnumerable<UsaSpendingSubawardRow> rows, int fiscalYear)
    {
        var slice = new SubcontractSlice();
        foreach (var row in rows)
        {
            slice.Reports++;
            var prime = Uei(row.PrimeUei);
            var subcontractor = Uei(row.SubcontractorUei);
            if (
                prime == null
                || subcontractor == null
                || row.ActionDate is not { } date
                || FederalFiscalYear.Of(date) != fiscalYear
                || string.IsNullOrWhiteSpace(row.PrimeName)
                || string.IsNullOrWhiteSpace(row.SubcontractorName)
            )
                continue;

            // Two units of one SAM family are one company moving work inside itself, not a
            // prime contractor and its subcontractor.
            var primeParent = Uei(row.PrimeParentUei);
            var subcontractorParent = Uei(row.SubcontractorParentUei);
            if (
                subcontractor == prime
                || subcontractor == primeParent
                || subcontractorParent == prime
                || (primeParent != null && primeParent == subcontractorParent)
            )
                continue;

            slice.See(prime, row.PrimeName, row.PrimeCountryCode, row.PrimeParentName, date, row);
            slice.See(
                subcontractor,
                row.SubcontractorName,
                row.SubcontractorCountryCode,
                row.SubcontractorParentName,
                date,
                row
            );

            if (!slice.Pairs.TryGetValue((prime, subcontractor), out var pair))
                slice.Pairs[(prime, subcontractor)] = pair = new SubcontractPairTotals
                {
                    FirstActionDate = date,
                };
            pair.ReportCount++;
            if (date < pair.FirstActionDate)
                pair.FirstActionDate = date;
            if (IsNewer(date, row.ReportId, pair.LastActionDate, pair.LatestReportId))
            {
                pair.LastActionDate = date;
                pair.LatestReportId = row.ReportId;
                pair.PrimeName = row.PrimeName;
                pair.SubcontractorName = row.SubcontractorName;
                pair.LatestPrimeAwardKey = row.PrimeAwardKey;
                pair.LatestAwardingAgency = row.AwardingAgency;
                pair.LatestDescription = row.Description;
            }
        }

        return slice;
    }

    private void See(
        string uei,
        string name,
        string countryCode,
        string parentName,
        DateOnly date,
        UsaSpendingSubawardRow row
    )
    {
        if (!Parties.TryGetValue(uei, out var party))
            Parties[uei] = party = new SubcontractPartySeen();
        if (IsNewer(date, row.ReportId, party.NameAsOf, party.NameReportId))
        {
            party.Name = name;
            party.NameAsOf = date;
            party.NameReportId = row.ReportId;
            party.CountryCode = countryCode;
        }
        if (!string.IsNullOrWhiteSpace(parentName))
            party.ParentNames.Add(parentName);
    }

    // The report id breaks a tie between two reports of one day, so a slice reads the same every time.
    private static bool IsNewer(DateOnly date, string reportId, DateOnly newest, string newestId) =>
        date > newest || (date == newest && string.CompareOrdinal(reportId, newestId) > 0);

    // A UEI is twelve characters; anything longer is not one and would not fit the key.
    internal static string Uei(string value) =>
        value?.Trim().ToUpperInvariant() is { Length: > 0 and <= 12 } uei ? uei : null;
}
