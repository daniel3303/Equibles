using static Equibles.Sec.Repositories.MovedSymbolFacts;

namespace Equibles.Sec.Repositories;

/// <summary>The fact that gives a number to the issuer it belongs to, in the order they are read.</summary>
public enum MovedSymbolProof
{
    /// <summary>The fund states one LEI under its old number's registrant and its new one.</summary>
    SameFundLei,

    /// <summary>An earlier fund stated the symbol, and its listing traded through the change.</summary>
    Continuous,

    /// <summary>The owner's annual report names the symbol for a period the number settled in.</summary>
    Report,

    /// <summary>The owner had the symbol just before the number, and alone lists it now.</summary>
    BeforeAndAfter,

    /// <summary>Every other number of the same issuer number with a known owner is the owner's.</summary>
    Family,
}

/// <summary>Why a number stays where it is.</summary>
public enum MovedSymbolRefusal
{
    TwoNumbersAtOnce,
    StillListedHere,
    OwnerHasAnotherNumber,
    TwoRegistrants,
    ReportsNameThisIssuer,
    RegistrantNotTracked,
    OwnerHasNoListing,
    NoSingleLister,

    /// <summary>A later number exists and no annual report shows whose fund carries it.</summary>
    LaterNumber,

    /// <summary>A later number exists and no fund reported the symbol while this one settled.</summary>
    EarlierUser,
    NotTheNumberBefore,
    GapTooLong,
    TradingBroke,
    DirectoryNamesAnother,
    ReportsNameAnother,
    NumberFamilyNotTheirs,

    /// <summary>A note or share that may have settled only while its old listing traded.</summary>
    NotOutlived,
}

/// <summary>What <see cref="MovedSymbolRule"/> says of one recorded number.</summary>
/// <param name="ToIssuerId">
/// The issuer the number belongs to when <paramref name="Proof"/> is set. Beside a refusal, the
/// issuer the facts point to without proving it, or null.
/// </param>
/// <param name="UntrackedCik">The CIK beside a refusal when the facts point to no tracked issuer.</param>
public sealed record MovedSymbolVerdict(
    string Symbol,
    DateOnly FirstSettledOn,
    DateOnly LastSettledOn,
    Guid? ToIssuerId,
    MovedSymbolProof? Proof,
    MovedSymbolRefusal? Refusal,
    string UntrackedCik = null
);

/// <summary>
/// The one definition of a number (CUSIP) recorded on an issuer other than the one whose fund or
/// note it is: the listing directory gave the symbol to another issuer, and the number stayed.
/// </summary>
/// <remarks>
/// <para>
/// A number is judged by the last symbol it settled under that a stored listing carries, and by the
/// first and last day it did. The other issuer is the one with a live reference listing of that
/// symbol. Only settlement dates, annual reports (N-CEN), SEC's fund directory, LEIs and listing
/// states decide. No name and no symbol pattern does, and a missing record is never a proof.
/// </para>
/// <para>
/// A fund that changed trust takes its earlier numbers along: the page is about the fund, so its
/// holders follow it although the old trust issued those shares. Prices prove only that trading
/// went on, never who owns a symbol, since two issuers often store the same history.
/// </para>
/// </remarks>
public static class MovedSymbolRule
{
    /// <summary>
    /// How far a number's last fail can lie from its neighbour's first, or from its old listing's
    /// last trade, before the two stand apart.
    /// </summary>
    public const int GraceDays = 30;

    /// <summary>The longest pause between a fund's old number and its new one.</summary>
    public const int ChangeDays = 92;

    /// <summary>The longest gap between two closes of a listing that traded on.</summary>
    public const int TradingGapDays = 5;

    /// <summary>The largest move between two such closes.</summary>
    public const decimal TradingStep = 0.25m;

    /// <summary>The numbers of its family an owner must hold.</summary>
    public const int FamilyMembers = 2;

    private const int ReportLagDays = 366;
    private const int CloseMarginDays = 12;

    /// <summary>The verdict on a number, or null when the fails archive never states it.</summary>
    /// <param name="recordedOn">
    /// The issuer the number is recorded on. Null hides the record, which asks whose the number is.
    /// </param>
    public static MovedSymbolVerdict Decide(MovedSymbolFacts facts, string cusip, Guid? recordedOn)
    {
        if (facts.LastStretch(cusip) is not { } span)
            return null;
        var symbol = span.Symbol;
        var others = facts.Under(symbol).Where(other => other.Cusip != cusip).ToList();

        MovedSymbolVerdict Refuse(MovedSymbolRefusal refusal, Guid? to = null) =>
            new(symbol, span.First, span.Last, to, null, refusal);
        MovedSymbolVerdict Prove(MovedSymbolProof proof, Guid to) =>
            new(symbol, span.First, span.Last, to, proof, null);

        if (
            others.Any(other =>
                other.First < other.Last && other.First <= span.Last && other.Last >= span.First
            )
        )
            return Refuse(MovedSymbolRefusal.TwoNumbersAtOnce);
        var reporting = ReportingRegistrants(facts, span);
        if (ListsLive(facts, symbol, recordedOn))
        {
            var refused = Refuse(MovedSymbolRefusal.StillListedHere);
            return reporting is [var named] && named.EquityIssuerId != recordedOn
                ? refused with
                {
                    ToIssuerId = named.EquityIssuerId,
                    UntrackedCik = named.UntrackedCik,
                }
                : refused;
        }

        var lister = LiveLister(facts, symbol, recordedOn);
        MovedSymbolRefusal? notTheSameFund = null;
        if (lister is { } today && others.Any(other => other.First > span.Last))
        {
            var (proof, refusal) = SameFund(facts, span, others, today);
            if (proof is { } same)
                return HoldsAnotherNumber(facts, symbol, today, Newest(others).Cusip)
                    ? Refuse(MovedSymbolRefusal.OwnerHasAnotherNumber, today)
                    : Prove(same, today);
            notTheSameFund = refusal;
        }

        if (reporting.Count > 1)
            return Refuse(MovedSymbolRefusal.TwoRegistrants);
        if (reporting is [var registrant])
        {
            if (registrant.EquityIssuerId is not { } owner)
                return Refuse(MovedSymbolRefusal.RegistrantNotTracked);
            if (owner == recordedOn)
                return Refuse(MovedSymbolRefusal.ReportsNameThisIssuer);
            if (facts.Listings(symbol).All(listing => listing.EquityIssuerId != owner))
                return Refuse(MovedSymbolRefusal.OwnerHasNoListing, owner);
            return HoldsAnotherNumber(facts, symbol, owner, cusip)
                ? Refuse(MovedSymbolRefusal.OwnerHasAnotherNumber, owner)
                : Prove(MovedSymbolProof.Report, owner);
        }

        if (lister is not { } to)
            return Refuse(MovedSymbolRefusal.NoSingleLister);
        if (notTheSameFund is { } unproven)
            return Refuse(unproven, to);
        if (HoldsAnotherNumber(facts, symbol, to, cusip))
            return Refuse(MovedSymbolRefusal.OwnerHasAnotherNumber, to);
        var directory = facts.Directory(symbol);
        if (directory != null && (directory.Count != 1 || !directory.ContainsKey(to)))
            return Refuse(MovedSymbolRefusal.DirectoryNamesAnother, to);
        if (
            facts
                .Reports(symbol)
                .Any(fund =>
                    fund.Registrant.EquityIssuerId != to
                    && fund.Periods.Any(period => period >= span.First)
                )
        )
            return Refuse(MovedSymbolRefusal.ReportsNameAnother, to);

        if (others.Count > 0)
        {
            var before = others.MaxBy(other => other.Last);
            if (
                span.First.DayNumber - before.Last.DayNumber <= GraceDays
                && ReportingRegistrants(facts, before) is [{ EquityIssuerId: { } previous }]
                && previous == to
            )
                return Prove(MovedSymbolProof.BeforeAndAfter, to);
        }

        var family = FamilyOwners(facts, cusip, directory != null);
        if (
            family.GetValueOrDefault(to) < FamilyMembers
            || family.Any(owner => owner.Key != to && owner.Value > 0)
        )
            return Refuse(MovedSymbolRefusal.NumberFamilyNotTheirs, to);
        // Nothing but the archive speaks of a note, so it must have settled on after its old
        // listing stopped trading.
        if (directory == null)
        {
            var old = facts
                .Listings(symbol)
                .Where(listing => listing.EquityIssuerId == recordedOn)
                .Select(listing => facts.LastTraded(listing.Id))
                .ToList();
            if (
                old.Count == 0
                || old.Any(last =>
                    last is not { } day || span.Last.DayNumber <= day.DayNumber + GraceDays
                )
            )
                return Refuse(MovedSymbolRefusal.NotOutlived, to);
        }
        return Prove(MovedSymbolProof.Family, to);
    }

    /// <summary>The issuer a proof gives the number to, whoever holds it now, or null.</summary>
    public static Guid? OwnerOf(MovedSymbolFacts facts, string cusip) =>
        Decide(facts, cusip, null) is { Proof: not null } verdict ? verdict.ToIssuerId : null;

    /// <summary>
    /// Whether a verdict speaks of a symbol another issuer uses: the facts point to one, or one
    /// lists the symbol live where the recorded issuer no longer does.
    /// </summary>
    public static bool ConcernsAnotherIssuer(
        MovedSymbolFacts facts,
        MovedSymbolVerdict verdict,
        Guid recordedOn
    ) =>
        verdict.ToIssuerId != null
        || verdict.UntrackedCik != null
        || !ListsLive(facts, verdict.Symbol, recordedOn)
            && LiveListers(facts, verdict.Symbol).Any(issuer => issuer != recordedOn);

    /// <summary>The recorded issuers' listings whose last trade the rule may ask for.</summary>
    public static List<Guid> LastTradesNeeded(MovedSymbolFacts facts) =>
        facts
            .Numbers.SelectMany(number =>
                facts.LastStretch(number.Cusip) is { } span
                && facts.Directory(span.Symbol) == null
                && LiveLister(facts, span.Symbol, number.EquityIssuerId) != null
                && !ListsLive(facts, span.Symbol, number.EquityIssuerId)
                    ? facts
                        .Listings(span.Symbol)
                        .Where(listing => listing.EquityIssuerId == number.EquityIssuerId)
                        .Select(listing => listing.Id)
                    : []
            )
            .Distinct()
            .ToList();

    /// <summary>
    /// The closes the rule may ask for: the lister's, around the day an old number gave way to the
    /// next. With <paramref name="whoeverHolds"/>, also those <see cref="OwnerOf"/> asks for when
    /// the number already sits on the lister.
    /// </summary>
    public static List<(
        Guid EquityListingId,
        string Cusip,
        DateOnly From,
        DateOnly To
    )> ClosesNeeded(MovedSymbolFacts facts, bool whoeverHolds)
    {
        var needed = new HashSet<(Guid, string, DateOnly, DateOnly)>();
        foreach (var number in facts.Numbers)
        {
            if (facts.LastStretch(number.Cusip) is not { } span)
                continue;
            var listed = ListsLive(facts, span.Symbol, number.EquityIssuerId);
            if (listed && !whoeverHolds)
                continue;
            var lister = LiveLister(facts, span.Symbol, listed ? null : number.EquityIssuerId);
            var next = Next(facts.Under(span.Symbol), span);
            if (lister == null || next == null || !WithinChange(span, next))
                continue;
            foreach (var listing in LiveListings(facts, span.Symbol, lister.Value))
                needed.Add(
                    (
                        listing.Id,
                        span.Cusip,
                        span.Last.AddDays(-CloseMarginDays),
                        next.First.AddDays(CloseMarginDays)
                    )
                );
        }
        return [.. needed];
    }

    // An earlier number of the fund the lister carries today, from before the fund changed trust.
    private static (MovedSymbolProof? Proof, MovedSymbolRefusal? Refusal) SameFund(
        MovedSymbolFacts facts,
        Stretch span,
        List<Stretch> others,
        Guid lister
    )
    {
        var next = Next(others, span);
        var reports = facts.Reports(span.Symbol);
        var current = reports
            .Where(fund => fund.Registrant.EquityIssuerId == lister)
            .Select(fund => fund.SeriesId)
            .Concat(facts.Directory(span.Symbol)?.GetValueOrDefault(lister) ?? [])
            .Distinct()
            .ToList();
        if (current.Count == 0)
            return (null, MovedSymbolRefusal.LaterNumber);
        var earlier = reports
            .Where(fund =>
                fund.Registrant.EquityIssuerId != lister
                && fund.Periods.Any(period =>
                    period >= span.First && period <= span.Last.AddDays(ReportLagDays)
                )
            )
            .Select(fund => fund.SeriesId)
            .Distinct()
            .ToList();
        if (earlier.Any(old => current.Any(now => facts.Leis(old).Overlaps(facts.Leis(now)))))
            return (MovedSymbolProof.SameFundLei, null);
        if (earlier.Count == 0)
            return (null, MovedSymbolRefusal.EarlierUser);
        if (others.Any(other => other.First > next.Last && other.Cusip != next.Cusip))
            return (null, MovedSymbolRefusal.NotTheNumberBefore);
        if (!WithinChange(span, next))
            return (null, MovedSymbolRefusal.GapTooLong);
        return LiveListings(facts, span.Symbol, lister)
            .Any(listing => TradedThrough(facts.Closes(listing.Id, span.Cusip), span, next))
            ? (MovedSymbolProof.Continuous, null)
            : (null, MovedSymbolRefusal.TradingBroke);
    }

    private static bool TradedThrough(
        IReadOnlyList<ChangeClose> closes,
        Stretch span,
        Stretch next
    ) =>
        closes.Count > 5
        && closes[0].Date <= span.Last
        && closes[^1].Date >= next.First
        && closes
            .Zip(closes.Skip(1))
            .All(pair =>
                pair.Second.Date.DayNumber - pair.First.Date.DayNumber <= TradingGapDays
                && pair.First.Close != 0
                && Math.Abs(pair.Second.Close / pair.First.Close - 1) <= TradingStep
            );

    // The first number to settle under the symbol once this one had stopped.
    private static Stretch Next(IEnumerable<Stretch> under, Stretch span) =>
        under
            .Where(other => other.Cusip != span.Cusip && other.First > span.Last)
            .OrderBy(other => other.First)
            .ThenBy(other => other.Last)
            .ThenBy(other => other.Cusip, StringComparer.Ordinal)
            .FirstOrDefault();

    private static Stretch Newest(IEnumerable<Stretch> under) =>
        under
            .OrderByDescending(other => other.First)
            .ThenByDescending(other => other.Last)
            .ThenByDescending(other => other.Cusip, StringComparer.Ordinal)
            .First();

    private static bool WithinChange(Stretch span, Stretch next) =>
        next.First.DayNumber - span.Last.DayNumber <= ChangeDays;

    private static bool ListsLive(MovedSymbolFacts facts, string symbol, Guid? issuerId) =>
        facts.Listings(symbol).Any(listing => listing.EquityIssuerId == issuerId && listing.Active);

    private static IEnumerable<Listing> LiveListings(
        MovedSymbolFacts facts,
        string symbol,
        Guid issuerId
    ) =>
        facts
            .Listings(symbol)
            .Where(listing => listing.EquityIssuerId == issuerId && listing.Active);

    private static IEnumerable<Guid> LiveListers(MovedSymbolFacts facts, string symbol) =>
        facts
            .Listings(symbol)
            .Where(listing => listing.Active && listing.IsReferenceListed)
            .Select(listing => listing.EquityIssuerId)
            .Distinct();

    // The one other issuer with a live reference listing of the symbol.
    private static Guid? LiveLister(MovedSymbolFacts facts, string symbol, Guid? recordedOn) =>
        LiveListers(facts, symbol).Where(issuer => issuer != recordedOn).ToList() is [var only]
            ? only
            : null;

    // The registrants whose annual report names the symbol for a period the number settled in.
    private static List<Registrant> ReportingRegistrants(MovedSymbolFacts facts, Stretch span) =>
        facts
            .Reports(span.Symbol)
            .Where(fund => fund.Periods.Any(period => period >= span.First && period <= span.Last))
            .Select(fund => fund.Registrant)
            .Distinct()
            .ToList();

    private static bool HoldsAnotherNumber(
        MovedSymbolFacts facts,
        string symbol,
        Guid issuerId,
        string cusip
    ) =>
        facts
            .Listings(symbol)
            .Any(listing =>
                listing.EquityIssuerId == issuerId
                && !string.IsNullOrEmpty(listing.SecurityCusip)
                && listing.SecurityCusip != cusip
            );

    // Whose the other numbers of the same first six characters are. For a fund only SEC's fund
    // directory speaks: a stored listing can sit on the fund's adviser.
    private static Dictionary<Guid, int> FamilyOwners(
        MovedSymbolFacts facts,
        string cusip,
        bool isFund
    )
    {
        var owners = new Dictionary<Guid, int>();
        foreach (var member in facts.Family(cusip).Where(member => member != cusip))
        {
            var last = facts.LastStretch(member);
            if (
                facts
                    .Under(last.Symbol)
                    .Any(other => other.Cusip != member && other.First > last.Last)
            )
                continue;
            if (HolderOf(facts, last.Symbol, isFund) is { } owner)
                owners[owner] = owners.GetValueOrDefault(owner) + 1;
        }
        return owners;
    }

    private static Guid? HolderOf(MovedSymbolFacts facts, string symbol, bool isFund)
    {
        if (facts.Directory(symbol) is { } directory)
            return directory.Count == 1 ? directory.Keys.Single() : null;
        if (isFund)
            return null;
        return
            facts
                .Listings(symbol)
                .Where(listing => listing.Active)
                .Select(listing => listing.EquityIssuerId)
                .Distinct()
                .ToList()
                is [var only]
            ? only
            : null;
    }
}
