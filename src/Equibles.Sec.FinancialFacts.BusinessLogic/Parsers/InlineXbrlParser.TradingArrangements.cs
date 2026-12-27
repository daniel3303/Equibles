using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using Equibles.Core.Documents;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

public partial class InlineXbrlParser
{
    // Every detail tag of the disclosure carries this stem, the individual's name included, so an
    // envelope without it names nobody and is answered without building the DOM.
    private const string TradingArrangementStem = "TrdArr";
    private const string ContinuationLocalName = "ix:continuation";
    private const string IndividualAxisName = "IndividualAxis";

    // A longer value is a mis-tagged passage, not a name, a title or one arrangement's terms.
    public const int MaxTradingArrangementNameLength = 256;
    public const int MaxTradingArrangementTermsLength = 4000;

    // A text block may run on through this many continuation fragments before it is given up on.
    private const int MaxContinuationHops = 64;

    private static readonly Regex OrdinalSuffix = new(
        "(?<=[0-9])(st|nd|rd|th)\\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled
    );

    private static readonly Regex DayCountDuration = new(
        "\\AP([0-9]{1,5})D\\z",
        RegexOptions.CultureInvariant | RegexOptions.Compiled
    );

    private static readonly string[] MonthFirstDateFormats =
    [
        "yyyy-MM-dd",
        "M/d/yyyy",
        "M/d/yy",
        "M-d-yyyy",
        "M.d.yyyy",
        "MMMM d, yyyy",
        "MMMM d yyyy",
        "MMM d, yyyy",
        "MMM d yyyy",
        "MMM. d, yyyy",
        "d MMMM yyyy",
        "d MMM yyyy",
    ];

    private static readonly string[] DayFirstDateFormats =
    [
        "yyyy-MM-dd",
        "d/M/yyyy",
        "d/M/yy",
        "d-M-yyyy",
        "d.M.yyyy",
        "d MMMM yyyy",
        "d MMMM, yyyy",
        "d MMM yyyy",
        "d MMM, yyyy",
    ];

    /// <summary>
    /// The trading arrangements the envelope's report says its directors and officers adopted or
    /// terminated in the period. One arrangement is one set of context members: the individual,
    /// plus the arrangement when a person has several. A set that states no adopted or terminated
    /// flag as true, or names nobody, is not an arrangement.
    /// </summary>
    public List<ParsedTradingArrangement> ParseTradingArrangements(string html)
    {
        if (
            string.IsNullOrWhiteSpace(html)
            || !html.Contains(TradingArrangementStem, StringComparison.Ordinal)
        )
            return [];

        var document = _parser.ParseDocument(XhtmlCompatibility.ExpandEmptyElements(html));
        if (document?.DocumentElement == null)
            return [];

        var contexts = BuildContextMap(document);
        var namespaces = BuildNamespaceMap(document);
        Dictionary<string, IElement> continuations = null;

        // The same tagged individual is named in full where first mentioned and by a short form
        // afterwards ("Mr. Sankar"), so every arrangement of theirs takes the first name stated.
        var firstNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var firstTitles = new Dictionary<string, string>(StringComparer.Ordinal);

        var groups = new List<TradingArrangementFacts>();
        var byKey = new Dictionary<string, TradingArrangementFacts>(StringComparer.Ordinal);
        foreach (var element in document.QuerySelectorAll("*"))
        {
            var numeric = string.Equals(
                element.LocalName,
                NonFractionLocalName,
                StringComparison.OrdinalIgnoreCase
            );
            if (
                !numeric
                && !string.Equals(
                    element.LocalName,
                    NonNumericLocalName,
                    StringComparison.OrdinalIgnoreCase
                )
            )
                continue;

            var nameParts = (element.GetAttribute("name") ?? "").Split(':');
            if (
                nameParts.Length != 2
                || !IsSecEcdNamespace(
                    ResolveNamespace(element, nameParts[0])
                        ?? namespaces.GetValueOrDefault(nameParts[0])
                )
            )
                continue;

            var contextRef =
                element.GetAttribute("contextRef") ?? element.GetAttribute("contextref");
            if (
                string.IsNullOrEmpty(contextRef)
                || !contexts.TryGetValue(contextRef, out var context)
            )
                continue;

            var key = string.Join(
                "|",
                context
                    .Dimensions.Select(d => d.Axis + "=" + d.Member)
                    .OrderBy(pair => pair, StringComparer.Ordinal)
            );
            if (!byKey.TryGetValue(key, out var group))
            {
                group = new TradingArrangementFacts
                {
                    Dimensioned = context.Dimensions.Count > 0,
                    Individual = context
                        .Dimensions.FirstOrDefault(d =>
                            IsEcdAxis(d.Axis, IndividualAxisName, namespaces)
                        )
                        ?.Member,
                };
                byKey[key] = group;
                groups.Add(group);
            }
            group.FilerCik ??= context.FilerCik;

            switch (nameParts[1])
            {
                case "Rule10b51ArrAdoptedFlag":
                    group.Rule10b51Adopted |= IsTrue(element, namespaces);
                    break;
                case "NonRule10b51ArrAdoptedFlag":
                    group.NonRule10b51Adopted |= IsTrue(element, namespaces);
                    break;
                case "Rule10b51ArrTrmntdFlag":
                    group.Rule10b51Terminated |= IsTrue(element, namespaces);
                    break;
                case "NonRule10b51ArrTrmntdFlag":
                    group.NonRule10b51Terminated |= IsTrue(element, namespaces);
                    break;
                case "TrdArrIndName" when !numeric:
                    AddText(group, group.Names, firstNames, element);
                    break;
                case "TrdArrIndTitle" when !numeric:
                    AddText(group, group.Titles, firstTitles, element);
                    break;
                case "TrdArrAdoptionDate" when !numeric:
                    AddDate(group.AdoptionDates, element);
                    break;
                case "TrdArrTerminationDate" when !numeric:
                    AddDate(group.TerminationDates, element);
                    break;
                case "TrdArrExpirationDate" when !numeric:
                    AddDate(group.ExpirationDates, element);
                    break;
                case "TrdArrDuration" when !numeric:
                    if (TryDecodeDayCount(element, out var days))
                        group.Durations.Add(days);
                    break;
                case "TrdArrSecuritiesAggAvailAmt" when numeric:
                    if (TryDecodeValue(element, out var amount) && amount > 0)
                        group.Amounts.Add(amount);
                    break;
                case "MtrlTermsOfTrdArrTextBlock" when !numeric:
                    continuations ??= BuildContinuationMap(document);
                    group.Terms.Add(ReadContinuedText(element, continuations));
                    break;
            }
        }

        LendEntityLevelDetails(groups);

        var arrangements = new List<ParsedTradingArrangement>();
        foreach (var group in groups.Where(g => g.StatesAnArrangement))
        {
            var name =
                (group.Individual != null ? firstNames.GetValueOrDefault(group.Individual) : null)
                ?? group.Names.FirstOrDefault();
            if (name == null)
                continue;
            var terms = group.Terms.Distinct(StringComparer.Ordinal).ToList();
            var adoptionDate = Only(group.AdoptionDates);
            var terminationDate = Only(group.TerminationDates);
            var expirationDate = Only(group.ExpirationDates);
            // An arrangement cannot run out before it was adopted, nor be ended after it ran out:
            // such a date is another date of the passage under the expiry tag.
            if (expirationDate < adoptionDate || expirationDate < terminationDate)
                expirationDate = null;
            arrangements.Add(
                new ParsedTradingArrangement
                {
                    IndividualName = name,
                    IndividualTitle =
                        group.Titles.FirstOrDefault()
                        ?? (
                            group.Individual != null
                                ? firstTitles.GetValueOrDefault(group.Individual)
                                : null
                        ),
                    FilerCik = group.FilerCik,
                    Rule10b51Adopted = group.Rule10b51Adopted,
                    NonRule10b51Adopted = group.NonRule10b51Adopted,
                    Rule10b51Terminated = group.Rule10b51Terminated,
                    NonRule10b51Terminated = group.NonRule10b51Terminated,
                    AdoptionDate = adoptionDate,
                    TerminationDate = terminationDate,
                    ExpirationDate = expirationDate,
                    DurationDays = Only(group.Durations),
                    SecuritiesAmount = Only(group.Amounts),
                    Terms =
                        terms.Count == 1
                        && terms[0] != null
                        && terms[0].Length <= MaxTradingArrangementTermsLength
                            ? terms[0]
                            : null,
                }
            );
        }
        return arrangements;
    }

    // A report with a single arrangement sometimes leaves one of its details on the undimensioned
    // context, beside the all-false flags. With one arrangement in the report that detail can only
    // describe it; with several it is ambiguous and stays unread.
    private static void LendEntityLevelDetails(List<TradingArrangementFacts> groups)
    {
        var entityLevel = groups.FirstOrDefault(g => !g.Dimensioned);
        if (entityLevel == null || entityLevel.StatesAnArrangement)
            return;
        var stated = groups.Where(g => g.Dimensioned && g.StatesAnArrangement).ToList();
        if (stated.Count != 1)
            return;

        var only = stated[0];
        Lend(entityLevel.Names, only.Names);
        Lend(entityLevel.Titles, only.Titles);
        Lend(entityLevel.AdoptionDates, only.AdoptionDates);
        Lend(entityLevel.TerminationDates, only.TerminationDates);
        Lend(entityLevel.ExpirationDates, only.ExpirationDates);
        Lend(entityLevel.Durations, only.Durations);
        Lend(entityLevel.Amounts, only.Amounts);
    }

    private static void Lend<T>(ICollection<T> from, ICollection<T> to)
    {
        if (to.Count > 0)
            return;
        foreach (var value in from)
            to.Add(value);
    }

    private static T? Only<T>(HashSet<T> values)
        where T : struct => values.Count == 1 ? values.Single() : null;

    private static bool IsTrue(IElement element, Dictionary<string, string> namespaces) =>
        TryDecodeBoolean(element, namespaces, out var value) && value;

    private static bool IsSecEcdNamespace(string namespaceValue) =>
        Uri.TryCreate(namespaceValue, UriKind.Absolute, out var namespaceUri)
        && namespaceUri.Host == "xbrl.sec.gov"
        && namespaceUri.AbsolutePath.StartsWith("/ecd/", StringComparison.Ordinal);

    private static bool IsEcdAxis(
        string axis,
        string localName,
        Dictionary<string, string> namespaces
    )
    {
        var parts = (axis ?? "").Split(':');
        return parts.Length == 2
            && parts[1] == localName
            && IsSecEcdNamespace(namespaces.GetValueOrDefault(parts[0]));
    }

    private static void AddText(
        TradingArrangementFacts group,
        List<string> values,
        Dictionary<string, string> firstByIndividual,
        IElement element
    )
    {
        var text = CollapseWhitespace(element.TextContent + RestOfCutWord(element));
        if (text == null || text.Length > MaxTradingArrangementNameLength)
            return;
        if (!values.Contains(text))
            values.Add(text);
        if (group.Individual != null)
            firstByIndividual.TryAdd(group.Individual, text);
    }

    // A tag drawn a letter short ("Vice Presiden" + "t, terminated") leaves the end of its last
    // word in the sentence's own text right after it; a name or title takes those letters back.
    private static string RestOfCutWord(IElement element)
    {
        var tagged = element.TextContent;
        if (
            tagged.Length == 0
            || !char.IsLetter(tagged[^1])
            || element.NextSibling is not IText following
        )
            return "";
        return new string(following.Data.TakeWhile(char.IsLetter).ToArray());
    }

    private static void AddDate(HashSet<DateOnly> values, IElement element)
    {
        if (TryDecodeStatedDate(element, out var date))
            values.Add(date);
    }

    /// <summary>
    /// Reads a full date written out in the report ("August 10, 2026", "5/22/2026"). Filers leave
    /// these untransformed as often as not, so the text is read directly; the format only settles
    /// whether a numeric date leads with the day.
    /// </summary>
    private static bool TryDecodeStatedDate(IElement element, out DateOnly date)
    {
        date = default;
        var text = CollapseWhitespace(element.TextContent);
        if (text == null || text.Length > 64)
            return false;
        text = OrdinalSuffix.Replace(text, "").TrimEnd('.', ',', ';').Trim();

        var format = (element.GetAttribute("format") ?? "").Split(':')[^1];
        var dayFirst =
            format.StartsWith("date-day-month", StringComparison.OrdinalIgnoreCase)
            || format.StartsWith("datedaymonth", StringComparison.OrdinalIgnoreCase);
        return DateOnly.TryParseExact(
            text,
            dayFirst ? DayFirstDateFormats : MonthFirstDateFormats,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AllowWhiteSpaces,
            out date
        );
    }

    // Only a day count is exact: a duration written in months or in words has no fixed length.
    private static bool TryDecodeDayCount(IElement element, out int days)
    {
        days = 0;
        var text = CollapseWhitespace(element.TextContent);
        if (text == null)
            return false;

        var format = (element.GetAttribute("format") ?? "").Split(':')[^1];
        if (format.Equals("durday", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(
                    text,
                    NumberStyles.AllowThousands,
                    CultureInfo.InvariantCulture,
                    out days
                )
                && days > 0;
        if (format.Length > 0)
            return false;

        var match = DayCountDuration.Match(text);
        return match.Success
            && int.TryParse(
                match.Groups[1].Value,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out days
            )
            && days > 0;
    }

    private static Dictionary<string, IElement> BuildContinuationMap(IDocument document) =>
        FindByLocalName(document, ContinuationLocalName)
            .Where(c => !string.IsNullOrEmpty(c.GetAttribute("id")))
            .GroupBy(c => c.GetAttribute("id"), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

    // A text block split across the page continues in ix:continuation fragments; a break in the
    // chain leaves half a passage, which is not returned as the arrangement's terms.
    private static string ReadContinuedText(
        IElement element,
        Dictionary<string, IElement> continuations
    )
    {
        var text = new StringBuilder(element.TextContent);
        var next = element.GetAttribute("continuedAt") ?? element.GetAttribute("continuedat");
        for (var hop = 0; !string.IsNullOrEmpty(next); hop++)
        {
            if (hop == MaxContinuationHops || !continuations.TryGetValue(next, out var fragment))
                return null;
            text.Append(' ').Append(fragment.TextContent);
            next = fragment.GetAttribute("continuedAt") ?? fragment.GetAttribute("continuedat");
        }
        return CollapseWhitespace(text.ToString());
    }

    // The facts one set of context members states, whichever of its contexts each sits on: the
    // flags and dates use a duration context and the share count an instant one.
    private sealed class TradingArrangementFacts
    {
        public bool Dimensioned { get; init; }
        public string Individual { get; init; }
        public string FilerCik { get; set; }
        public bool Rule10b51Adopted { get; set; }
        public bool NonRule10b51Adopted { get; set; }
        public bool Rule10b51Terminated { get; set; }
        public bool NonRule10b51Terminated { get; set; }
        public List<string> Names { get; } = [];
        public List<string> Titles { get; } = [];
        public HashSet<DateOnly> AdoptionDates { get; } = [];
        public HashSet<DateOnly> TerminationDates { get; } = [];
        public HashSet<DateOnly> ExpirationDates { get; } = [];
        public HashSet<int> Durations { get; } = [];
        public HashSet<decimal> Amounts { get; } = [];
        public List<string> Terms { get; } = [];

        public bool StatesAnArrangement =>
            Rule10b51Adopted
            || NonRule10b51Adopted
            || Rule10b51Terminated
            || NonRule10b51Terminated;
    }
}
