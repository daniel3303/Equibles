namespace Equibles.InsiderTrading.Repositories.Holdings;

/// <summary>
/// The closed set of holders a filing's words may name: an issuer's reporting persons and the
/// quarter's 13F filers. A name outside it links nothing.
/// </summary>
public sealed class InsiderHolderDirectory
{
    private readonly Dictionary<string, HashSet<string>> _byName = new(StringComparer.Ordinal);

    private readonly HashSet<string> _persons = new(StringComparer.Ordinal);

    private InsiderHolderDirectory() { }

    /// <summary>Adds no name that could be a kind of holder, since 13F filers are matched market-wide.</summary>
    public static InsiderHolderDirectory OfInstitutions(
        IEnumerable<(string Cik, string Name)> filers
    )
    {
        var directory = new InsiderHolderDirectory();
        foreach (var (cik, registered) in filers)
        {
            var name = InsiderHolderNames.Normalize(registered);
            if (
                name.Contains(' ')
                && InsiderHolderNames.HasLegalForm(name)
                && InsiderHolderNames.IsSpecific(name)
            )
                directory.Add(name, cik);
        }
        return directory;
    }

    public static InsiderHolderDirectory OfReportingPersons(
        IEnumerable<(string Cik, string Name)> persons
    )
    {
        var directory = new InsiderHolderDirectory();
        foreach (var registrations in persons.GroupBy(person => person.Cik, person => person.Name))
        {
            foreach (var form in registrations.SelectMany(InsiderHolderNames.Forms))
                directory.Add(form, registrations.Key);
            if (
                registrations.All(name =>
                    !InsiderHolderNames.IsEntity(InsiderHolderNames.Normalize(name))
                )
            )
                directory._persons.Add(registrations.Key);
        }
        return directory;
    }

    /// <summary>The CIKs registered under exactly this normalized name; empty when there are none.</summary>
    public IReadOnlySet<string> Find(string normalizedName) =>
        _byName.TryGetValue(normalizedName, out var ciks) ? ciks : EmptySet;

    /// <summary>Whether the CIK is registered here to a natural person.</summary>
    public bool IsPerson(string cik) => _persons.Contains(cik);

    private static readonly HashSet<string> EmptySet = [];

    private void Add(string name, string cik)
    {
        if (!_byName.TryGetValue(name, out var ciks))
            _byName[name] = ciks = [];
        ciks.Add(cik);
    }
}
