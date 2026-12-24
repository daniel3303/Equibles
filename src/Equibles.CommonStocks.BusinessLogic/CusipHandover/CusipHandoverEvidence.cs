namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// Everything the handover rules read about one issuer. CUSIPs are upper case, symbols are archive
/// symbols, CIKs carry no leading zeros.
/// </summary>
public sealed record CusipHandoverEvidence
{
    public required Guid IssuerId { get; init; }

    public required string MainTicker { get; init; }

    /// <summary>Null while the main security has no number.</summary>
    public string MainCusip { get; init; }

    public required CusipSpanArchive Archive { get; init; }

    /// <summary>Every number the issuer holds as a listed claim, an alias or a security.</summary>
    public IReadOnlySet<string> OwnCusips { get; init; } = new HashSet<string>();

    /// <summary>The issuers holding each number, this one included.</summary>
    public ILookup<string, Guid> CusipHolders { get; init; } =
        Array.Empty<Guid>().ToLookup(_ => string.Empty);

    public IReadOnlySet<string> OwnCiks { get; init; } = new HashSet<string>();

    /// <summary>The normalised symbols of the issuer's US listings, with each one's delisting date.</summary>
    public ILookup<string, DateOnly?> Listings { get; init; } =
        Array.Empty<DateOnly?>().ToLookup(_ => string.Empty);

    public IReadOnlyDictionary<string, RegisteredSecurity> Registrations { get; init; } =
        new Dictionary<string, RegisteredSecurity>();

    public SymbolStatements Statements { get; init; } = new();

    public ILookup<string, FiledTitleCount> FiledTitles { get; init; } =
        Array.Empty<FiledTitleCount>().ToLookup(title => title.Cusip);

    public ILookup<string, OwnershipSubject> OwnershipSubjects { get; init; } =
        Array.Empty<OwnershipSubject>().ToLookup(_ => string.Empty);

    public IReadOnlyCollection<RegistrantSuccession> Successions { get; init; } = [];

    /// <summary>The dates of the stored 8-Ks whose items are known.</summary>
    public IReadOnlyCollection<DateOnly> StoredEightKs { get; init; } = [];

    /// <summary>The dates among them that report Item 1.03.</summary>
    public IReadOnlyCollection<DateOnly> StoredBankruptcies { get; init; } = [];

    /// <summary>Reads of the filing list itself: this pass's, or an earlier one kept with a verdict.</summary>
    public IReadOnlyCollection<BankruptcyListRead> BankruptcyReads { get; init; } = [];

    /// <summary>The date of the oldest stored annual, quarterly or current report; null when none is stored.</summary>
    public DateOnly? OldestStoredReportOn { get; init; }

    /// <summary>The date of the issuer's first report on EDGAR; null while unread or when it has none.</summary>
    public DateOnly? FirstReportOn { get; init; }
}
