using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.ReportedStatements;

/// <summary>
/// Parses one of SEC's rendered statement R-files (<c>R#.htm</c>) — the HTML table SEC builds
/// from a filing's own presentation/calculation/label linkbases — into a
/// <see cref="ReportedStatementPayload"/> (period columns + line-item rows) plus the metadata the
/// parse step needs. Values are kept as the issuer presented them (the scale note is preserved,
/// not applied) so the statement renders exactly as filed; each row carries the XBRL concept SEC
/// tagged it with (from the <c>defref_</c> drill-down handle) for free.
/// </summary>
public static class RFileStatementParser
{
    private static readonly string[] DateFormats = ["MMM. d, yyyy", "MMM d, yyyy", "MMMM d, yyyy"];

    // The XBRL concept handle SEC embeds on each row's drill-down link, e.g.
    // defref_us-gaap_NetIncomeLoss → taxonomy "us-gaap", concept "NetIncomeLoss".
    private static readonly Regex ConceptPattern = new(
        @"defref_([A-Za-z0-9-]+)_([A-Za-z0-9]+)",
        RegexOptions.Compiled
    );

    private static readonly Regex PresentationContextPattern = new(
        @"defref_[A-Za-z0-9_-]+=[A-Za-z0-9_-]+",
        RegexOptions.Compiled
    );

    private static readonly Regex HeadingReferencePattern = new(
        @"^\s*(?:top\.)?Show\.showAR\s*\(\s*this\s*,\s*'(?<reference>defref_[^']+)'\s*,\s*window\s*\)\s*;?\s*$",
        RegexOptions.Compiled
    );

    private static readonly Regex PlainDuration = new(
        @"^(?:\d{1,2} (?:Months?|Weeks?)|Years?) Ended$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private static readonly Regex ShareScalePattern = new(
        @"\bshares?\s+in\s+(?<scale>Units|Unscaled|Thousands|Millions|Billions)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private static readonly Regex PerSharePrefix = new(
        @"(?:/|\bper)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    internal const string LegalEntityReferencePrefix =
        ReportedStatementRow.LegalEntityReferencePrefix;

    private static readonly Regex DurationMonthsPattern = new(
        @"(\d+)\s+Month",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private static readonly Regex DurationWeeksPattern = new(
        @"(\d+)\s+Week",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    // One "<subject> in <magnitude>" segment of the scale note; segments are
    // comma-separated, so the subject is everything since the last comma.
    private static readonly Regex ScaleSegmentPattern = new(
        @"(?:^|,)\s*(?<before>.*?)(?:\bin\s+)?(?<scale>Units|Unscaled|Thousands|Millions|Billions)\b(?<after>[^,]*)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    // The note's leading ISO currency code, rendered as "<code> (<symbol>)" —
    // "USD ($)", "EUR (€)", "CAD ($)".
    private static readonly Regex CurrencyCodePattern = new(
        @"(?<![A-Za-z])([A-Za-z]{3})\s*\(",
        RegexOptions.Compiled
    );

    private static readonly Regex ColumnCurrencyCodePattern = new(
        @"(?<![A-Za-z])([A-Za-z]{3})\s*\(",
        RegexOptions.Compiled
    );

    // An ISO code with its rendered sign, "KRW (₩)", "BRL (R$)", "SEK (kr)"; the sign is what a
    // sign-only scale segment ("₩ in Millions") names. SEC renders the code in capitals, which
    // keeps member labels such as "Net (Loss)" out.
    private static readonly Regex CurrencySignPattern = new(
        @"(?<![A-Za-z])(?<code>[A-Z]{3})\s*\((?<sign>[^()\s]{1,4})\)",
        RegexOptions.Compiled
    );

    private static readonly Regex DatePattern = new(
        @"(?<![A-Za-z])(?:Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Sept|Oct|Nov|Dec)(?:\.|[a-z]+)?\s+\d{1,2},\s+\d{4}(?!\d)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    public static RFileStatement Parse(string html)
    {
        var result = new RFileStatement();
        if (string.IsNullOrWhiteSpace(html))
        {
            return result;
        }

        var document = new HtmlParser().ParseDocument(html);
        var table = document.QuerySelector("table.report");
        if (table == null)
        {
            return result;
        }

        var (scaleNote, currency, scale, shareScale) = ParseTitle(table);
        var columns = ParseColumns(table, scaleNote, out var plainPeriodColumns);
        var rows = ParseRows(table, out var headings);
        result.HasLegalEntityReference = table
            .QuerySelectorAll("a[onclick]")
            .Any(link =>
                HeadingReference(link.GetAttribute("onclick"))
                    ?.StartsWith(LegalEntityReferencePrefix, StringComparison.Ordinal) == true
            );
        if (rows.Count == 0)
        {
            return result;
        }

        result.Payload = new ReportedStatementPayload
        {
            ScaleNote = scaleNote,
            Columns = columns,
            Rows = rows,
        };
        result.Currency = currency;
        result.Scale = scale;
        result.ShareScale = shareScale;
        result.RowHeadings = headings;
        result.PlainPeriodColumns = plainPeriodColumns;
        SetPrimaryPeriod(result, columns);
        return result;
    }

    private static (string ScaleNote, string Currency, long Scale, long? ShareScale) ParseTitle(
        IElement table
    )
    {
        var titleCell = table.QuerySelector("th.tl");
        var title = Clean(titleCell?.TextContent);
        if (string.IsNullOrEmpty(title))
        {
            return (null, null, 1, 1);
        }

        // The scale / currency note is the tail after the last " - ", e.g.
        // "... OPERATIONS (Unaudited) - USD ($)  shares in Thousands, $ in Millions".
        var dash = title.LastIndexOf(" - ", StringComparison.Ordinal);
        var breakTail = TextAfterLastBreak(titleCell);
        var note =
            dash >= 0 ? title[(dash + 3)..].Trim()
            : !string.IsNullOrWhiteSpace(breakTail) ? breakTail
            : title;
        var haystack = note;

        return (note, ParseCurrency(haystack), ParseMoneyScale(haystack), ParseShareScale(title));
    }

    private static long? ParseShareScale(string title)
    {
        var scales = ShareScalePattern
            .Matches(title)
            .Where(match => !PerSharePrefix.IsMatch(title[..match.Index]))
            .Select(match =>
                match.Groups["scale"].Value.ToLowerInvariant() switch
                {
                    "billions" => 1_000_000_000L,
                    "millions" => 1_000_000L,
                    "thousands" => 1_000L,
                    _ => 1L,
                }
            )
            .Distinct()
            .ToList();
        return scales.Count switch
        {
            0 => 1L,
            1 => scales[0],
            _ => null,
        };
    }

    private static string TextAfterLastBreak(IElement element)
    {
        var lineBreak = element?.QuerySelectorAll("br").LastOrDefault();
        if (lineBreak == null)
        {
            return null;
        }
        var builder = new StringBuilder();
        for (var node = lineBreak.NextSibling; node != null; node = node.NextSibling)
        {
            builder.Append(' ').Append(node.TextContent);
        }
        return Clean(builder.ToString());
    }

    private static string ParseCurrency(string haystack)
    {
        var match = CurrencyCodePattern.Match(haystack);
        return match.Success ? match.Groups[1].Value.ToUpperInvariant() : null;
    }

    private static IReadOnlyList<string> ParseCurrencies(string haystack) =>
        CurrencyCodePattern
            .Matches(haystack ?? string.Empty)
            .Select(match => match.Groups[1].Value.ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();

    // The note scales each unit family in its own segment — "$ in Thousands",
    // "shares in Millions", "$ / shares in Thousands" — and only the money segment may
    // set the statement scale: "USD ($) shares in Thousands" presents dollars UNSCALED,
    // so treating any "in Thousands" as the money scale inflates every money cell 1000×
    // downstream. A subject-less "(In Thousands)" (old-style title) applies to money.
    private static long ParseMoneyScale(string haystack)
    {
        return MoneyScaleSegments(haystack).FirstOrDefault()?.Scale ?? 1L;
    }

    // Columns come from the header rows: the row of period-end dates is the column set; an earlier
    // header row of duration groups ("3 Months Ended", colspan-spanned) maps a duration to each
    // column. A balance sheet has only the date row (no durations) — its columns are instants.
    private static List<ReportedStatementColumn> ParseColumns(
        IElement table,
        string scaleNote,
        out List<bool> plainPeriodColumns
    )
    {
        plainPeriodColumns = [];
        var durationByColumn = new List<string>();
        var headerRows = table
            .QuerySelectorAll("tr")
            .Where(r => r.QuerySelectorAll("th.th").Length > 0)
            .ToList();

        var dateRow = headerRows.LastOrDefault(r =>
            r.QuerySelectorAll("th.th").Any(c => IsDate(c.TextContent))
        );
        if (dateRow == null)
        {
            return [];
        }

        var durationRow = headerRows.FirstOrDefault(r =>
            r != dateRow
            && r.QuerySelectorAll("th.th")
                .Any(c => !IsDate(c.TextContent) && !string.IsNullOrWhiteSpace(c.TextContent))
        );
        var hasDurations = durationRow != null;
        var hasOtherHeader = headerRows.Any(row => row != dateRow && row != durationRow);
        if (hasDurations)
        {
            foreach (var cell in durationRow.QuerySelectorAll("th.th"))
            {
                var span = ParseSpan(cell.GetAttribute("colspan"));
                for (var i = 0; i < span; i++)
                {
                    durationByColumn.Add(Clean(cell.TextContent));
                }
            }
        }

        var columns = new List<ReportedStatementColumn>();
        // A date cell's duration sits at its table column, which counts the colspan of the cells
        // before it: a header without a footnote over footnoted values spans its td.fn column too.
        var periodCells = new List<(IElement Cell, int Start)>();
        var tableColumn = 0;
        foreach (var cell in dateRow.QuerySelectorAll("th.th"))
        {
            if (!IsFootnoteCell(cell))
            {
                periodCells.Add((cell, tableColumn));
            }
            tableColumn += ParseSpan(cell.GetAttribute("colspan"));
        }
        var dateCells = periodCells.Select(period => period.Cell).ToList();
        var titleCurrencies = ParseCurrencies(scaleNote);
        var unambiguousStatementCurrency = titleCurrencies.Count == 1 ? titleCurrencies[0] : null;
        var titleSign =
            unambiguousStatementCurrency == null
                ? null
                : ParseCurrencySign(scaleNote, unambiguousStatementCurrency);
        var headers = dateCells.Select(cell => Clean(cell.TextContent)).ToList();
        var columnUnits = headers
            .Select(header =>
            {
                var explicitCurrency = ParseColumnCurrency(header);
                return explicitCurrency != null
                    ? new ColumnUnit(explicitCurrency, ParseCurrencySign(header, explicitCurrency))
                    : new ColumnUnit(unambiguousStatementCurrency, titleSign);
            })
            .ToList();
        var units = new StatementUnits(columnUnits.Where(unit => unit.Currency != null).ToList());
        for (var i = 0; i < headers.Count; i++)
        {
            var header = headers[i];
            var (label, periodEnd) = ParseDateLabel(header);
            var explicitCurrency = ParseColumnCurrency(header);
            var unit = columnUnits[i];
            var ambiguousCurrency = explicitCurrency == null && titleCurrencies.Count > 1;
            var duration =
                periodCells[i].Start < durationByColumn.Count
                    ? durationByColumn[periodCells[i].Start]
                    : null;
            plainPeriodColumns.Add(
                !hasOtherHeader
                    && dateCells[i].QuerySelector("a[onclick]") == null
                    && periodEnd != null
                    && header == label
                    && (!hasDurations || (duration != null && PlainDuration.IsMatch(duration)))
                    && durationRow?.QuerySelector("a[onclick]") == null
            );
            columns.Add(
                new ReportedStatementColumn
                {
                    Label = label,
                    PeriodEnd = periodEnd,
                    Currency = unit.Currency,
                    Scale = ambiguousCurrency
                        ? null
                        : ParseColumnMoneyScale(header, unit, units, scaleNote),
                    PerShareScale = ambiguousCurrency
                        ? null
                        : ParseColumnPerShareScale(header, unit, units, scaleNote),
                    Duration = duration,
                    IsInstant = !hasDurations,
                }
            );
        }
        return columns;
    }

    // A column footnote ("[1]") is its own header cell, spanned by the duration header, and each
    // row answers it with a td.fn cell ParseRows never reads; as a period column it would leave
    // every row's values shorter than the columns.
    private static bool IsFootnoteCell(IElement cell)
    {
        var footnotes = cell.QuerySelectorAll("sup");
        if (footnotes.Length == 0 || IsDate(cell.TextContent))
        {
            return false;
        }
        var text = cell.TextContent;
        foreach (var footnote in footnotes)
        {
            text = text.Replace(footnote.TextContent, string.Empty);
        }
        return string.IsNullOrWhiteSpace(Clean(text));
    }

    private static string ParseCurrencySign(string text, string currency) =>
        CurrencySignPattern
            .Matches(text ?? string.Empty)
            .Where(match =>
                string.Equals(
                    match.Groups["code"].Value,
                    currency,
                    StringComparison.OrdinalIgnoreCase
                )
            )
            .Select(match => match.Groups["sign"].Value)
            .FirstOrDefault();

    private static bool IsCurrencySign(string text) =>
        !string.IsNullOrEmpty(text)
        && text.Any(character =>
            CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.CurrencySymbol
        );

    private static long? ParseColumnMoneyScale(
        string header,
        ColumnUnit unit,
        StatementUnits units,
        string scaleNote
    )
    {
        var headerSegments = MoneyScaleSegments(header);
        if (headerSegments.Count > 0)
        {
            return ResolveColumnMoneyScale(headerSegments, unit, units);
        }

        var titleSegments = MoneyScaleSegments(scaleNote);
        return titleSegments.Count == 0 ? 1L : ResolveColumnMoneyScale(titleSegments, unit, units);
    }

    private static long? ResolveColumnMoneyScale(
        IReadOnlyList<MoneyScaleSegment> segments,
        ColumnUnit unit,
        StatementUnits units
    )
    {
        var currency = unit.Currency;
        if (!string.IsNullOrWhiteSpace(currency))
        {
            var currencyScales = segments
                .Where(segment => segment.Currencies.Contains(currency, StringComparer.Ordinal))
                .Select(segment => segment.Scale)
                .Distinct()
                .ToList();
            if (currencyScales.Count == 1)
            {
                return currencyScales[0];
            }
            if (currencyScales.Count > 1)
            {
                return null;
            }
        }

        if (!string.IsNullOrWhiteSpace(currency) && unit.Sign != null)
        {
            return ResolveSignedColumnScale(segments, unit, units);
        }

        var globalScales = segments
            .Where(segment => segment.Currencies.Count == 0)
            .Select(segment => segment.Scale)
            .Distinct()
            .ToList();
        if (globalScales.Count == 1)
        {
            return globalScales[0];
        }
        if (globalScales.Count > 1)
        {
            return null;
        }

        if (
            !string.IsNullOrWhiteSpace(currency)
            && segments.Any(segment => segment.Currencies.Count > 0)
        )
        {
            return null;
        }

        var allScales = segments.Select(segment => segment.Scale).Distinct().ToList();
        return allScales.Count == 1 ? allScales[0] : null;
    }

    // SEC writes one "<sign> in <magnitude>" segment per scaled unit ("$ in Thousands, ₩ in
    // Millions"; CAD and USD give "$ in Thousands, $ in Thousands") and omits unscaled units.
    // A sign shared by more currencies than it has segments cannot say which one is scaled.
    private static long? ResolveSignedColumnScale(
        IReadOnlyList<MoneyScaleSegment> segments,
        ColumnUnit unit,
        StatementUnits units
    )
    {
        var signScales = segments
            .Where(segment =>
                segment.Currencies.Count == 0
                && string.Equals(segment.Sign, unit.Sign, StringComparison.Ordinal)
            )
            .Select(segment => segment.Scale)
            .ToList();
        if (signScales.Count > 0)
        {
            // Units are never scaled whether listed or omitted; otherwise each currency sharing
            // the sign needs its own segment, and surplus segments must agree.
            var distinct = signScales.Distinct().ToList();
            var sharing = units.CurrenciesWithSign(unit.Sign, units.PinnedByCode(segments));
            return distinct.Count == 1 && (distinct[0] == 1L || signScales.Count >= sharing)
                ? distinct[0]
                : null;
        }

        var globalScales = segments
            .Where(segment => segment.Currencies.Count == 0 && !units.BindsSign(segment))
            .Select(segment => segment.Scale)
            .Distinct()
            .ToList();
        if (globalScales.Count > 0)
        {
            return globalScales.Count == 1 ? globalScales[0] : null;
        }

        // Every segment scales another sign's unit, so this one is printed unscaled; an ISO code
        // naming a currency absent from the columns leaves the column unresolved.
        return segments.All(units.CanScaleAnotherUnit) ? 1L : null;
    }

    private static long? ParseColumnPerShareScale(
        string header,
        ColumnUnit unit,
        StatementUnits units,
        string scaleNote
    )
    {
        var headerSegments = PerShareScaleSegments(header);
        if (headerSegments.Count > 0)
        {
            return ResolveColumnMoneyScale(headerSegments, unit, units);
        }

        var titleSegments = PerShareScaleSegments(scaleNote);
        return titleSegments.Count == 0 ? 1L : ResolveColumnMoneyScale(titleSegments, unit, units);
    }

    private static List<MoneyScaleSegment> MoneyScaleSegments(string haystack)
    {
        var result = new List<MoneyScaleSegment>();
        foreach (Match match in ScaleSegmentPattern.Matches(haystack ?? string.Empty))
        {
            var subject = $"{match.Groups["before"].Value} {match.Groups["after"].Value}";
            if (subject.Contains("share", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var scale = match.Groups["scale"].Value.ToLowerInvariant() switch
            {
                "billions" => 1_000_000_000L,
                "millions" => 1_000_000L,
                "thousands" => 1_000L,
                _ => 1L,
            };
            var currencies = CurrencyCodePattern
                .Matches(subject)
                .Select(match => match.Groups[1].Value.ToUpperInvariant())
                .Distinct(StringComparer.Ordinal)
                .ToList();
            result.Add(Segment(scale, currencies, match.Groups["before"].Value));
        }
        return result;
    }

    private static List<MoneyScaleSegment> PerShareScaleSegments(string haystack)
    {
        var result = new List<MoneyScaleSegment>();
        foreach (Match match in ScaleSegmentPattern.Matches(haystack ?? string.Empty))
        {
            var subject = $"{match.Groups["before"].Value} {match.Groups["after"].Value}";
            if (
                !subject.Contains("per share", StringComparison.OrdinalIgnoreCase)
                && !Regex.IsMatch(subject, @"/\s*shares?\b", RegexOptions.IgnoreCase)
            )
            {
                continue;
            }
            var scale = match.Groups["scale"].Value.ToLowerInvariant() switch
            {
                "billions" => 1_000_000_000L,
                "millions" => 1_000_000L,
                "thousands" => 1_000L,
                _ => 1L,
            };
            var currencies = CurrencyCodePattern
                .Matches(subject)
                .Select(match => match.Groups[1].Value.ToUpperInvariant())
                .Distinct(StringComparer.Ordinal)
                .ToList();
            result.Add(Segment(scale, currencies, match.Groups["before"].Value));
        }
        return result;
    }

    private static List<ReportedStatementRow> ParseRows(
        IElement table,
        out List<RFileHeading> headings
    )
    {
        headings = [];
        var rows = new List<ReportedStatementRow>();
        var inSection = false;
        string presentationContext = null;
        RFileHeading heading = null;

        foreach (var tr in table.QuerySelectorAll("tr"))
        {
            if (tr.ClassList.Contains("rh"))
            {
                var contextCell = tr.QuerySelector("td.pl");
                var onclick = contextCell?.QuerySelector("a")?.GetAttribute("onclick");
                var match = PresentationContextPattern.Match(onclick ?? string.Empty);
                heading = new RFileHeading(
                    HeadingReference(onclick),
                    Clean(contextCell?.TextContent)
                );
                presentationContext = match.Success
                    ? match.Value
                    : $"r-file-heading:{Clean(contextCell?.TextContent)}";
                inSection = false;
                continue;
            }

            var isTotal = tr.ClassList.Contains("reu") || tr.ClassList.Contains("rou");
            var isData = isTotal || tr.ClassList.Contains("re") || tr.ClassList.Contains("ro");
            if (!isData)
            {
                continue;
            }

            var labelCell = tr.QuerySelector("td.pl");
            if (labelCell == null)
            {
                continue;
            }

            var label = Clean(labelCell.TextContent);
            var (taxonomy, concept) = ParseConcept(
                labelCell.QuerySelector("a")?.GetAttribute("onclick")
            );

            var values = tr.QuerySelectorAll("td.num, td.nump, td.text")
                .Select(c => c.ClassList.Contains("text") ? null : ParseNumber(c.TextContent))
                .ToList();

            var isAbstract = !isTotal && values.All(v => v == null);

            int depth;
            if (isAbstract)
            {
                depth = 0;
                // A real subsection header ends with ":" (e.g. "Operating expenses:") and indents
                // the lines beneath it; a structural "[Abstract]" root does not.
                inSection = label.TrimEnd().EndsWith(':');
            }
            else if (isTotal)
            {
                depth = 0;
                inSection = false;
            }
            else
            {
                depth = inSection ? 1 : 0;
            }

            rows.Add(
                new ReportedStatementRow
                {
                    Label = label,
                    Taxonomy = taxonomy,
                    Concept = concept,
                    Depth = depth,
                    IsAbstract = isAbstract,
                    IsTotal = isTotal,
                    PresentationContext = presentationContext,
                    Values = values,
                }
            );
            headings.Add(heading);
        }
        return rows;
    }

    // The statement reports the current period of its shortest-duration column (a 10-Q's discrete
    // quarter, not the year-to-date), or the newest instant for a balance sheet. Used to resolve
    // the statement's fiscal identity.
    internal static void SetPrimaryPeriod(
        RFileStatement result,
        List<ReportedStatementColumn> columns
    )
    {
        var dated = columns
            .Select(c => (Column: c, End: c.PeriodEnd ?? ParseDate(c.Label)))
            .Where(x => x.End != null)
            .ToList();
        if (dated.Count == 0)
        {
            return;
        }

        var maxEnd = dated.Max(x => x.End.Value);
        var primary = dated
            .Where(x => x.End.Value == maxEnd)
            .OrderBy(x =>
                x.Column.ProvenPeriodStart is { } start
                    ? x.End.Value.DayNumber - start.DayNumber
                    : DurationDays(x.Column.Duration)
            )
            .First();

        var end = primary.End.Value;
        var durationDays = DurationDays(primary.Column.Duration);
        result.PrimaryPeriodEnd = end;
        result.PrimaryIsInstant = primary.Column.IsInstant || durationDays == 0;
        result.PrimaryPeriodStart = result.PrimaryIsInstant
            ? end
            : primary.Column.ProvenPeriodStart ?? DurationStart(end, primary.Column.Duration);
        result.Currency ??= primary.Column.Currency;
        // Statement.Scale remains compatibility/display metadata. Current consumers bind to
        // Column.Scale; zero records that the primary column's scale was ambiguous.
        result.Scale = primary.Column.Scale ?? 0L;
    }

    private static string HeadingReference(string onclick) =>
        onclick == null ? null : HeadingReferencePattern.Match(onclick).Groups["reference"].Value;

    private static (string Taxonomy, string Concept) ParseConcept(string onclick)
    {
        if (string.IsNullOrEmpty(onclick))
        {
            return (null, null);
        }
        var match = ConceptPattern.Match(onclick);
        return match.Success ? (match.Groups[1].Value, match.Groups[2].Value) : (null, null);
    }

    private static decimal? ParseNumber(string text)
    {
        var cleaned = Clean(text);
        if (string.IsNullOrEmpty(cleaned))
        {
            return null;
        }

        cleaned = WithoutCurrencyMarker(cleaned);
        var negative = cleaned.StartsWith('(') && cleaned.EndsWith(')');
        cleaned = cleaned
            .Replace("(", string.Empty)
            .Replace(")", string.Empty)
            // A sign inside the parentheses or after a minus ("($862)", "-$5").
            .Replace("$", string.Empty)
            .Replace(",", string.Empty)
            .Replace("%", string.Empty)
            .Trim();
        if (
            !decimal.TryParse(
                cleaned,
                NumberStyles.Number,
                CultureInfo.InvariantCulture,
                out var value
            )
        )
        {
            return null;
        }
        return negative ? -value : value;
    }

    // The first and total rows of a statement print the currency before the figure ("$ (862)",
    // "€ 15,673", "SFr 1,638,612", "R$ 16,046"), so it goes before the parentheses are read: left
    // in place, a loss read as a gain and every non-dollar figure as no figure at all.
    private static string WithoutCurrencyMarker(string cleaned)
    {
        var figure = 0;
        while (figure < cleaned.Length && !IsFigureStart(cleaned[figure]))
            figure++;
        var marker = cleaned[..figure].Trim();
        return
            marker.Length is > 0 and <= MaxCurrencyMarkerLength
            && marker.All(ch =>
                char.IsLetter(ch) || char.GetUnicodeCategory(ch) == UnicodeCategory.CurrencySymbol
            )
            ? cleaned[figure..]
            : cleaned;
    }

    private const int MaxCurrencyMarkerLength = 4;

    private static bool IsFigureStart(char ch) => char.IsAsciiDigit(ch) || ch is '(' or '-' or '.';

    private static DateOnly? ParseDate(string text)
    {
        var (_, date) = ParseDateLabel(text);
        return date;
    }

    private static (string Label, DateOnly? Date) ParseDateLabel(string text)
    {
        var cleaned = Clean(text);
        var match = DatePattern.Match(cleaned ?? string.Empty);
        var candidate = match.Success ? match.Value : cleaned;
        var parseCandidate = Regex.Replace(
            candidate ?? string.Empty,
            @"\bSept(?=\.?\s)",
            "Sep",
            RegexOptions.IgnoreCase
        );
        if (
            DateOnly.TryParseExact(
                parseCandidate,
                DateFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var date
            )
        )
        {
            return (candidate, date);
        }
        return (cleaned, null);
    }

    private static string ParseColumnCurrency(string text)
    {
        var match = ColumnCurrencyCodePattern.Match(text ?? string.Empty);
        return match.Success ? match.Groups[1].Value.ToUpperInvariant() : null;
    }

    private static bool IsDate(string text) => ParseDate(text) != null;

    private static int DurationMonths(string duration)
    {
        if (string.IsNullOrEmpty(duration))
        {
            return 0;
        }
        var match = DurationMonthsPattern.Match(duration);
        if (match.Success && int.TryParse(match.Groups[1].Value, out var months))
        {
            return months;
        }
        return duration.Contains("Year", StringComparison.OrdinalIgnoreCase) ? 12 : 0;
    }

    private static int DurationWeeks(string duration)
    {
        if (string.IsNullOrEmpty(duration))
        {
            return 0;
        }
        var match = DurationWeeksPattern.Match(duration);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var weeks))
        {
            return 0;
        }
        return weeks is 13 or 14 or 26 or 27 or 39 or 40 or 41 or 52 or 53 ? weeks : 0;
    }

    private static int DurationDays(string duration)
    {
        var weeks = DurationWeeks(duration);
        if (weeks > 0)
        {
            return weeks * 7;
        }
        var months = DurationMonths(duration);
        return months * 31;
    }

    internal static DateOnly DurationStart(DateOnly end, string duration)
    {
        var weeks = DurationWeeks(duration);
        return weeks > 0
            ? end.AddDays(1 - weeks * 7)
            : end.AddDays(1).AddMonths(-DurationMonths(duration));
    }

    private static int ParseSpan(string colspan) =>
        int.TryParse(colspan, out var span) && span > 0 ? span : 1;

    // Normalizes SEC's rendered cell text: collapse every whitespace flavor (NBSP from &#160; in
    // particular) to a plain space, drop zero-width marks, and trim. Avoids literal special-char
    // constants so the source stays clean.
    private static string Clean(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                // NBSP (&#160;) and friends collapse to a plain space.
                builder.Append(' ');
                continue;
            }
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.Format)
            {
                // Drop zero-width space, BOM, soft hyphen, etc. so they never pollute a label/value.
                continue;
            }
            builder.Append(ch);
        }
        return builder.ToString().Trim();
    }

    // A segment's sign is the single token naming its unit: "$ in Thousands", "R$ in Millions",
    // "kr in Millions", "$ / shares in Units". A title label before it ("KRW (₩) $ in Thousands")
    // names the statement, not the scaled unit, when its own sign differs from that token.
    private static MoneyScaleSegment Segment(
        long scale,
        IReadOnlyList<string> currencies,
        string before
    )
    {
        var unit = before.Split('/')[0].Trim();
        var tokens = unit.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        var sign =
            tokens.Length > 0 && tokens[^1].Length <= 4 && tokens[^1].IndexOfAny(['(', ')']) < 0
                ? tokens[^1]
                : null;
        if (currencies.Count == 0)
        {
            return new MoneyScaleSegment(scale, currencies, tokens.Length == 1 ? sign : null);
        }
        var labelSigns = CurrencySignPattern
            .Matches(before)
            .Select(match => match.Groups["sign"].Value)
            .ToList();
        return
            sign != null
            && IsCurrencySign(sign)
            && labelSigns.Count > 0
            && !labelSigns.Contains(sign)
            ? new MoneyScaleSegment(scale, [], sign)
            : new MoneyScaleSegment(scale, currencies, null);
    }

    private sealed record MoneyScaleSegment(
        long Scale,
        IReadOnlyList<string> Currencies,
        string Sign
    );

    private sealed record ColumnUnit(string Currency, string Sign);

    private sealed class StatementUnits(IReadOnlyList<ColumnUnit> units)
    {
        public int CurrenciesWithSign(string sign, IReadOnlySet<string> pinned) =>
            units
                .Where(unit =>
                    string.Equals(unit.Sign, sign, StringComparison.Ordinal)
                    && !pinned.Contains(unit.Currency)
                )
                .Select(unit => unit.Currency)
                .Distinct(StringComparer.Ordinal)
                .Count();

        // Currencies an ISO-coded segment already scales cannot be the unit a shared sign names.
        public IReadOnlySet<string> PinnedByCode(IReadOnlyList<MoneyScaleSegment> segments) =>
            segments
                .SelectMany(segment => segment.Currencies)
                .Where(currency =>
                    units.Any(unit =>
                        string.Equals(unit.Currency, currency, StringComparison.Ordinal)
                    )
                )
                .ToHashSet(StringComparer.Ordinal);

        // A sign token binds when it is a currency symbol or the sign of a column of this table.
        public bool BindsSign(MoneyScaleSegment segment) =>
            segment.Sign != null
            && (
                IsCurrencySign(segment.Sign)
                || units.Any(unit =>
                    string.Equals(unit.Sign, segment.Sign, StringComparison.Ordinal)
                )
            );

        public bool CanScaleAnotherUnit(MoneyScaleSegment segment) =>
            segment.Currencies.Count > 0
                ? segment.Currencies.Any(currency =>
                    units.Any(unit =>
                        string.Equals(unit.Currency, currency, StringComparison.Ordinal)
                    )
                )
                : BindsSign(segment);
    }
}
