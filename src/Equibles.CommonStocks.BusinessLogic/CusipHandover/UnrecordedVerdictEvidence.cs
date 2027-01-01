namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>Everything <see cref="UnrecordedVerdictRule"/> reads, for all candidates together.</summary>
public sealed record UnrecordedVerdictEvidence
{
    public required CusipSpanArchive Archive { get; init; }

    /// <summary>The evidence of every issuer with a candidate.</summary>
    public required IReadOnlyDictionary<Guid, CusipHandoverEvidence> Issuers { get; init; }

    public required SymbolStatements Statements { get; init; }

    /// <summary>The numbers each issuer holds, for every issuer.</summary>
    public required ILookup<Guid, string> OwnCusips { get; init; }

    public required ILookup<string, Guid> CusipHolders { get; init; }

    /// <summary>The issuers that file under each CIK.</summary>
    public required ILookup<string, Guid> CikHolders { get; init; }

    /// <summary>
    /// The numbers already known to lead to their issuer's main share, with the path: the main number
    /// itself, retired-number aliases, and what <see cref="CusipHandoverRule"/> proved.
    /// </summary>
    public required IReadOnlyDictionary<
        (Guid IssuerId, string Cusip),
        string
    > Recorded { get; init; }

    /// <summary>The Schedule 13D and 13G filings that name each number.</summary>
    public required ILookup<string, OwnershipFiling> OwnershipFilings { get; init; }

    /// <summary>The numbers whose search for such filings was read whole.</summary>
    public required IReadOnlySet<string> SearchedCusips { get; init; }

    /// <summary>By CIK.</summary>
    public required IReadOnlyDictionary<string, RegistrantFilingList> FilingLists { get; init; }

    /// <summary>Numbers an issuer holds that a verdict gives to another security.</summary>
    public ILookup<Guid, string> LeavingCusips { get; init; } =
        Array.Empty<string>().ToLookup(_ => Guid.Empty);

    /// <summary>Pairs that were withdrawn because the number is another security's.</summary>
    public IReadOnlySet<(Guid IssuerId, string Cusip)> Withdrawn { get; init; } =
        new HashSet<(Guid, string)>();
}
