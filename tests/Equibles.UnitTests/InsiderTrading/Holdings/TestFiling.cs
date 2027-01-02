using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories.Holdings.Models;

namespace Equibles.UnitTests.InsiderTrading.Holdings;

/// <summary>One filing of an insider holdings test; its rows are dated the day it was filed.</summary>
internal sealed record TestFiling(
    string Cik,
    string Name,
    DateOnly Filed,
    IReadOnlyList<InsiderTransaction> Rows
)
{
    private Dictionary<string, string> Notes { get; init; } = [];
    private (string Cik, string Name)[] CoSigners { get; init; } = [];

    public TestFiling With(
        Dictionary<string, string> notes,
        params (string Cik, string Name)[] signers
    ) => this with { Notes = notes, CoSigners = signers };

    public InsiderHoldingsFiling Build(int index)
    {
        for (var order = 0; order < Rows.Count; order++)
        {
            Rows[order].AccessionNumber = $"0000000000-26-{index:000000}";
            Rows[order].TransactionOrder = order;
            Rows[order].TransactionDate = Filed;
            Rows[order].FilingDate = Filed;
        }
        return new InsiderHoldingsFiling
        {
            OwnerCik = Cik,
            OwnerName = Name,
            ReportingOwners =
            [
                .. CoSigners
                    .Prepend((Cik, Name))
                    .Select(signer => new InsiderFilingOwner
                    {
                        Cik = signer.Item1,
                        Name = signer.Item2,
                    }),
            ],
            Notes = Notes,
            Rows = Rows,
        };
    }
}
