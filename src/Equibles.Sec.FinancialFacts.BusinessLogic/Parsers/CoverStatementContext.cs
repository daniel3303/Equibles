using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

/// <summary>
/// One context as the XML states it, before anything is concluded from it. Only a context that is valid as a whole is
/// ever built.
/// </summary>
/// <param name="EntityCik">The canonical CIK the context's entity identifier names.</param>
/// <param name="Dimensions">Each qualifier's axis and member, as filed and by the names they stand for.</param>
/// <param name="HasUnreadQualifier">
/// True when a segment or scenario holds anything but valid explicit members, each on an axis of its own.
/// </param>
internal sealed record CoverStatementContext(
    string EntityCik,
    DateOnly Start,
    DateOnly End,
    bool IsInstant,
    List<(ParsedXbrlDimension Filed, XbrlName Axis, XbrlName Member)> Dimensions,
    bool HasUnreadQualifier
);
