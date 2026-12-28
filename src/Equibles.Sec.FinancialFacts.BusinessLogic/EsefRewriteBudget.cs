namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// The work <see cref="EsefCaseOnlyPrefixes"/> may spend on one report. A real report declares a few dozen prefixes; one
/// made to exhaust the reader can spell a prefix in tens of thousands of ways, and is refused instead.
/// </summary>
internal sealed class EsefRewriteBudget(long sourceLength)
{
    public const int MaximumDeclarations = 1_000_000;
    public const int MaximumNames = 4_096;
    public const int MaximumClashes = 64;

    // Escaping can lengthen a text a little; a copy twice the size of its report is no copy of it.
    private readonly long _maximumOutput = 2 * sourceLength + 64 * 1024;

    /// <summary>Namespace declarations read.</summary>
    public int Declarations { get; private set; }

    /// <summary>Distinct prefixes and bindings kept in memory.</summary>
    public int Names { get; private set; }

    /// <summary>Spellings that share a name with another but for letter case.</summary>
    public int Clashes { get; private set; }

    /// <summary>Candidates tried for a new prefix.</summary>
    public int Candidates { get; private set; }

    /// <summary>Characters written.</summary>
    public long Written { get; private set; }

    /// <summary>The refusal once a limit was passed.</summary>
    public EsefRefusal Refusal { get; private set; }

    public void Declare() => Check(++Declarations <= MaximumDeclarations);

    public void Keep() => Check(++Names <= MaximumNames);

    public void Clash() => Check(++Clashes <= MaximumClashes);

    // A candidate is a name already kept or becomes a new prefix, so an honest search stays within the two limits.
    public void Try() => Check(++Candidates <= MaximumNames + MaximumClashes);

    public void Write(int characters) => Check((Written += characters) <= _maximumOutput);

    private void Check(bool within)
    {
        if (within)
            return;
        Refusal ??= EsefRefusal.TooManyPrefixes();
        throw Refusal.ToException();
    }
}
