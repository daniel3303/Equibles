using System.Globalization;
using System.Text.RegularExpressions;
using Equibles.Core.Identity;

namespace Equibles.Integrations.NasdaqNordic.Notices;

// Turns a notice into the listing events it states, one per share class. Only the statements the recorded notices make are
// read, each once and with every fact it needs; anything else is unrecognised, because a line is moved on the exchange's
// word alone.
public static partial class NasdaqNordicNoticeReader
{
    private const string Months =
        "January|February|March|April|May|June|July|August|September|October|November|December"
        + "|Jan|Feb|Mar|Apr|Jun|Jul|Aug|Sep|Oct|Nov|Dec";
    private const string Day =
        $@"(?:(?:Mon|Tues|Wednes|Thurs|Fri|Satur|Sun)day )?(?<date>\d{{1,2}} (?:{Months}) \d{{4}}|(?:{Months}) \d{{1,2}}, \d{{4}})\b";
    private const string Is = "(?:is expected to be|will be|is on|is)";

    // "the company's shares", "its B-shares", "its A-shares and B-shares". Rights and new shares are written otherwise.
    private const string Shares = "(?:ordinary |[A-Z]-shares and )?(?:[A-Z]-)?shares";

    // A First North board is written with its country or without it, and at times as the segment it admits to. Without the
    // country the publisher says which exchange it is. Longest name first, so none is read as another's beginning.
    private static readonly IReadOnlyList<Named> Boards =
    [
        .. NasdaqNordicMarket
            .All.SelectMany(market =>
                new[]
                {
                    new Named(market.MainMarketExchange, market, NasdaqNordicCategory.MainMarket),
                    new Named(market.FirstNorthNoticeName, market, NasdaqNordicCategory.FirstNorth),
                    new Named(
                        Premier(market.FirstNorthNoticeName),
                        market,
                        NasdaqNordicCategory.FirstNorth
                    ),
                }
            )
            .Append(new Named(FirstNorth, null, NasdaqNordicCategory.FirstNorth))
            .Append(new Named(Premier(FirstNorth), null, NasdaqNordicCategory.FirstNorth))
            .OrderByDescending(board => board.Name.Length),
    ];
    private const string FirstNorth = "Nasdaq First North Growth Market";

    private static readonly string On =
        $"(?:the )?(?:regulated market of )?(?<board>{string.Join('|', Boards.Select(board => Regex.Escape(board.Name)))})";

    // Statements of a first trading day. One that names no board admits to the board the notice is filed under, which the
    // stated market identifier code must confirm.
    private static readonly Regex[] Arrivals =
    [
        Statement($"first day of trading on {On} {Is} {Day}"),
        Statement($"first day of trading in the company's {Shares} on {On} {Is} {Day}"),
        Statement($"has admitted the company's {Shares} to trading on {On} with effect from {Day}"),
        Statement($"has admitted the company's {Shares} to trading with effect (?:from )?{Day}"),
        Statement(
            $"applies for admission to trading of its {Shares} on {On}.{{1,300}}? first day of trading is expected to (?:be )?{Day}"
        ),
        Statement($"the {Shares} in .{{1,200}}? will be admitted to trading on {On} as of {Day}"),
        Statement($"'s {Shares} will be traded on {On} as from {Day}"),
        Statement($"the {Shares} of .{{1,200}}? will be listed on {On} on {Day}"),
        Statement($"from {Day},? the {Shares} will be listed on {On}"),
    ];

    private static readonly Regex[] Departures =
    [
        Statement($"last day of trading on {On} {Is} {Day}"),
        Statement(
            $"last (?:trading day|day of trading) in the (?:company's {Shares}|(?:shares|financial instruments) of .{{1,200}}?) on {On} {Is} {Day}"
        ),
        Statement($"last listing day on {On} {Is} {Day}"),
    ];

    // The board left in one sentence and its last day in another.
    private static readonly (Regex Board, Regex Day)[] SplitDepartures =
    [
        (
            Statement($"currently admitted to trading on the {On} regulated market"),
            Statement($"last trading day on the regulated market {Is} {Day}")
        ),
        (
            Statement($"will be removed from trading on {On}"),
            Statement($"last day of trading of the shares in .{{1,200}}? {Is} {Day}")
        ),
        (
            Statement($"will be delisted from {On}"),
            Statement($"will be listed for the last time on {Day}")
        ),
    ];

    // The last day is the one the notice was published on.
    private static readonly Regex DepartureAtOnce = Statement(
        $"has decided to remove the {Shares}(?: and equity rights)? (?:in|of) .{{1,200}}? from trading on {On} with immediate effect"
    );

    // An admission that names the board the share comes from and leaves its last day to the notice of the removal.
    private static readonly Regex[] Origins =
    [
        Statement($"in connection with the company's removal from trading on {On}"),
        Statement($"the {Shares} are currently traded on (?<board>First North Growth Market)\\."),
    ];

    private static readonly Regex Change = Statement(
        $"^As from {Day}, .{{1,200}}? will change (?<what>[^.\\n]+)\\.$"
    );
    private static readonly Regex NewIsin = Statement(
        $"will be traded under (?:a )?new ISIN code (?:with effect|as) from {Day}"
    );

    public static IReadOnlyList<NasdaqNordicNoticeEvent> Read(NasdaqNordicNoticePage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        var text = (page.Text ?? "").Replace('’', '\'').Replace('´', '\'');
        var isins = Isins()
            .Matches(text)
            .Select(match => match.Value)
            .Where(InternationalSecurityIdentifiers.IsValidIsin)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var notice = new Notice(page, text, isins);
        var source = page.Source?.Split(" - ", 2);
        if (
            source is not [var publisher, var category]
            || NasdaqNordicMarket.NoticeBoard(publisher, category) is not { } filed
        )
            return notice.Unrecognised("it is not a share notice");
        if (TradingList().IsMatch(text))
            return notice.Unrelated();
        var place = new Place(filed.Market, filed.Board);
        var arrivals = Arrivals
            .SelectMany(statement => Stated(statement, text, place))
            .Distinct()
            .ToList();
        var departures = DepartedBoards(page, text, place);
        if (
            arrivals.Count + departures.Count == 0
            && (Routine().IsMatch(page.Headline) || ShareCount().IsMatch(text))
        )
            return Reversal().IsMatch(text)
                ? notice.Unrecognised("it can take back an earlier notice")
                : notice.Unrelated();
        if (TemporaryRights().IsMatch(page.Headline + "\n" + text))
            return notice.Unrecognised("it speaks of rights or temporary shares");
        var sections = NasdaqNordicNoticeSection.Read(text);
        if (sections == null)
            return notice.Unrecognised("it states one fact twice");
        if (Change.IsMatch(text) || NewIsin.IsMatch(text))
            return arrivals.Count + departures.Count == 0
                ? ReadChange(notice, sections, place)
                : notice.Unrecognised("it states a change beside an admission or removal");
        return ReadListing(notice, sections, arrivals, departures, place);
    }

    private static IReadOnlyList<NasdaqNordicNoticeEvent> ReadListing(
        Notice notice,
        List<NasdaqNordicNoticeSection> sections,
        List<Dated> arrivals,
        List<Dated> departures,
        Place filed
    )
    {
        var shares = sections.Where(section => section.IsShare).ToList();
        if (shares.Count == 0 || notice.Isins.Count == 0)
            return notice.Unrecognised("it states no valid ISIN");
        if (notice.Isins.Except(sections.Select(section => section.Isin)).Any())
            return notice.Unrecognised(
                notice.Isins.Count > 1 ? "it names several securities" : "it states no valid ISIN"
            );
        if (shares.Any(share => !notice.Isins.Contains(share.Isin)))
            return notice.Unrecognised("it states no valid ISIN");
        if (shares.Any(share => share.Symbol is not { Length: > 0 and <= 32 }))
            return notice.Unrecognised("it states no short name or trading code");
        if (arrivals.Count > 1 || departures.Count > 1)
            return notice.Unrecognised("it states several boards or days");
        var words = Neutral().Replace(notice.Page.Headline + "\n" + notice.Text, "");
        // Words of the other half without its recorded statement mean the notice says more than was read.
        if (arrivals.Count == 0 && ArrivalWords().IsMatch(words))
            return notice.Unrecognised("it speaks of an admission in words that are not recorded");
        if (departures.Count == 0 && DepartureWords().IsMatch(words))
            return notice.Unrecognised("it speaks of a removal in words that are not recorded");
        if (arrivals.Count == 0 && departures.Count == 0)
            return notice.Unrecognised("it states no admission or removal");
        var arrival = arrivals.FirstOrDefault();
        var departure = departures.FirstOrDefault();
        if (arrival != null && departure != null)
        {
            if (
                arrival.Place.Market != departure.Place.Market
                || arrival.Place.Board == departure.Place.Board
            )
                return notice.Unrecognised("its boards are not the two of one exchange");
            if (arrival.Day <= departure.Day)
                return notice.Unrecognised("its first day comes before the last one it states");
        }
        else if (departure is { Day: null })
            return notice.Unrecognised("it states no last day");
        var stays = arrival?.Place ?? departure.Place;
        // A code of another board refuses the notice; none is needed where the statement itself names the board.
        if (
            shares.Any(share =>
                share.MarketIdentifierCode is { } mic
                    ? !stays.Market.RegisterCodes(stays.Board).Contains(mic)
                    : arrival is { Named: false }
            )
        )
            return notice.Unrecognised("it states no market identifier code of its board");
        return shares
            .Select(share => new NasdaqNordicNoticeEvent
            {
                Kind =
                    departure == null ? NasdaqNordicNoticeKind.Admission
                    : arrival == null ? NasdaqNordicNoticeKind.Removal
                    : NasdaqNordicNoticeKind.Move,
                StatedIsins = notice.Isins,
                Market = stays.Market,
                Isin = share.Isin,
                Symbol = share.Symbol,
                OrderBookId = share.OrderBookId,
                MarketIdentifierCode = share.MarketIdentifierCode,
                TradingCurrency = share["trading currency"],
                SegmentCurrency = SegmentCurrency(share),
                FromBoard = departure?.Place.Board,
                LastTradingDay = departure?.Day,
                ToBoard = arrival?.Place.Board,
                FirstTradingDay = arrival?.Day,
                Conditional = OpenWording().IsMatch(words),
            })
            .ToList();
    }

    // A change names no board: the line it speaks of is on the board the notice is filed under, and must carry what the
    // notice says it replaces.
    private static IReadOnlyList<NasdaqNordicNoticeEvent> ReadChange(
        Notice notice,
        List<NasdaqNordicNoticeSection> sections,
        Place filed
    )
    {
        if (sections is not [var facts])
            return notice.Unrecognised("it names several securities");
        var stated = Change
            .Matches(notice.Text)
            .Select(match => (Day: DateOf(match), What: match.Groups["what"].Value))
            .Concat(NewIsin.Matches(notice.Text).Select(match => (DateOf(match), "ISIN code")))
            .Distinct()
            .ToList();
        if (stated is not [var (day, what)])
            return notice.Unrecognised("it states several changes or days");
        var changed = Separators()
            .Split(what)
            .Select(name => name.Trim().ToUpperInvariant())
            .ToHashSet();
        if (
            !changed.IsSubsetOf([
                "ISSUER NAME",
                "ISSUER CODE",
                "ISSUER SYMBOL",
                "SYMBOL",
                "ISIN CODE",
            ])
        )
            return notice.Unrecognised("it states a change that is not recorded");
        var newSymbol = changed.Contains("SYMBOL") || changed.Contains("ISSUER SYMBOL");
        var newIsin = changed.Contains("ISIN CODE");
        var (oldSymbol, symbol) = (facts["old symbol"], facts["new symbol"]);
        if (newSymbol != (oldSymbol != null) || newSymbol != (symbol != null))
            return notice.Unrecognised("its symbols do not match the change it states");
        var formerIsin = facts["old isin code"] ?? facts["current isin"];
        var isin = newIsin ? facts["new isin code"] : facts.Isin;
        if (
            newIsin != (formerIsin != null)
            || isin == null
            || isin == formerIsin
            || !notice.Isins.ToHashSet().SetEquals(newIsin ? [isin, formerIsin] : [isin])
        )
            return notice.Unrecognised("its ISINs do not match the change it states");
        if (!newSymbol && !newIsin)
            return notice.Unrelated();
        if (
            facts["first day of trading with new isin code"] is { } first
            && !DateRegex().Matches(first).Select(DateOf).SequenceEqual([day])
        )
            return notice.Unrecognised("it states several changes or days");
        return
        [
            new NasdaqNordicNoticeEvent
            {
                Kind = newIsin
                    ? NasdaqNordicNoticeKind.IsinChange
                    : NasdaqNordicNoticeKind.SymbolChange,
                StatedIsins = notice.Isins,
                Market = filed.Market,
                Isin = isin,
                FormerIsin = formerIsin,
                Symbol = symbol ?? facts.Symbol,
                FormerSymbol = oldSymbol ?? facts.Symbol,
                OrderBookId = facts.OrderBookId,
                ToBoard = filed.Board,
                FirstTradingDay = day,
                Conditional = OpenWording().IsMatch(notice.Text),
            },
        ];
    }

    private static List<Dated> DepartedBoards(NasdaqNordicNoticePage page, string text, Place filed)
    {
        var departures = Departures
            .SelectMany(statement => Stated(statement, text, filed))
            .ToList();
        foreach (var (board, day) in SplitDepartures)
        {
            var boards = board.Matches(text).Select(match => PlaceOf(match, filed)).ToList();
            var days = day.Matches(text).Select(DateOf).ToList();
            departures.AddRange(
                boards.SelectMany(left => days.Select(date => new Dated(left, date)))
            );
        }
        if (page.PublishedAt is { } published)
            departures.AddRange(
                DepartureAtOnce
                    .Matches(text)
                    .Select(match => new Dated(
                        PlaceOf(match, filed),
                        NasdaqNordicNoticeParser.PublishersDay(published)
                    ))
            );
        if (departures.Count == 0)
            departures.AddRange(
                Origins
                    .SelectMany(origin => origin.Matches(text))
                    .Select(match => new Dated(PlaceOf(match, filed), null))
            );
        return departures.Distinct().ToList();
    }

    private static IEnumerable<Dated> Stated(Regex statement, string text, Place filed) =>
        statement
            .Matches(text)
            .Select(match => new Dated(
                PlaceOf(match, filed),
                DateOf(match),
                match.Groups["board"].Success
            ));

    private static Place PlaceOf(Match match, Place filed)
    {
        if (!match.Groups["board"].Success)
            return filed;
        var board = Boards.FirstOrDefault(board =>
            string.Equals(
                board.Name,
                match.Groups["board"].Value,
                StringComparison.OrdinalIgnoreCase
            )
        );
        return board == null
            ? filed with
            {
                Board = NasdaqNordicCategory.FirstNorth,
            }
            : new Place(board.Market ?? filed.Market, board.Category);
    }

    private static DateOnly DateOf(Match match) =>
        DateOnly.ParseExact(
            match.Groups["date"].Value,
            ["d MMMM yyyy", "MMMM d, yyyy", "d MMM yyyy", "MMM d, yyyy"],
            CultureInfo.InvariantCulture,
            DateTimeStyles.None
        );

    private static string SegmentCurrency(NasdaqNordicNoticeSection share) =>
        share["segment"] is { } segment
        && StockholmSegment().Match(segment) is { Success: true } named
            ? named.Groups["currency"].Value
            : null;

    private static string Premier(string firstNorth) =>
        firstNorth.Replace("First North Growth", "First North Premier Growth");

    private static Regex Statement(string pattern) =>
        new(
            pattern,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline
        );

    [GeneratedRegex(@"\b[A-Z]{2}[A-Z0-9]{9}[0-9]\b")]
    private static partial Regex Isins();

    [GeneratedRegex($"^{Day}$", RegexOptions.CultureInvariant)]
    private static partial Regex DateRegex();

    [GeneratedRegex(@"\s*,\s*|\s*/\s*|\s+and\s+")]
    private static partial Regex Separators();

    [GeneratedRegex(@"^(?:Large|Mid|Small) Cap Stockholm (?<currency>[A-Z]{3})$")]
    private static partial Regex StockholmSegment();

    // Foreign shares the exchange quotes beside their home market, on segments of their own.
    [GeneratedRegex(@"\bFirst North (?:Trading List|NOK)\b", RegexOptions.CultureInvariant)]
    private static partial Regex TradingList();

    // Headlines the exchange gives the notices that leave a listing as it is, those of a share's rights among them.
    [GeneratedRegex(
        @"\bobservation status\b|^(?:lift of )?suspension (?:of trading|in)\b|^(?:trading halt|resumed trading) in |^trading continues: |^change of (?:certified adviser|ICB) |^changes to the .*\bsegments$|\bequity rights? for trading\b|\b(?:subscription|units?) rights?\b|\bright to share issue\b|\bpaid subscription (?:shares|units)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex Routine();

    // New, converted and cancelled shares of a line that stays as it is.
    [GeneratedRegex(
        @"\bshares will be traded as old (?:cooperative )?shares\b|^The share capital of .{1,200}? has been increased\.|\bshares will be traded together with the old\b|\bhas cancelled [\d,]+ (?:cooperative )?shares\.|^New shares in .{1,200}? will be admitted to trading\b|\badmittance (?:to|of) trading of new (?:[A-Z] )?shares will take effect\b|\bnumber of shares (?:of|in) .{1,200}? will be (?:reduced|changed)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline
    )]
    private static partial Regex ShareCount();

    // Read widely on purpose: a word taken for a reversal only holds an earlier event until somebody looks.
    [GeneratedRegex(
        @"\b(?:withdr[ae]w\w*|revok\w*|postpon\w*|annul\w*|no longer be (?:delisted|removed|listed)|not be (?:delisted|removed|listed|admitted)|cancel\w* the (?:listing|delisting|admission|removal|application|decision))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex Reversal();

    [GeneratedRegex(
        @"subscription right|paid subscription|unit right|interim share|warrant",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex TemporaryRights();

    // Sentences that use the words below of something else: a rulebook, an exchange that is not one of these, the prelist a
    // share trades on before its admission, and a suspension.
    [GeneratedRegex(
        @"^According to (?:item|section) .*$|\badmitted to trading on Spotlight Stock Market\b|\bwill be traded for the last time on the regulated market's Prelist\b|\bsuspended until the last day the shares are admitted to trading\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline
    )]
    private static partial Regex Neutral();

    [GeneratedRegex(
        @"first day of trading|first trading day|admitted to trading|admission to trading|admittance to trading|shares to trading|will be (?:listed|traded) on",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex ArrivalWords();

    [GeneratedRegex(
        @"last day of trading|last trading day|last listing day|for the last time|currently (?:admitted|traded|listed)|remov|delist",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex DepartureWords();

    // Read widely on purpose: a word taken for a condition only makes the event wait for the register.
    [GeneratedRegex(
        @"\b(?:provided|expected|subject to|condition\w*|preliminar\w*|anticipated|estimated|assuming|presuming|unless|if|planned|intend\w*)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex OpenWording();

    // A board as notices write it; the exchange is null where the name leaves it to the publisher.
    private sealed record Named(
        string Name,
        NasdaqNordicMarket Market,
        NasdaqNordicCategory Category
    );

    private sealed record Place(NasdaqNordicMarket Market, NasdaqNordicCategory Board);

    private sealed record Dated(Place Place, DateOnly? Day, bool Named = true);

    private sealed record Notice(
        NasdaqNordicNoticePage Page,
        string Text,
        IReadOnlyList<string> Isins
    )
    {
        public IReadOnlyList<NasdaqNordicNoticeEvent> Unrecognised(string reason) =>
            [new NasdaqNordicNoticeEvent { Reason = reason, StatedIsins = Isins }];

        public IReadOnlyList<NasdaqNordicNoticeEvent> Unrelated() =>
            [
                new NasdaqNordicNoticeEvent
                {
                    Kind = NasdaqNordicNoticeKind.Unrelated,
                    StatedIsins = Isins,
                },
            ];
    }
}
