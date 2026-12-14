using static Equibles.Finra.HostedService.Services.ListingSymbolStartRule;

namespace Equibles.Finra.HostedService.Services;

/// <summary>
/// Reads the symbols that named a listing before its current one, and the span each did, from the
/// symbols its issuer stated on SEC cover pages under the same 12(b) title, the other issuers that
/// stated them, and the listing's first stored daily short-volume row under its current symbol.
/// </summary>
public static class ListingFormerSymbolRule
{
    // Periodic reports restate a listed symbol at least quarterly, so a silence longer than this
    // between the last statement of a former symbol and the first row under the current one proves
    // nothing about which symbol the listing traded under in between.
    public const int BridgeDays = 120;

    /// <summary>A former symbol and the dates it named the listing, both inclusive.</summary>
    public readonly record struct Span(string Symbol, DateOnly HeldFrom, DateOnly HeldThrough);

    private readonly record struct Statement(
        string Symbol,
        DateOnly FirstFiled,
        DateOnly LastFiled
    );

    /// <summary>
    /// The spans of the listing's former symbols. A symbol is a former one only when the issuer
    /// last stated it before it first stated the current symbol, no other issuer stated it within
    /// that time, and the issuer did not state another such symbol beside it for more than
    /// <see cref="StatementSlackDays"/> days; its span starts on the issuer's first statement of
    /// it.
    /// </summary>
    /// <param name="currentSymbol">The listing's current symbol, separator-free.</param>
    /// <param name="sameTitleSymbols">
    /// The other symbols the issuer registered under the current symbol's 12(b) title.
    /// </param>
    /// <param name="claims">Every issuer's first and last statement of each symbol.</param>
    /// <param name="firstRow">
    /// The first stored daily short-volume date under the current symbol, or null when none is.
    /// </param>
    public static IReadOnlyList<Span> Derive(
        string currentSymbol,
        IReadOnlyCollection<string> sameTitleSymbols,
        Guid ownIssuerId,
        ILookup<string, SymbolClaim> claims,
        DateOnly? firstRow
    )
    {
        var currentFirst = claims[currentSymbol]
            .Where(claim => claim.EquityIssuerId == ownIssuerId)
            .Select(claim => (DateOnly?)claim.FirstFiled)
            .Min();
        if (currentFirst is not { } firstCurrent)
            return [];

        // The issuer's statements of each symbol that ended before the current one began.
        var candidates = sameTitleSymbols
            .Where(symbol => symbol != currentSymbol)
            .Distinct(StringComparer.Ordinal)
            .SelectMany(symbol =>
                claims[symbol]
                    .Where(claim =>
                        claim.EquityIssuerId == ownIssuerId && claim.LastFiled < firstCurrent
                    )
                    .Select(claim => new Statement(symbol, claim.FirstFiled, claim.LastFiled))
            )
            .ToList();

        return candidates
            .Where(candidate => !Ambiguous(candidate, candidates))
            .Select(candidate =>
                (
                    Candidate: candidate,
                    Others: claims[candidate.Symbol]
                        .Where(claim => claim.EquityIssuerId != ownIssuerId)
                        .ToList()
                )
            )
            .Where(entry =>
                !entry.Others.Any(claim =>
                    claim.FirstFiled <= entry.Candidate.LastFiled
                    && claim.LastFiled >= entry.Candidate.FirstFiled
                )
            )
            .Select(entry => new Span(
                entry.Candidate.Symbol,
                entry.Candidate.FirstFiled,
                HeldThrough(entry.Candidate, candidates, entry.Others, firstRow, firstCurrent)
            ))
            .Where(span => span.HeldFrom <= span.HeldThrough)
            .OrderBy(span => span.HeldFrom)
            .ToList();
    }

    // Two symbols the issuer stated side by side for longer than the slack, or first stated in the
    // same filing, leave it unproven which of them the listing traded under; a shorter overlap is
    // a stale statement of the earlier one, which its successor's first statement cuts.
    private static bool Ambiguous(Statement candidate, IEnumerable<Statement> candidates) =>
        candidates.Any(other =>
            other.Symbol != candidate.Symbol
            && (
                other.FirstFiled == candidate.FirstFiled
                || Math.Min(other.LastFiled.DayNumber, candidate.LastFiled.DayNumber)
                    - Math.Max(other.FirstFiled.DayNumber, candidate.FirstFiled.DayNumber)
                    > StatementSlackDays
            )
        );

    private static DateOnly HeldThrough(
        Statement candidate,
        IEnumerable<Statement> candidates,
        IEnumerable<SymbolClaim> others,
        DateOnly? firstRow,
        DateOnly firstCurrent
    )
    {
        var next = candidates
            .Where(other => other.FirstFiled > candidate.FirstFiled)
            .Select(other => (DateOnly?)other.FirstFiled)
            .Min();

        // Rows under the current symbol end the span; so does the first of them when it follows
        // the last statement of the latest former symbol closely enough to bridge the silence.
        var through = candidate.LastFiled;
        if (firstRow is { } first && first <= candidate.LastFiled)
            through = first.AddDays(-1);
        else if (
            firstRow is { } bridged
            && next == null
            && bridged.DayNumber - candidate.LastFiled.DayNumber <= BridgeDays
        )
            // Once another issuer states the symbol later, it may have taken it the day the listing
            // first stated its new one, so the bridge stops before that statement.
            through = DateOnly.FromDayNumber(
                (
                    others.Any(claim => claim.FirstFiled > candidate.LastFiled)
                        ? Math.Min(bridged.DayNumber, firstCurrent.DayNumber)
                        : bridged.DayNumber
                ) - 1
            );

        if (next is { } nextFirst && nextFirst.AddDays(-1) < through)
            through = nextFirst.AddDays(-1);

        // Another issuer that started stating the symbol later may have listed under it shortly
        // before its first filing, so the span stops that far ahead of it, never before the last
        // statement of the listing's own issuer.
        var laterClaim = others
            .Where(claim => claim.FirstFiled > candidate.LastFiled)
            .Select(claim =>
                DateOnly.FromDayNumber(
                    Math.Max(
                        candidate.LastFiled.DayNumber,
                        claim.FirstFiled.DayNumber - StatementSlackDays - 1
                    )
                )
            )
            .DefaultIfEmpty(DateOnly.MaxValue)
            .Min();
        return laterClaim < through ? laterClaim : through;
    }
}
