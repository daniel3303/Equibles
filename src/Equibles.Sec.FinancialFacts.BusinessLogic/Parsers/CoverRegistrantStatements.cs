namespace Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

/// <summary>
/// Which registrants a cover proves, from the <c>dei:EntityCentralIndexKey</c> and <c>dei:EntityFileNumber</c> facts
/// of its unqualified context and of each context qualified by one legal-entity member alone. A member is proven to be
/// a registrant only by the one CIK it states and no other member states.
/// </summary>
internal sealed class CoverRegistrantStatements
{
    private sealed class Statements
    {
        public HashSet<string> Ciks { get; } = new(StringComparer.Ordinal);
        public HashSet<string> FileNumbers { get; } = new(StringComparer.Ordinal);
        public bool HasUnreadCik { get; set; }
    }

    private readonly Statements _filer = new();
    private readonly Dictionary<XbrlName, Statements> _members = [];

    /// <summary>The filer's CIK, or null when the cover states none, several or an invalid one.</summary>
    public string FilerCik { get; private set; }

    public bool NamesCoRegistrants { get; private set; }

    /// <summary>True when a registrant's CIK or file number could not be read, which leaves every registrant open.</summary>
    public bool HasUnreadStatement { get; set; }

    /// <summary>Adds one stated CIK.</summary>
    /// <param name="member">The legal-entity member the fact is qualified by; null for the filer's own.</param>
    /// <param name="cik">The canonical CIK stated; null when the text is not one.</param>
    public void AddCik(XbrlName? member, string cik)
    {
        var statements = Of(member);
        if (cik == null)
            statements.HasUnreadCik = true;
        else
            statements.Ciks.Add(cik);
    }

    public void AddFileNumber(XbrlName? member, string fileNumber) =>
        Of(member).FileNumbers.Add(fileNumber);

    /// <summary>Concludes who the filer is and whether others file with it, once every statement is added.</summary>
    /// <param name="entityCiks">The entities of the cover's contexts, which name the filer when no fact does.</param>
    public void Settle(IReadOnlyCollection<string> entityCiks)
    {
        var filers = _filer.Ciks.Count > 0 ? _filer.Ciks : entityCiks;
        FilerCik =
            !HasUnreadStatement && !_filer.HasUnreadCik && filers.Count == 1
                ? filers.Single()
                : null;
        NamesCoRegistrants = _members.Values.Any(IsCoRegistrant);
    }

    /// <summary>The one CIK the member states, unless another member states it too.</summary>
    public string CikOf(XbrlName member) =>
        _members.GetValueOrDefault(member) is { HasUnreadCik: false, Ciks.Count: 1 } statements
        && _members.Values.Count(other => other.Ciks.Overlaps(statements.Ciks)) == 1
            ? statements.Ciks.Single()
            : null;

    /// <summary>
    /// True for the cover's only co-registrant when it states no CIK at all and one file number the filer does not
    /// state. A member stating CIKs that contradict each other is never one.
    /// </summary>
    public bool IsSoleCoRegistrantWithoutCik(XbrlName member) =>
        _members.GetValueOrDefault(member) is { HasUnreadCik: false, Ciks.Count: 0 } statements
        && OwnFileNumbers(statements) == 1
        && _members.Values.Count(IsCoRegistrant) == 1;

    // A member that states only the filer's CIK, or only its file number, restates the filer.
    private bool IsCoRegistrant(Statements statements) =>
        statements.HasUnreadCik
        || statements.Ciks.Any(cik => cik != FilerCik)
        || statements.Ciks.Count == 0 && OwnFileNumbers(statements) > 0;

    private int OwnFileNumbers(Statements statements) =>
        statements.FileNumbers.Count(number => !_filer.FileNumbers.Contains(number));

    private Statements Of(XbrlName? member)
    {
        if (member == null)
            return _filer;
        if (!_members.TryGetValue(member.Value, out var statements))
            _members[member.Value] = statements = new Statements();
        return statements;
    }
}
