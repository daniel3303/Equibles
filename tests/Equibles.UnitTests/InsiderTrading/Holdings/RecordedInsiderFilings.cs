using System.Text.Json;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories.Holdings;
using Equibles.InsiderTrading.Repositories.Holdings.Models;

namespace Equibles.UnitTests.InsiderTrading.Holdings;

/// <summary>
/// The share rows and holding notes of recorded filings, by accession, with what the filings of one
/// insider add up to.
/// </summary>
internal sealed record RecordedInsiderFilings(
    string Company,
    long Shares,
    long LowestShares,
    IReadOnlyList<RecordedInsiderFiling> Filings
)
{
    private static readonly Lazy<IReadOnlyList<RecordedInsiderFilings>> Recorded = new(() =>
        JsonSerializer.Deserialize<List<RecordedInsiderFilings>>(
            File.ReadAllText(
                Path.Combine(
                    AppContext.BaseDirectory,
                    "TestAssets",
                    "InsiderHoldings",
                    "recorded-filings.json"
                )
            ),
            JsonSerializerOptions.Web
        )
    );

    public static IReadOnlyList<RecordedInsiderFilings> All => Recorded.Value;

    public static RecordedInsiderFilings Of(string company) =>
        All.Single(recorded => recorded.Company == company);

    public static InsiderHoldingsCount Count(IEnumerable<InsiderHoldingsFiling> filings) =>
        InsiderHoldings.Count(
            filings.ToList(),
            new InsiderHoldingsIssuer("Issuer Corp", new HashSet<string> { "999" }),
            InsiderHolderDirectory.OfInstitutions([]),
            new HashSet<string>(),
            []
        );
}

/// <param name="Balances">Indirect closing balances the filing must hold for the case to say anything.</param>
internal sealed record RecordedInsiderFiling(
    string Accession,
    DateOnly Filed,
    string Owner,
    long[] Balances,
    string[][] Owners,
    Dictionary<string, string> Notes,
    RecordedInsiderRow[] Rows
)
{
    public InsiderHoldingsFiling Build() => Build(Accession, Filed, Rows);

    /// <summary>A later filing of the same insider that restates only these rows, as holdings.</summary>
    public InsiderHoldingsFiling Restate(params long[] balances)
    {
        var remaining = balances.ToList();
        var rows = Rows.Where(row => row.Nature == 1 && remaining.Remove(row.After))
            .Select(row => row with { Code = (int)TransactionCode.Holding, Shares = row.After })
            .ToArray();
        remaining.Should().BeEmpty($"{Accession} states every balance that is restated");
        var filed = Filed.AddDays(30);
        return Build(
            "0000000000-99-000001",
            filed,
            [.. rows.Select(row => row with { Date = filed })]
        );
    }

    private InsiderHoldingsFiling Build(
        string accession,
        DateOnly filed,
        IEnumerable<RecordedInsiderRow> rows
    ) =>
        new()
        {
            OwnerCik = Owner,
            OwnerName = Owners.First(owner => owner[0] == Owner)[1],
            ReportingOwners =
            [
                .. Owners.Select(owner => new InsiderFilingOwner
                {
                    Cik = owner[0],
                    Name = owner[1],
                }),
            ],
            Notes = Notes,
            Rows = [.. rows.Select(row => row.Build(accession, filed))],
        };
}

internal sealed record RecordedInsiderRow(
    DateOnly Date,
    int Order,
    int Code,
    long Shares,
    int Side,
    long After,
    int Nature,
    string Vehicle,
    string Title,
    string Notes,
    string BalanceNotes
)
{
    public InsiderTransaction Build(string accession, DateOnly filed) =>
        new()
        {
            AccessionNumber = accession,
            FilingDate = filed,
            TransactionDate = Date,
            TransactionOrder = Order,
            TransactionCode = (TransactionCode)Code,
            Shares = Shares,
            AcquiredDisposed = (AcquiredDisposed)Side,
            SharesOwnedAfter = After,
            OwnershipNature = (OwnershipNature)Nature,
            NatureOfOwnership = Vehicle,
            SecurityTitle = Title,
            OwnershipNatureFootnoteIds = Ids(Notes),
            BalanceFootnoteIds = Ids(BalanceNotes),
            SecurityKind = InsiderSecurityKind.NonDerivative,
        };

    private static List<string> Ids(string ids) =>
        [.. (ids ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)];
}
