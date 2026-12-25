namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>
/// A tagged number the reader refuses: its separators fit its declared format in no single way.
/// </summary>
/// <param name="Fact">
/// The figure's identity and filed attributes. Its value means nothing;
/// <see cref="ParsedXbrlFact.EarlierReadValue"/> is what an earlier read stored for it, or null when that read failed too.
/// </param>
/// <param name="Text">The figure as printed.</param>
public sealed record UnreadableXbrlFigure(ParsedXbrlFact Fact, string Text);
