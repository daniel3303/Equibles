using System.Globalization;
using System.Text.RegularExpressions;
using Equibles.Core.Identity;

namespace Equibles.Integrations.NasdaqNordic.Notices;

// Turns a notice into the one listing event it states. Only the statements the recorded notices make are read, each once
// and with every fact it needs; anything else is unrecognised, because a line is moved on the exchange's word alone.
public static partial class NasdaqNordicNoticeReader
{
    private const string Months =
        "January|February|March|April|May|June|July|August|September|October|November|December";
    private const string Day =
        $@"(?<date>\d{{1,2}} (?:{Months}) \d{{4}}|(?:{Months}) \d{{1,2}}, \d{{4}})";
    private const string Is = "(?:is expected to be|will be|is)";

    // Longest name first, so a First North board is never read as its exchange's main market.
    private static readonly IReadOnlyList<Board> Boards =
    [
        .. NasdaqNordicMarket
            .All.SelectMany(market =>
                NasdaqNordicMarket.Categories.Select(category => new Board(
                    market,
                    category,
                    market.NoticeName(category)
                ))
            )
            .OrderByDescending(board => board.Name.Length),
    ];

    private static readonly string On =
        $"(?<board>{string.Join('|', Boards.Select(board => Regex.Escape(board.Name)))})";

    private static readonly Regex[] Arrivals =
    [
        Statement($"first day of trading on {On} {Is} {Day}"),
        Statement($"has admitted the company's shares to trading on {On} with effect from {Day}"),
    ];

    private static readonly Regex Departure = Statement($"last day of trading on {On} {Is} {Day}");

    // Helsinki and Copenhagen name the board left in one sentence and its last day in another.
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
    ];

    public static NasdaqNordicNoticeEvent Read(NasdaqNordicNoticePage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        var text = (page.Text ?? "").Replace('’', '\'');
        var isins = Isins()
            .Matches(text)
            .Select(match => match.Value)
            .Where(InternationalSecurityIdentifiers.IsValidIsin)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        NasdaqNordicNoticeEvent Unrecognised(string reason) =>
            new() { Reason = reason, StatedIsins = isins };

        var category = page.Source?.Split(" - ", 2);
        if (category is not [_, var name] || !NasdaqNordicNoticeItem.IsEquityCategory(name))
            return Unrecognised("it is not a share notice");
        if (TemporaryRights().IsMatch(page.Headline + "\n" + text))
            return Unrecognised("it speaks of rights or temporary shares");
        var facts = Facts(text);
        if (facts == null)
            return Unrecognised("it states one fact twice");
        if (isins.Count > 1)
            return Unrecognised("it names several securities");
        var isin = facts.GetValueOrDefault("isin") ?? facts.GetValueOrDefault("isin code");
        if (isins.Count == 0 || isin != isins[0])
            return Unrecognised("it states no valid ISIN");
        var symbol =
            facts.GetValueOrDefault("short name") ?? facts.GetValueOrDefault("trading code");
        if (symbol is not { Length: > 0 and <= 32 })
            return Unrecognised("it states no short name or trading code");

        var arrivals = Arrivals
            .SelectMany(statement => Stated(statement, text))
            .Distinct()
            .ToList();
        var departures = DepartedBoards(text);
        if (arrivals.Count > 1 || departures.Count > 1)
            return Unrecognised("it states several boards or days");
        // Words of the other half without its recorded statement mean the notice says more than was read.
        if (arrivals.Count == 0 && ArrivalWords().IsMatch(text))
            return Unrecognised("it speaks of an admission in words that are not recorded");
        if (departures.Count == 0 && DepartureWords().IsMatch(page.Headline + "\n" + text))
            return Unrecognised("it speaks of a removal in words that are not recorded");
        if (arrivals.Count == 0 && departures.Count == 0)
            return Unrecognised("it states no admission or removal");
        var arrival = arrivals.FirstOrDefault();
        var departure = departures.FirstOrDefault();
        if (arrival != null && departure != null)
        {
            if (arrival.Board.Market != departure.Board.Market || arrival.Board == departure.Board)
                return Unrecognised("its boards are not the two of one exchange");
            if (arrival.Date <= departure.Date)
                return Unrecognised("its first day comes before the last one it states");
        }
        var stays = (arrival ?? departure).Board;
        var mic = facts.GetValueOrDefault("mic code");
        if (
            mic == null
                ? arrival != null
                : !stays.Market.RegisterCodes(stays.Category).Contains(mic)
        )
            return Unrecognised("it states no market identifier code of its board");
        return new NasdaqNordicNoticeEvent
        {
            Kind =
                departure == null ? NasdaqNordicNoticeKind.Admission
                : arrival == null ? NasdaqNordicNoticeKind.Removal
                : NasdaqNordicNoticeKind.Move,
            StatedIsins = isins,
            Market = stays.Market,
            Isin = isin,
            Symbol = symbol,
            OrderBookId =
                facts.GetValueOrDefault("order book id") ?? facts.GetValueOrDefault("orderbook id"),
            MarketIdentifierCode = mic,
            TradingCurrency = facts.GetValueOrDefault("trading currency"),
            FromBoard = departure?.Board.Category,
            LastTradingDay = departure?.Date,
            ToBoard = arrival?.Board.Category,
            FirstTradingDay = arrival?.Date,
            Conditional = OpenWording().IsMatch(text),
        };
    }

    private static List<Dated> DepartedBoards(string text)
    {
        var departures = Stated(Departure, text).ToList();
        foreach (var (board, day) in SplitDepartures)
        {
            var boards = board.Matches(text).Select(BoardOf).Distinct().ToList();
            var days = day.Matches(text).Select(DateOf).Distinct().ToList();
            departures.AddRange(
                boards.SelectMany(left => days.Select(date => new Dated(left, date)))
            );
        }
        return departures.Distinct().ToList();
    }

    private static IEnumerable<Dated> Stated(Regex statement, string text) =>
        statement.Matches(text).Select(match => new Dated(BoardOf(match), DateOf(match)));

    private static Board BoardOf(Match match) =>
        Boards.First(board =>
            string.Equals(
                board.Name,
                match.Groups["board"].Value,
                StringComparison.OrdinalIgnoreCase
            )
        );

    private static DateOnly DateOf(Match match) =>
        DateOnly.ParseExact(
            match.Groups["date"].Value,
            ["d MMMM yyyy", "MMMM d, yyyy"],
            CultureInfo.InvariantCulture,
            DateTimeStyles.None
        );

    // "label: value", in one paragraph or in a row's two cells. Null when one label states two values.
    private static Dictionary<string, string> Facts(string text)
    {
        var facts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in text.Split('\n'))
        {
            var cells = line.Split('\t');
            var pair = cells.Length == 2 ? cells : line.Split(':', 2);
            if (pair.Length != 2)
                continue;
            var label = pair[0].Trim().TrimEnd(':').TrimEnd();
            var value = pair[1].Trim();
            if (value.Length == 0 || !Labels.Contains(label))
                continue;
            if (facts.TryGetValue(label, out var stated) && stated != value)
                return null;
            facts[label] = value;
        }
        return facts;
    }

    private static readonly HashSet<string> Labels = new(StringComparer.OrdinalIgnoreCase)
    {
        "isin",
        "isin code",
        "short name",
        "trading code",
        "order book id",
        "orderbook id",
        "mic code",
        "trading currency",
    };

    private static Regex Statement(string pattern) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [GeneratedRegex(@"\b[A-Z]{2}[A-Z0-9]{9}[0-9]\b")]
    private static partial Regex Isins();

    [GeneratedRegex(
        @"subscription right|paid subscription|unit right|interim share|warrant",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex TemporaryRights();

    [GeneratedRegex(
        @"first day of trading|first trading day|admitted to trading|admission to trading|shares to trading",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex ArrivalWords();

    [GeneratedRegex(
        @"last day of trading|last trading day|currently admitted|remov|delist",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex DepartureWords();

    // Read widely on purpose: a word taken for a condition only makes the event wait for the register.
    [GeneratedRegex(
        @"\b(?:provided|expected|subject to|condition\w*|preliminar\w*|anticipated|estimated|assuming|unless|if|planned|intend\w*)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex OpenWording();

    private sealed record Board(
        NasdaqNordicMarket Market,
        NasdaqNordicCategory Category,
        string Name
    );

    private sealed record Dated(Board Board, DateOnly Date);
}
