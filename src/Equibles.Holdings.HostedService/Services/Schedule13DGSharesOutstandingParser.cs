using System.Globalization;
using System.Text.RegularExpressions;
using Equibles.Holdings.HostedService.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Extracts an explicit, issuer-supplied post-closing basic common share count from a Schedule
/// 13D Item 5(a) or Schedule 13G Item 4 text block and verifies it against every reporting person's
/// cover-page aggregate amount and percent of class. Never infers a share count by dividing an
/// ownership amount by a percentage; rejects ambiguous, warrant-inclusive, approximated, stale,
/// periodic-report, ADR, non-equity, and multi-class statements.
/// </summary>
internal static class Schedule13DGSharesOutstandingParser
{
    private const long MinPlausibleShareCount = 10_000;
    private const int MaxEventLagDays = 60;

    private static readonly Regex WhitespacePattern = new(@"\s+", RegexOptions.Compiled);

    private static readonly Regex BasisIntroducerPattern = new(
        @"\b(?:based\s+(?:up)?on|calculated\s+(?:based\s+)?(?:up)?on|computed\s+(?:based\s+)?(?:up)?on|derived\s+from|divided\s+by)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    // Matches explicit "<N> [issued and] outstanding <common/Shares>" or "<N> <common/Shares> ... outstanding".
    private static readonly Regex OutstandingSharesBeforeNounPattern = new(
        @"(?<![\$\d.,])(?<count>[1-9]\d{0,2}(?:,\d{3})+|[1-9]\d{4,})(?!\s*%|\.\d)\s+(?:issued\s+and\s+)?outstanding\s+(?:shares?\s+of\s+(?:the\s+(?:Issuer's|Company's)\s+)?(?:common\s+stock|common\s+shares?|ordinary\s+shares?|capital\s+stock)|common\s+shares?|common\s+stock|shares?)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex OutstandingSharesAfterNounPattern = new(
        @"(?<![\$\d.,])(?<count>[1-9]\d{0,2}(?:,\d{3})+|[1-9]\d{4,})(?!\s*%|\.\d)\s+(?:shares?\s+of\s+(?:the\s+(?:Issuer's|Company's)\s+)?(?:common\s+stock|common\s+shares?|ordinary\s+shares?|capital\s+stock)|common\s+shares?|common\s+stock|shares?)\b[^.;]{0,80}\boutstanding\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex AnyShareCountPattern = new(
        @"(?<![\$\d.,])(?<count>[1-9]\d{0,2}(?:,\d{3})+|[1-9]\d{4,})(?!\s*%|\.\d)\s+(?:(?:issued\s+and\s+)?outstanding\s+)?(?:shares?\b|common\s+stock\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    // Qualifiers indicating the printed denominator includes derivatives/preferred/diluted shares.
    private static readonly Regex DilutedOrWarrantInclusivePattern = new(
        @"\b(?:fully\s+diluted|as[- ]converted|pro\s+forma|combined\s+with|after\s+giving\s+effect\s+to\s+(?:the\s+)?(?:exercise|conversion)|assuming\s+(?:the\s+)?(?:full\s+)?(?:exercise|conversion)\s+of\s+all)\b"
            + @"|\binclud(?:ing|es|ed)\s+(?:the\s+|an?\s+aggregate\s+of\s+|up\s+to\s+)?(?:[0-9,]+\s+)?(?:shares?\s+(?:of\s+[a-z\s]{1,40}\s+)?(?:issuable|underlying|subject\s+to)|warrants?|options?|convertible|preferred|rsus?|units?|debentures?|notes?)\b"
            + @"|\bplus\s+(?:the\s+|all\s+|any\s+|up\s+to\s+)?(?:[0-9,]+\s+)?(?:shares?|warrants?|options?|convertible|preferred|rsus?|units?)\b"
            + @"|\b(?:common\s+stock|common\s+shares?|shares?)\s+and\s+(?:pre-funded\s+)?(?:warrants?|options?|convertible|preferred)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex ApproximatedOrAdjustedPattern = new(
        @"\b(?:approximat(?:e|ed|ely)|approx\.?|estimat(?:e|ed|es|ing)|as\s+adjusted|pro\s+forma|roughly)\b|\b(?:about|around)\s+[1-9]\d",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex PeriodicReportCitationPattern = new(
        @"\b(?:Form\s+)?(?:10-Q|10-K|20-F|40-F|Quarterly\s+Report|Annual\s+Report)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex IssuerAttributionPattern = new(
        @"\b(?:as\s+)?(?:provided|reported|confirmed|advised|furnished|informed|disclosed|stated|communicated)\s+(?:to\s+(?:the\s+)?(?:Reporting\s+Persons?|us)\s+)?by\s+the\s+(?:Issuer|Company)\b"
            + @"|\b(?:per|from|according\s+to)\s+the\s+(?:Issuer|Company)\b"
            + @"|\bin\s+the\s+(?:Issuer's|Company's)\s+(?:Current\s+Report\s+on\s+)?Form\s+8-K\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex PostClosingAnchorPattern = new(
        @"\b(?:(?:immediately\s+)?(?:following|after)|upon)\s+(?:the\s+)?(?:(?:consummation|completion|closing|effectiveness)\s+of\s+(?:the\s+)?)?(?:Closing|Merger|Effective\s+Time|Business\s+Combination|Transaction|Acquisition|Offering|Reorganization)\b"
            + @"|\bas\s+of\s+(?:the\s+)?(?:Closing|Effective\s+Time)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex DisallowedClassLanguagePattern = new(
        @"\b(?:class\s+[a-z0-9]+|series\s+[a-z0-9]+|subordinate\s+voting|multiple\s+voting|super\s+voting|combined\s+voting|total\s+voting\s+power|american\s+depositary|depositary\s+shares?|adrs?|adss?|preferred\s+(?:stock|shares?))\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex ExplicitAsOfDatePattern = new(
        @"\b(?:as\s+of|on)\s+(?<date>(?:January|February|March|April|May|June|July|August|September|October|November|December|Jan\.?|Feb\.?|Mar\.?|Apr\.?|Aug\.?|Sep\.?|Sept\.?|Oct\.?|Nov\.?|Dec\.?)\s+\d{1,2},\s+\d{4}|\d{1,2}/\d{1,2}/\d{4}|\d{4}-\d{2}-\d{2})\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly string[] ExplicitDateFormats =
    [
        "MMMM d, yyyy",
        "MMMM dd, yyyy",
        "MMM d, yyyy",
        "MMM dd, yyyy",
        "MMM. d, yyyy",
        "MMM. dd, yyyy",
        "MM/dd/yyyy",
        "M/d/yyyy",
        "yyyy-MM-dd",
    ];

    private static readonly HashSet<string> NonTerminatingAbbreviations = new(
        StringComparer.OrdinalIgnoreCase
    )
    {
        "inc",
        "corp",
        "co",
        "ltd",
        "no",
        "nos",
        "sec",
        "art",
        "approx",
        "jan",
        "feb",
        "mar",
        "apr",
        "aug",
        "sep",
        "sept",
        "oct",
        "nov",
        "dec",
    };

    public static bool TryExtract(
        string itemText,
        string securitiesClassTitle,
        DateOnly dateOfEvent,
        DateOnly filingDate,
        IReadOnlyList<Parsed13DGReportingPerson> reportingPersons,
        out long sharesOutstanding,
        out DateOnly asOfDate
    )
    {
        sharesOutstanding = 0;
        asOfDate = default;

        if (!BeneficialOwnershipClassTitle.IsEligibleSingleClassCommon(securitiesClassTitle))
            return false;
        if (string.IsNullOrWhiteSpace(itemText) || filingDate == DateOnly.MinValue)
            return false;
        if (reportingPersons == null || reportingPersons.Count == 0)
            return false;

        var normalized = WhitespacePattern.Replace(itemText, " ").Trim();
        var allOutstandingMatches = FindOutstandingShareCounts(normalized);
        var distinctCounts = allOutstandingMatches.Select(match => match.Count).Distinct().ToList();
        if (distinctCounts.Count != 1)
            return false;

        var candidate = distinctCounts[0];
        if (candidate < MinPlausibleShareCount)
            return false;

        var sentences = SplitSentences(normalized);
        var basisSentences = sentences
            .Where(sentence =>
            {
                var basis = BasisIntroducerPattern.Match(sentence);
                if (!basis.Success)
                    return false;
                var afterBasis = sentence[basis.Index..];
                var countsAfterBasis = FindOutstandingShareCounts(afterBasis);
                return countsAfterBasis.Count > 0
                    && countsAfterBasis.All(match => match.Count == candidate);
            })
            .ToList();

        if (basisSentences.Count != 1)
            return false;

        var sentence = basisSentences[0];
        var basisIndex = BasisIntroducerPattern.Match(sentence).Index;
        var basisClause = sentence[basisIndex..];

        // A basis clause naming multiple share integers (e.g. basic + warrant shares) is ambiguous.
        var shareCountsInClause = AnyShareCountPattern
            .Matches(basisClause)
            .Select(match =>
                TryParseWholeShares(match.Groups["count"].Value, out var value) ? value : 0
            )
            .Where(value => value > 0)
            .Distinct()
            .ToList();
        if (shareCountsInClause.Count != 1 || shareCountsInClause[0] != candidate)
            return false;

        if (DilutedOrWarrantInclusivePattern.IsMatch(basisClause))
            return false;
        if (ApproximatedOrAdjustedPattern.IsMatch(sentence))
            return false;
        if (PeriodicReportCitationPattern.IsMatch(sentence))
            return false;
        if (DisallowedClassLanguagePattern.IsMatch(sentence))
            return false;
        if (!IssuerAttributionPattern.IsMatch(sentence))
            return false;

        if (
            !TryResolveAsOfDate(
                sentence,
                basisClause,
                dateOfEvent,
                filingDate,
                out var resolvedAsOf
            )
        )
            return false;

        if (!MatchesEveryReportingPersonPercent(candidate, reportingPersons))
            return false;

        sharesOutstanding = candidate;
        asOfDate = resolvedAsOf;
        return true;
    }

    private static List<(long Count, int Index)> FindOutstandingShareCounts(string text)
    {
        var matches = new List<(long Count, int Index)>();
        foreach (Match match in OutstandingSharesBeforeNounPattern.Matches(text))
        {
            if (TryParseWholeShares(match.Groups["count"].Value, out var count))
                matches.Add((count, match.Index));
        }
        foreach (Match match in OutstandingSharesAfterNounPattern.Matches(text))
        {
            if (
                TryParseWholeShares(match.Groups["count"].Value, out var count)
                && matches.All(existing => existing.Index != match.Index)
            )
                matches.Add((count, match.Index));
        }
        return matches;
    }

    private static bool TryResolveAsOfDate(
        string sentence,
        string basisClause,
        DateOnly dateOfEvent,
        DateOnly filingDate,
        out DateOnly asOfDate
    )
    {
        asOfDate = default;
        // A date alone cannot distinguish the share bases immediately before and after a closing.
        if (!PostClosingAnchorPattern.IsMatch(basisClause))
            return false;
        if (dateOfEvent != DateOnly.MinValue && dateOfEvent > filingDate)
            return false;

        var explicitDates = new HashSet<DateOnly>();
        foreach (Match match in ExplicitAsOfDatePattern.Matches(sentence))
        {
            var rawDate = match.Groups["date"].Value.Trim();
            // "Sept." is not a standard .NET MMM abbreviation; normalize to "Sep.".
            rawDate = Regex.Replace(rawDate, @"\bSept\.?\b", "Sep", RegexOptions.IgnoreCase);
            if (
                DateOnly.TryParseExact(
                    rawDate,
                    ExplicitDateFormats,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var parsed
                )
            )
                explicitDates.Add(parsed);
        }

        if (explicitDates.Count > 1)
            return false;

        if (explicitDates.Count == 1)
        {
            var explicitDate = explicitDates.Single();
            if (explicitDate > filingDate)
                return false;
            // Enforce strict chronology: an explicit share-count date before the event date is pre-event.
            if (dateOfEvent != DateOnly.MinValue && explicitDate < dateOfEvent)
                return false;
            asOfDate = explicitDate;
            return true;
        }

        if (
            dateOfEvent == DateOnly.MinValue
            || dateOfEvent > filingDate
            || dateOfEvent < filingDate.AddDays(-MaxEventLagDays)
        )
            return false;

        asOfDate = dateOfEvent;
        return true;
    }

    private static bool MatchesEveryReportingPersonPercent(
        long candidateShares,
        IReadOnlyList<Parsed13DGReportingPerson> reportingPersons
    )
    {
        var verifiedPositivePerson = false;
        foreach (var person in reportingPersons)
        {
            if (person.AggregateAmountOwned < 0 || person.AggregateAmountOwned > candidateShares)
                return false;

            if (person.PercentOfClass == null)
            {
                if (person.AggregateAmountOwned > 0)
                    return false;
                continue;
            }

            var stated = person.PercentOfClass.Value;
            if (stated < 0m || stated > 100m)
                return false;

            var computed = (decimal)person.AggregateAmountOwned / candidateShares * 100m;
            var decimals = CountDecimalPlaces(person.RawPercentOfClass, stated);
            var halfStep = 0.5m / Pow10(decimals);
            if (Math.Abs(computed - stated) > halfStep + 0.0001m)
                return false;

            if (person.AggregateAmountOwned > 0 && stated > 0m)
                verifiedPositivePerson = true;
        }

        return verifiedPositivePerson;
    }

    private static int CountDecimalPlaces(string rawPercent, decimal parsedPercent)
    {
        var text = string.IsNullOrWhiteSpace(rawPercent)
            ? parsedPercent.ToString(CultureInfo.InvariantCulture)
            : rawPercent.Trim().TrimEnd('%').Trim();
        var dot = text.IndexOf('.');
        if (dot < 0 || dot == text.Length - 1)
            return 0;
        var digits = 0;
        for (var i = dot + 1; i < text.Length && char.IsAsciiDigit(text[i]); i++)
            digits++;
        return Math.Min(digits, 4);
    }

    private static decimal Pow10(int exponent) =>
        exponent switch
        {
            0 => 1m,
            1 => 10m,
            2 => 100m,
            3 => 1_000m,
            _ => 10_000m,
        };

    private static bool TryParseWholeShares(string raw, out long count) =>
        long.TryParse(
            raw?.Replace(",", string.Empty),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out count
        )
        && count > 0;

    private static List<string> SplitSentences(string text)
    {
        var sentences = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '.')
                continue;
            if (i + 1 < text.Length && !char.IsWhiteSpace(text[i + 1]))
                continue;
            if (IsAbbreviationEndingAt(text, i))
                continue;

            var segment = text[start..(i + 1)].Trim();
            if (segment.Length > 0)
                sentences.Add(segment);
            start = i + 1;
        }
        if (start < text.Length)
        {
            var tail = text[start..].Trim();
            if (tail.Length > 0)
                sentences.Add(tail);
        }
        return sentences;
    }

    private static bool IsAbbreviationEndingAt(string text, int periodIndex)
    {
        var end = periodIndex - 1;
        while (end >= 0 && !char.IsLetter(text[end]))
        {
            if (char.IsDigit(text[end]))
                return true;
            return false;
        }
        var start = end;
        while (start > 0 && char.IsLetter(text[start - 1]))
            start--;
        if (start > end)
            return false;
        var word = text[start..(end + 1)];
        // Single-letter initials (U.S., L.P., f/k/a) or known abbreviations never end a sentence.
        return word.Length == 1 || NonTerminatingAbbreviations.Contains(word);
    }
}
