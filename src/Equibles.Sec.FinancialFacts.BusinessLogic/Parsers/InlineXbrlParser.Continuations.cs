using System.Text;
using AngleSharp.Dom;
using Equibles.Sec.FinancialFacts.Data.Registrations;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

// The text of a fact that inline XBRL allows to be split across the page.
public partial class InlineXbrlParser
{
    private const string ContinuationLocalName = "ix:continuation";
    private const string ExcludeLocalName = "ix:exclude";

    // A fact may run on through this many continuation fragments before it is given up on.
    private const int MaxContinuationHops = 64;

    /// <summary>
    /// Follows a fact's <c>continuedAt</c> references. A chain that cannot be followed to its end leaves only
    /// part of the value, so it yields nothing rather than the fragments found so far.
    /// </summary>
    private sealed class ContinuationReader(IDocument document)
    {
        private ILookup<string, IElement> _fragmentsById;

        private ILookup<string, IElement> FragmentsById =>
            _fragmentsById ??= FindByLocalName(document, ContinuationLocalName)
                .Where(fragment => !string.IsNullOrWhiteSpace(fragment.GetAttribute("id")))
                .ToLookup(fragment => fragment.GetAttribute("id").Trim(), StringComparer.Ordinal);

        /// <summary>
        /// The elements holding the fact's text, in order, or null when a reference names no fragment or
        /// several, or leads back into the chain.
        /// </summary>
        public List<IElement> ReadFragments(IElement element)
        {
            var fragments = new List<IElement> { element };
            while (ContinuedAt(fragments[^1]) is { } next)
            {
                var targets = FragmentsById[next].Take(2).ToList();
                if (
                    fragments.Count > MaxContinuationHops
                    || targets.Count != 1
                    || fragments.Any(fragment =>
                        fragment.Contains(targets[0]) || targets[0].Contains(fragment)
                    )
                )
                    return null;
                fragments.Add(targets[0]);
            }
            return fragments;
        }

        /// <summary>
        /// A short text fact as the filer's XBRL states it: the fragments joined with nothing between them,
        /// without <c>ix:exclude</c> content. <paramref name="isBroken"/> tells an incomplete chain from an
        /// empty value; both return null.
        /// </summary>
        public string ReadValue(IElement element, out bool isBroken)
        {
            var fragments = ReadFragments(element);
            isBroken = fragments == null;
            return isBroken
                ? null
                : CollapseWhitespace(string.Concat(fragments.Select(TextWithoutExcluded)));
        }

        public string ReadValue(IElement element) => ReadValue(element, out _);

        // Only an absent attribute ends the chain: a blank one is a reference to nothing.
        private static string ContinuedAt(IElement element) =>
            (element.GetAttribute("continuedAt") ?? element.GetAttribute("continuedat"))?.Trim();
    }

    private static string TextWithoutExcluded(IElement element)
    {
        var text = new StringBuilder();
        AppendText(element, text);
        return text.ToString();

        static void AppendText(INode node, StringBuilder text)
        {
            foreach (var child in node.ChildNodes)
            {
                if (child is IText part)
                    text.Append(part.Data);
                else if (child is IElement nested && !IsNamed(nested, ExcludeLocalName))
                    AppendText(nested, text);
            }
        }
    }

    private static string JoinTitleFragments(List<IElement> fragments)
    {
        if (fragments.Count == 1)
            return CollapseWhitespace(TextWithoutExcluded(fragments[0]));

        var builder = new StringBuilder();
        IElement previousBlock = null;
        for (var i = 0; i < fragments.Count; i++)
        {
            var currentBlock = FindNearestEnclosingBlock(fragments[i]);
            if (i > 0 && !ReferenceEquals(currentBlock, previousBlock))
                builder.Append(' ');
            builder.Append(TextWithoutExcluded(fragments[i]));
            previousBlock = currentBlock;
        }
        return CollapseWhitespace(builder.ToString());
    }

    // Some covers tag only the first word of a title and leave the rest as plain text in the same cell:
    // "<ix:nonNumeric>Common</ix:nonNumeric> Stock, par value $0.0001 per share". Every other title is
    // classified by the words it holds; "Common" alone is a share only because nothing else is there, so
    // it takes the untagged words around it. Text of another tagged fact, or marks without a letter, add
    // nothing.
    private static string WithUntaggedWords(IElement titleElement, string title)
    {
        if (!BareCommonTitle.Is(title) || IsInsideHidden(titleElement))
            return title;
        var cell = FindEnclosingTableCell(titleElement);
        var container =
            cell != null && !HasOtherFactElement(cell, titleElement)
                ? cell
                : FindNearestEnclosingBlock(titleElement);
        if (container == null)
            return title;

        var before = new StringBuilder();
        var after = new StringBuilder();
        var isPastTitle = false;
        Walk(container);
        return before.ToString().Any(char.IsLetter) || after.ToString().Any(char.IsLetter)
            ? CollapseWhitespace($"{before}{title}{after}")
            : title;

        // False once another fact after the title ends the title's stretch of the cell.
        bool Walk(INode node)
        {
            foreach (var child in node.ChildNodes)
            {
                if (child is IText part)
                    (isPastTitle ? after : before).Append(part.Data);
                else if (child is not IElement element)
                    continue;
                else if (ReferenceEquals(element, titleElement))
                    isPastTitle = true;
                else if (
                    IsNamed(element, ExcludeLocalName)
                    || IsNamed(element, ContinuationLocalName)
                    || IsNamed(element, "sup")
                )
                    continue;
                else if (
                    !element.Contains(titleElement)
                    && (
                        IsNamed(element, NonNumericLocalName)
                        || IsNamed(element, NonFractionLocalName)
                    )
                )
                {
                    if (isPastTitle)
                        return false;
                    before.Clear();
                }
                else if (!Walk(element))
                    return false;
            }
            return true;
        }
    }

    private static bool HasOtherFactElement(IElement container, IElement titleElement) =>
        container
            .QuerySelectorAll("*")
            .Any(element =>
                !ReferenceEquals(element, titleElement)
                && !element.Contains(titleElement)
                && (IsNamed(element, NonNumericLocalName) || IsNamed(element, NonFractionLocalName))
            );

    private static bool IsNamed(IElement element, string localName) =>
        string.Equals(element.LocalName, localName, StringComparison.OrdinalIgnoreCase);
}
