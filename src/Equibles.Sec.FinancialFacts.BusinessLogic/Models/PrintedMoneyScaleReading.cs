namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>
/// What a report's printed units say about the scale of its money tags (<see cref="PrintedMoneyScale"/>), with the
/// counts it rests on.
/// </summary>
public sealed record PrintedMoneyScaleReading
{
    public PrintedMoneyScaleVerdict Verdict { get; init; }

    /// <summary>Why the verdict is silent; none for the other two.</summary>
    public PrintedMoneyScaleSilence Silence { get; init; }

    /// <summary>
    /// The power of ten by which the page states more than the tags, 3 for a page in millions tagged as thousands and
    /// -3 for a page in whole units tagged as thousands. Zero unless the tags are contradicted.
    /// </summary>
    public int Factor { get; init; }

    /// <summary>The money figures the page shows, zeros left out.</summary>
    public int Figures { get; init; }

    /// <summary>Those whose table states one unit in the figure's own currency.</summary>
    public int Bound { get; init; }

    /// <summary>Those whose digits times that unit are the tagged value.</summary>
    public int Agreeing { get; init; }

    /// <summary>Those off by the most common factor of a thousand or a million.</summary>
    public int Contradicting { get; init; }

    /// <summary>The separate unit statements above the contradicting figures.</summary>
    public int ContradictingStatements { get; init; }

    /// <summary>For contradicted tags, the first figure under each of the first few statements.</summary>
    public IReadOnlyList<PrintedMoneyFigure> Examples { get; init; } = [];
}

public enum PrintedMoneyScaleVerdict
{
    /// <summary>The page does not say enough to judge the tags.</summary>
    Silent,

    /// <summary>Nearly every figure is tagged at the scale its table prints.</summary>
    Agrees,

    /// <summary>Nearly every figure is tagged off its table's unit by one same factor of a thousand or a million.</summary>
    Contradicted,
}

public enum PrintedMoneyScaleSilence
{
    None,

    /// <summary>The report shows too few money figures.</summary>
    FewFigures,

    /// <summary>Too many figures stand under no unit, or under two.</summary>
    FewBound,

    /// <summary>The figures under a unit neither nearly all agree nor nearly all differ by one factor.</summary>
    Mixed,

    /// <summary>One statement alone contradicts the tags, and a single heading can be a misprint.</summary>
    OneStatement,
}

/// <summary>A tagged money figure, as the page shows it, with the unit its table states.</summary>
/// <param name="Fact">The figure as tagged.</param>
/// <param name="Text">The digits as printed.</param>
/// <param name="Unit">The unit statement that governs it, or null when none or more than one does.</param>
public sealed record PrintedMoneyFigure(ParsedXbrlFact Fact, string Text, PrintedMoneyUnit Unit);

/// <summary>A unit statement: the words, and the power of ten they multiply a printed figure by.</summary>
/// <param name="Position">Its place among the report's statements: two headings with the same words are two.</param>
public sealed record PrintedMoneyUnit(int Position, int Scale, string Text);
