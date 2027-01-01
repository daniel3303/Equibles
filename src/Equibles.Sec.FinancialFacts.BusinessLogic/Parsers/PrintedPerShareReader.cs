using AngleSharp.Dom;
using Equibles.Core.Extensions;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

/// <summary>Compares a visible occurrence with the value the ordinary decoder actually read.</summary>
internal sealed class PrintedPerShareReader
{
    private const int MaxExamples = 8;
    private const int MaxText = 96;

    // A standard dividend concept runs to 116 characters. Preserve the full catalog key.
    private const int MaxTag = 256;
    private readonly PrintedPerShareReading _reading = new();
    private readonly List<(int Priority, PrintedPerShareExample Example)> _examples = [];

    public void Add(IElement element, ParsedXbrlFact fact)
    {
        var printed = element.TextContent.Trim();
        var before = Adjacent(element.PreviousSibling);
        var after = Adjacent(element.NextSibling);
        var (main, minor, mismatch) = PrintedPerShareUnitReader.Find(
            element,
            fact.Tag,
            fact.Unit,
            visibleOnly: true
        );
        var unit = (main, minor) switch
        {
            (null, null) => UnitEvidence.None,
            (null, _) => UnitEvidence.Minor,
            (_, null) => UnitEvidence.Main,
            _ => UnitEvidence.Conflicting,
        };
        var format = Format(fact, before, after);
        var sign = Sign(element, fact.Value, printed, before, after, format);
        var scale = Scale(fact, unit, format, mismatch);
        if (element.HasAttribute("scale") && fact.FiledScale == null)
            scale = ScaleEvidence.Inconclusive;

        // A late new kind of discrepancy must survive a long run of the same one.
        var signPriority = Count(
            _reading.Signs,
            sign,
            sign is SignEvidence.Disagrees or SignEvidence.Ambiguous
        );
        var unitPriority = Count(_reading.Units, unit, unit == UnitEvidence.Conflicting);
        var formatPriority = Count(
            _reading.Formats,
            format,
            format is not (FormatEvidence.AsDeclared or FormatEvidence.Unknown)
        );
        var scalePriority = Count(
            _reading.Scales,
            scale,
            scale is ScaleEvidence.Candidate or ScaleEvidence.Disagrees
        );
        var priority = Math.Max(
            Math.Max(signPriority, unitPriority),
            Math.Max(formatPriority, scalePriority)
        );
        var occurrence = ++_reading.Figures;
        if (_examples.Count == MaxExamples)
        {
            var lowest = _examples.Min(item => item.Priority);
            if (priority <= lowest)
                return;
            _examples.RemoveAt(_examples.FindLastIndex(item => item.Priority == lowest));
        }
        var example = new PrintedPerShareExample(
            occurrence,
            fact.PeriodStart,
            fact.PeriodEnd,
            fact.Tag.TruncateToFit(MaxTag),
            fact.Unit,
            printed.TruncateToFit(MaxText),
            before.TruncateToFit(MaxText),
            after.TruncateToFit(MaxText),
            main.TruncateToFit(MaxText),
            minor.TruncateToFit(MaxText),
            element.GetAttribute("sign").TruncateToFit(MaxText),
            fact.FiledScale,
            fact.Decimals,
            element.GetAttribute("format").TruncateToFit(MaxText),
            fact.Value,
            sign,
            unit,
            format,
            scale
        );
        _examples.Add((priority, example));
    }

    public PrintedPerShareReading Finish()
    {
        _reading.Examples = _examples.Select(item => item.Example).ToList();
        return _reading;
    }

    private static int Count<T>(Dictionary<T, int> counts, T key, bool unusual)
    {
        var count = counts.GetValueOrDefault(key);
        counts[key] = count + 1;
        return !unusual ? 0
            : count == 0 ? 2
            : 1;
    }

    // Never cross a cell or borrow the dash of a nil figure. A separate span can flag ambiguity only.
    private static string Adjacent(INode node) =>
        node switch
        {
            IText text => text.Data.Trim(),
            IElement element
                when element.LocalName == "span"
                    && !PrintedPerShareUnitReader.Hidden(element)
                    && element.ChildNodes.Length == 1
                    && element.FirstChild is IText text => text.Data.Trim(),
            _ => "",
        };

    private static SignEvidence Sign(
        IElement element,
        decimal value,
        string printed,
        string before,
        string after,
        FormatEvidence format
    )
    {
        if (format == FormatEvidence.SplitDigits)
            return SignEvidence.Ambiguous;
        var negative = printed.StartsWith('-') || printed.StartsWith('(') && printed.EndsWith(')');
        var positive = printed.StartsWith('+');
        var paired =
            before == "("
            && after == ")"
            && element.PreviousSibling is IText
            && element.NextSibling is IText;
        var attached =
            before is "-" or "−" or "+"
            && element.PreviousSibling is IText text
            && text.Data.EndsWith(before, StringComparison.Ordinal);
        // Inline styling can separate the two ends of a range, or wrap last year's comparative in brackets.
        if ((paired || attached) && !StartsAmount(element.PreviousSibling))
            return SignEvidence.Ambiguous;
        if (
            !paired
            && !attached
            && (
                before.EndsWith('(')
                || before.EndsWith('-')
                || before.EndsWith('−')
                || before.EndsWith('–')
                || before.EndsWith('—')
                || before.EndsWith('+')
                || after.StartsWith(')')
                || after.StartsWith('-')
                || after.StartsWith('–')
            )
        )
            return SignEvidence.Ambiguous;
        negative |= paired || attached && before != "+";
        positive |= attached && before == "+";
        if (!negative && !positive)
            return SignEvidence.Unmarked;
        if (negative && positive || value == 0)
            return SignEvidence.Ambiguous;
        return negative == (value < 0) ? SignEvidence.Agrees : SignEvidence.Disagrees;
    }

    private static bool StartsAmount(INode mark)
    {
        // A deep or uncertain layout is insufficient evidence for a sign.
        for (var visited = 0; visited < 64; visited++)
        {
            if (mark.PreviousSibling is { } previous)
            {
                if (previous is not IText text || !string.IsNullOrWhiteSpace(text.Data))
                    return false;
                mark = previous;
                continue;
            }
            if (mark.ParentElement is not { } parent)
                return false;
            if (parent.LocalName is "td" or "th" or "p" or "div" or "li" or "body")
                return true;
            mark = parent;
        }
        return false;
    }

    private static FormatEvidence Format(ParsedXbrlFact fact, string before, string after)
    {
        static bool IsNumberPart(char c) => char.IsAsciiDigit(c) || c is ',' or '.';

        if (
            before.Length > 0 && IsNumberPart(before[^1])
            || after.Length > 0 && IsNumberPart(after[0])
        )
            return FormatEvidence.SplitDigits;
        if (
            !fact.FiledFormatIsRegistered
            || fact.FiledFormat?.ToLowerInvariant()
                is not (
                    "numdotdecimal"
                    or "numcommadecimal"
                    or "num-dot-decimal"
                    or "num-comma-decimal"
                    or "num-dot-decimal-apos"
                    or "num-comma-decimal-apos"
                )
        )
            return FormatEvidence.Unknown;
        if (fact.EarlierReadValue != null)
            return FormatEvidence.Reinterpreted;
        return fact.LoneGroup switch
        {
            LoneGroupSeparator.AfterZero => FormatEvidence.GroupAfterZero,
            LoneGroupSeparator.AfterDigits => FormatEvidence.AmbiguousGroup,
            _ => FormatEvidence.AsDeclared,
        };
    }

    private static ScaleEvidence Scale(
        ParsedXbrlFact fact,
        UnitEvidence unit,
        FormatEvidence format,
        bool mismatch
    )
    {
        if (
            fact.Value == 0
            || mismatch
            || unit == UnitEvidence.Conflicting
            || format != FormatEvidence.AsDeclared
        )
            return ScaleEvidence.Inconclusive;
        if (fact.FiledScale == 3 && PerShareScale.IsPrintedInTheScale(fact))
            return ScaleEvidence.PrecisionConsistent;
        if (unit == UnitEvidence.None)
            return fact.FiledScale > 0 ? ScaleEvidence.Candidate : ScaleEvidence.Inconclusive;
        var printedScale = unit == UnitEvidence.Minor ? -2 : 0;
        return (fact.FiledScale ?? 0) == printedScale
            ? ScaleEvidence.Agrees
            : ScaleEvidence.Disagrees;
    }
}
