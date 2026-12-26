using Equibles.CommonStocks.Data.Helpers;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// Finds the numbers of the fails archive that no security, claim or alias holds and that an issuer's
/// own evidence leads to. It offers them only: whether a number is the issuer's is judged elsewhere.
/// </summary>
public sealed class UnrecordedCusipRule
{
    /// <summary>Raise it with any change that can offer another number or describe one differently.</summary>
    public const int Version = 2;

    private const int WindowDays = CusipHandoverRule.WindowDays;

    // Guards against numbers that hand over to each other within one window.
    private const int MaximumHops = 12;

    // Filers switch numbers late, and a thinly traded number's first recorded fail comes late, so
    // the quarter in which the holders moved can lie on either side of the nominal one.
    private const int QuartersBefore = 2;
    private const int QuartersAfter = 3;

    // The first quarter-end 13F positions are stored for; a number gone before it owes nothing.
    private static readonly DateOnly Oldest = new(2020, 3, 31);

    private readonly CusipSpanArchive _archive;
    private readonly IReadOnlyDictionary<Guid, (string Symbol, string Cusip)> _issuers;
    private readonly ILookup<Guid, string> _ownCusips;
    private readonly HashSet<string> _unrecorded;

    /// <summary>Prepares the search for one state of the archive and of the records.</summary>
    /// <param name="archive">Every span of the fails archive.</param>
    /// <param name="issuers">The issuers a number may be offered to, with main ticker and main number.</param>
    /// <param name="ownCusips">Every number each issuer holds.</param>
    /// <param name="holders">The issuers holding each number, whether or not a number may be offered to them.</param>
    public UnrecordedCusipRule(
        CusipSpanArchive archive,
        IReadOnlyDictionary<Guid, (string Ticker, string Cusip)> issuers,
        ILookup<Guid, string> ownCusips,
        ILookup<string, Guid> holders
    )
    {
        _archive = archive;
        _issuers = issuers.ToDictionary(
            entry => entry.Key,
            entry => (TickerNormalizer.ArchiveSymbol(entry.Value.Ticker), entry.Value.Cusip)
        );
        _ownCusips = ownCusips;
        _unrecorded = archive
            .Cusips.Where(cusip =>
                !holders.Contains(cusip) && archive.OfCusip(cusip).Max(span => span.Last) >= Oldest
            )
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// The quarter-ends at which the holders of a number are compared with those of
    /// <see cref="UnrecordedCusip.ComparedCusips"/>, oldest first.
    /// </summary>
    public static IReadOnlyList<DateOnly> ComparedQuarters(
        DateOnly quarterBefore,
        DateOnly lastSettledOn,
        DateOnly quarterAfter
    )
    {
        var first = lastSettledOn < quarterBefore ? lastSettledOn : quarterBefore;
        for (var step = 0; step < QuartersBefore; step++)
            first = QuarterEndBefore(first);
        var through = quarterAfter;
        for (var step = 0; step < QuartersAfter; step++)
            through = QuarterEndAfter(through);
        var quarters = new List<DateOnly>();
        for (var quarter = first; quarter <= through; quarter = QuarterEndAfter(quarter))
            quarters.Add(quarter);
        return quarters;
    }

    /// <summary>The symbols whose cover-page statements <see cref="Find"/> needs.</summary>
    public IReadOnlySet<string> Symbols =>
        _unrecorded
            .SelectMany(_archive.OfCusip)
            .Select(span => span.Symbol)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>The numbers to offer, each with the issuer it is offered to.</summary>
    /// <param name="statements">Who stated each archive symbol on a cover page, and when.</param>
    public IReadOnlyList<UnrecordedCusip> Find(
        ILookup<string, (Guid IssuerId, DateOnly FiledOn)> statements
    )
    {
        var offers = new Dictionary<(Guid IssuerId, string Cusip), Offer>();
        foreach (var span in _unrecorded.SelectMany(_archive.OfCusip))
        {
            var stating = statements[span.Symbol]
                .Where(statement =>
                    statement.FiledOn >= span.First
                    && statement.FiledOn <= span.Last.AddDays(WindowDays)
                )
                .Select(statement => statement.IssuerId)
                .Distinct()
                .Where(_issuers.ContainsKey)
                .Select(issuerId => OfferTo(offers, issuerId, span.Cusip));
            foreach (var offer in stating)
            {
                offer.IsStated = true;
                offer.Symbols.Add(span.Symbol);
            }
        }
        foreach (var issuerId in _issuers.Keys)
            FollowBack(offers, issuerId);

        var offered = offers.Keys.ToLookup(key => key.IssuerId, key => key.Cusip);
        return offers
            .Select(entry => Describe(entry.Key.IssuerId, entry.Key.Cusip, entry.Value, offered))
            .OrderBy(row => row.Cusip, StringComparer.Ordinal)
            .ThenBy(row => row.IssuerId)
            .ToList();
    }

    // From each number the issuer has, to the one that ended on the same symbol where it began, and
    // on from there.
    private void FollowBack(Dictionary<(Guid IssuerId, string Cusip), Offer> offers, Guid issuerId)
    {
        var seen = _ownCusips[issuerId].ToHashSet(StringComparer.Ordinal);
        var pending = new Queue<string>(seen);
        while (pending.TryDequeue(out var number))
        {
            foreach (var span in _archive.OfCusip(number))
            {
                var ended = _archive
                    .OfSymbol(span.Symbol)
                    .Where(other =>
                        other.Cusip != number
                        && _unrecorded.Contains(other.Cusip)
                        && other.First < span.First
                        && IsNear(other.Last, span.First)
                    );
                foreach (var other in ended)
                {
                    var offer = OfferTo(offers, issuerId, other.Cusip);
                    offer.IsContinued = true;
                    offer.Symbols.Add(span.Symbol);
                    if (seen.Add(other.Cusip))
                        pending.Enqueue(other.Cusip);
                }
            }
        }
    }

    private UnrecordedCusip Describe(
        Guid issuerId,
        string cusip,
        Offer offer,
        ILookup<Guid, string> offered
    )
    {
        var spans = _archive.OfCusip(cusip);
        var mainSymbol = _issuers[issuerId].Symbol;
        var symbol = spans.Any(span => span.Symbol == mainSymbol)
            ? mainSymbol
            : spans
                .Where(span => offer.Symbols.Contains(span.Symbol))
                .OrderByDescending(span => span.Last)
                .ThenBy(span => span.Symbol, StringComparer.Ordinal)
                .First()
                .Symbol;
        var (last, _) = End(cusip, symbol);
        var known = _ownCusips[issuerId]
            .Concat(offered[issuerId])
            .ToHashSet(StringComparer.Ordinal);

        var next = Next(issuerId, cusip, symbol, known);
        var handover = next?.First ?? last.AddDays(1);
        var quarterBefore = QuarterEndBefore(handover);
        var quarterAfter = QuarterEndAfter(quarterBefore);
        var chain = Chain(issuerId, next, known)
            .Select(span => new ChainedCusip(span.Cusip, span.First))
            .ToList();
        string AliveAt(DateOnly quarter) => ChainedCusip.AliveAt(chain, quarter);

        return new UnrecordedCusip
        {
            IssuerId = issuerId,
            Cusip = cusip,
            Symbol = symbol,
            IsStated = offer.IsStated,
            IsContinued = offer.IsContinued,
            FirstSettledOn = spans.Where(span => span.Symbol == symbol).Min(span => span.First),
            LastSettledOn = last,
            NextCusip = next?.Cusip,
            NextStartsOn = next?.First,
            NextCusipAtQuarterAfter = AliveAt(quarterAfter),
            QuarterBefore = quarterBefore,
            QuarterAfter = quarterAfter,
            Chain = chain,
            ComparedCusips =
                next != null
                    ?
                    [
                        .. ComparedQuarters(quarterBefore, last, quarterAfter)
                            .Where(quarter => quarter >= quarterAfter)
                            .Select(AliveAt)
                            .Distinct(StringComparer.Ordinal),
                    ]
                    :
                    [
                        .. _ownCusips[issuerId]
                            .Distinct(StringComparer.Ordinal)
                            .Order(StringComparer.Ordinal),
                    ],
        };
    }

    // The next number and those that replace it in turn, each beginning after the one before.
    private List<CusipSpan> Chain(Guid issuerId, CusipSpan next, IReadOnlySet<string> known)
    {
        var chain = new List<CusipSpan>();
        while (
            next != null
            && chain.Count <= MaximumHops
            && (chain.Count == 0 || next.First > chain[^1].First)
        )
        {
            chain.Add(next);
            next = Next(issuerId, next.Cusip, next.Symbol, known);
        }
        return chain;
    }

    // The span that takes over: under the main symbol first, then under a symbol the number ended
    // with, then another number of the issuer that begins where this one ends. The last kind follows
    // a change of symbol and number on one day, and only leads to a number the issuer has.
    private CusipSpan Next(Guid issuerId, string cusip, string symbol, IReadOnlySet<string> known)
    {
        var (last, lastSymbol) = End(cusip, symbol);
        var (mainSymbol, mainCusip) = _issuers[issuerId];
        var line = _archive
            .OfCusip(cusip)
            .Where(span => span.Last >= last.AddDays(-WindowDays))
            .Select(span => span.Symbol)
            .Append(lastSymbol)
            .Append(symbol)
            .ToHashSet(StringComparer.Ordinal);
        return line.Append(mainSymbol)
            .Distinct()
            .SelectMany(_archive.OfSymbol)
            .Concat(known.SelectMany(_archive.OfCusip))
            .Where(span =>
                span.Cusip != cusip
                && known.Contains(span.Cusip)
                && IsNear(span.First, last)
                && _archive.OfCusip(span.Cusip)[0].First >= last.AddDays(-WindowDays)
            )
            .OrderBy(span =>
                span.Symbol == mainSymbol ? 0
                : line.Contains(span.Symbol) ? 1
                : span.Cusip == mainCusip ? 2
                : 3
            )
            .ThenBy(span => span.First)
            .ThenBy(span => span.Cusip, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    // The day a number's stretch from one symbol ends, a rename of the same number included.
    private (DateOnly Last, string Symbol) End(string cusip, string symbol)
    {
        var spans = _archive.OfCusip(cusip);
        var last = spans.Where(span => span.Symbol == symbol).Max(span => span.Last);
        while (
            spans
                .Where(span => span.First <= last.AddDays(WindowDays) && span.Last > last)
                .MaxBy(span => span.Last)
                is { } later
        )
            (last, symbol) = (later.Last, later.Symbol);
        return (last, symbol);
    }

    private static Offer OfferTo(
        Dictionary<(Guid IssuerId, string Cusip), Offer> offers,
        Guid issuerId,
        string cusip
    )
    {
        if (!offers.TryGetValue((issuerId, cusip), out var offer))
            offers[(issuerId, cusip)] = offer = new Offer();
        return offer;
    }

    private static bool IsNear(DateOnly one, DateOnly other) =>
        Math.Abs(one.DayNumber - other.DayNumber) <= WindowDays;

    internal static DateOnly QuarterEndBefore(DateOnly day) =>
        new DateOnly(day.Year, (day.Month - 1) / 3 * 3 + 1, 1).AddDays(-1);

    internal static DateOnly QuarterEndAfter(DateOnly quarterEnd) =>
        quarterEnd.AddDays(1).AddMonths(3).AddDays(-1);

    private sealed class Offer
    {
        public bool IsStated { get; set; }
        public bool IsContinued { get; set; }
        public HashSet<string> Symbols { get; } = new(StringComparer.Ordinal);
    }
}
