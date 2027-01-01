using System.Globalization;
using System.Xml.Linq;
using Equibles.Core.AutoWiring;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Extensions;
using Equibles.Holdings.HostedService.Models;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Parses the raw XML of a single 13F-HR filing. SEC ships several namespace
/// variants of these schemas over time, so every lookup is by element
/// <see cref="XName.LocalName"/> and ignores namespaces entirely — the only
/// approach that survives historical and current filings alike.
/// </summary>
[Service]
public class Filing13FXmlParser
{
    /// <summary>
    /// Parses the cover page (<c>primary_doc.xml</c>) into filing metadata.
    /// <paramref name="accessionNumber"/> and <paramref name="cik"/> come from
    /// the daily index and are used as fallbacks when the XML omits them.
    /// </summary>
    public Parsed13FFiling ParseCoverPage(
        string primaryDocXml,
        string accessionNumber,
        string cik,
        DateOnly filingDate
    )
    {
        var root = XDocument.Parse(primaryDocXml).Root;
        if (root == null)
            throw new FormatException("primary_doc.xml has no root element");

        // Scope every lookup to its structural parent. Several local names
        // (cik, form13FFileNumber, name) legitimately recur elsewhere in the
        // document — under headerData vs an otherManager block — so an
        // unscoped first-match would silently grab the wrong element.
        var headerData = Descendant(root, "headerData");
        var coverPage = Descendant(root, "coverPage");
        var filingManager = Descendant(coverPage, "filingManager");
        var address = Descendant(filingManager, "address");

        var xmlCik = Value(Descendant(headerData, "cik"));
        var submissionType = Value(Descendant(headerData, "submissionType"));

        // The header's periodOfReport is what SEC publishes as PERIODOFREPORT in its 13F data
        // sets, so the bulk path already keys quarters by it. The cover page's
        // reportCalendarOrQuarter is filer-typed and occasionally carries the signature date or
        // the previous quarter, which stored the filing under a phantom or wrong quarter.
        var periodOfReport = ParseSecDate(Value(Descendant(headerData, "periodOfReport")));
        if (periodOfReport == DateOnly.MinValue)
            periodOfReport = ParseSecDate(Value(Descendant(coverPage, "reportCalendarOrQuarter")));

        var filing = new Parsed13FFiling
        {
            AccessionNumber = accessionNumber,
            Cik = string.IsNullOrEmpty(xmlCik) ? cik?.TrimStart('0') : xmlCik.TrimStart('0'),
            FormType =
                submissionType.ToHoldingsFilingType() == FilingType.Form13F ? submissionType : null,
            FilingDate = filingDate,
            PeriodOfReport = periodOfReport,
            IsAmendment = IsAmendmentValue(Value(Descendant(coverPage, "isAmendment"))),
            AmendmentType = Value(Descendant(coverPage, "amendmentType")),
            FilingManagerName = Value(Child(filingManager, "name")),
            City = Value(Child(address, "city")),
            StateOrCountry = Value(Child(address, "stateOrCountry")),
            // The filer's own identifiers are direct children of coverPage; a descendant scan
            // would read a parent's numbers from the cover's otherManagersInfo list instead.
            Form13FFileNumber = HoldingsParsingHelper.NormalizeIdentifier(
                Value(Child(coverPage, "form13FFileNumber"))
            ),
            CrdNumber = HoldingsParsingHelper.NormalizeIdentifier(
                Value(Child(coverPage, "crdNumber"))
            ),
            SecFileNumber = HoldingsParsingHelper.NormalizeIdentifier(
                Value(Child(coverPage, "secFileNumber"))
            ),
            ReportType = Value(Child(coverPage, "reportType")),
        };

        // The summary page carries the filer's own declared totals. Scoped to summaryPage —
        // both local names are unique there today, but scoping is what keeps that true if the
        // schema ever grows a similarly-named element elsewhere. A 13F-NT has no summary page,
        // so both stay null.
        var summaryPage = Descendant(root, "summaryPage");
        if (summaryPage != null)
        {
            var confidential = Value(Child(summaryPage, "isConfidentialOmitted"));
            filing.ConfidentialOmitted =
                confidential != null
                && !confidential.Equals("false", StringComparison.OrdinalIgnoreCase)
                && confidential != "0";
            if (
                int.TryParse(
                    Value(Child(summaryPage, "otherIncludedManagersCount")),
                    out var otherCount
                )
            )
                filing.OtherIncludedManagersCount = otherCount;
            if (int.TryParse(Value(Descendant(summaryPage, "tableEntryTotal")), out var entryTotal))
                filing.TableEntryTotal = entryTotal;
            if (
                long.TryParse(Value(Descendant(summaryPage, "tableValueTotal")), out var valueTotal)
            )
                filing.TableValueTotal = valueTotal;
        }

        // otherManager2 entries live under formData/summaryPage/otherManagers2Info,
        // NOT under coverPage (which only carries the sequence-less otherManagersInfo
        // list). Scan from the root: the local name is unique to the summary page, so
        // a root-wide scan can never grab a wrong element, while a coverPage-scoped
        // scan finds nothing on every real filing and silently drops all co-manager
        // names from the realtime path.
        foreach (var otherManager2 in Descendants(root, "otherManager2"))
        {
            var seqText = Value(Child(otherManager2, "sequenceNumber"));
            if (!int.TryParse(seqText, out var seq))
                continue;

            var inner = Child(otherManager2, "otherManager");
            var identity = ReadOtherManager(inner);
            if (identity != null)
                filing.OtherManagers[seq] = identity;
        }

        // The cover page's own list means the opposite of the summary page's: these are the
        // managers who report FOR this filer, not the ones it reports for. Combination reports
        // carry both. Scoped to coverPage because otherManager is also the local name of the
        // element nested inside each summary-page otherManager2 — an unscoped scan would fold the
        // two lists into one and invert half the relationships.
        var otherManagersInfo = Descendant(coverPage, "otherManagersInfo");
        if (otherManagersInfo != null)
        {
            foreach (var otherManager in Children(otherManagersInfo, "otherManager"))
            {
                var identity = ReadOtherManager(otherManager);
                if (identity != null)
                    filing.CoverPageOtherManagers.Add(identity);
            }
        }

        return filing;
    }

    /// <summary>
    /// Reads one <c>otherManager</c> block. Only the name is mandatory in the SEC schema, so every
    /// identifier is optional and a block carrying nothing but a name is still a valid entry —
    /// displayable, if not linkable. Returns null when even the name is missing.
    /// </summary>
    private static OtherManagerIdentity ReadOtherManager(XElement otherManager)
    {
        var name = Value(Child(otherManager, "name"));
        if (string.IsNullOrEmpty(name))
            return null;

        // A present-but-empty element is an absent identifier, not a blank value — storing "" would
        // make every identifier-less manager compare equal to every other one.
        return new OtherManagerIdentity(
            name,
            HoldingsParsingHelper.NormalizeCik(Value(Child(otherManager, "cik"))),
            HoldingsParsingHelper.NormalizeIdentifier(
                Value(Child(otherManager, "form13FFileNumber"))
            ),
            HoldingsParsingHelper.NormalizeIdentifier(Value(Child(otherManager, "crdNumber"))),
            // Absent from every filing seen so far, but declared by the schema; the quarterly
            // data set does carry it, and restates these rows when it lands.
            HoldingsParsingHelper.NormalizeIdentifier(Value(Child(otherManager, "secFileNumber")))
        );
    }

    /// <summary>
    /// Parses the information-table XML into holding rows. Tolerates a missing
    /// or empty table (an amendment that removes every position) by returning
    /// an empty list.
    /// </summary>
    public List<Parsed13FHolding> ParseInformationTable(string infoTableXml)
    {
        var holdings = new List<Parsed13FHolding>();
        if (string.IsNullOrWhiteSpace(infoTableXml))
            return holdings;

        var root = XDocument.Parse(infoTableXml).Root;
        if (root == null)
            return holdings;

        // infoTable rows are flat direct children of the table root. Use
        // direct-child traversal so a field is never read from a sibling row
        // (recursive Descendants would cross row boundaries if the schema ever
        // nested). Fall back to a recursive scan only if the root is wrapped.
        var rows = Children(root, "infoTable").ToList();
        if (rows.Count == 0)
            rows = Descendants(root, "infoTable").ToList();

        foreach (var info in rows)
        {
            var amount = Child(info, "shrsOrPrnAmt");
            var voting = Child(info, "votingAuthority");

            holdings.Add(
                new Parsed13FHolding
                {
                    Cusip = Value(Child(info, "cusip")),
                    TitleOfClass = Value(Child(info, "titleOfClass")),
                    ShareType = Value(Child(amount, "sshPrnamtType")),
                    Shares = ParseLong(Value(Child(amount, "sshPrnamt"))),
                    Value = ParseLong(Value(Child(info, "value"))),
                    PutCall = Value(Child(info, "putCall")),
                    InvestmentDiscretion = Value(Child(info, "investmentDiscretion")),
                    VotingAuthSole = ParseLong(Value(Child(voting, "Sole"))),
                    VotingAuthShared = ParseLong(Value(Child(voting, "Shared"))),
                    VotingAuthNone = ParseLong(Value(Child(voting, "None"))),
                    // Raw comma list, not plucked here: the one shared interpretation lives
                    // in the bulk reader, which this value round-trips into via the archive.
                    OtherManagers = Value(Child(info, "otherManager")),
                    MissingValue = !IsQuantity(Child(info, "value")),
                    MissingSole = !IsQuantity(Child(voting, "Sole")),
                    MissingShared = !IsQuantity(Child(voting, "Shared")),
                    MissingNone = !IsQuantity(Child(voting, "None")),
                    HasExplicitZeroQuantities =
                        IsExplicitZero(Child(info, "value"))
                        && IsExplicitZero(Child(amount, "sshPrnamt"))
                        && IsExplicitZero(Child(voting, "Sole"))
                        && IsExplicitZero(Child(voting, "Shared"))
                        && IsExplicitZero(Child(voting, "None")),
                }
            );
        }

        return holdings;
    }

    private static IEnumerable<XElement> WithLocalName(
        IEnumerable<XElement> source,
        string localName
    ) =>
        source.Where(e =>
            string.Equals(e.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase)
        );

    private static IEnumerable<XElement> Children(XElement parent, string localName) =>
        WithLocalName(parent.Elements(), localName);

    private static XElement Descendant(XElement parent, string localName) =>
        parent == null ? null : Descendants(parent, localName).FirstOrDefault();

    private static IEnumerable<XElement> Descendants(XElement parent, string localName) =>
        WithLocalName(parent.Descendants(), localName);

    private static XElement Child(XElement parent, string localName) =>
        parent == null ? null : Children(parent, localName).FirstOrDefault();

    private static string Value(XElement element) => element?.Value.Trim();

    private static bool IsExplicitZero(XElement element) =>
        long.TryParse(
            Value(element),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var value
        )
        && value == 0;

    private static bool IsAmendmentValue(string raw) =>
        !string.IsNullOrEmpty(raw)
        && (
            raw.Equals("true", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("y", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("yes", StringComparison.OrdinalIgnoreCase)
            || raw == "1"
        );

    /// <summary>
    /// Header and cover-page dates are <c>MM-DD-YYYY</c>; a few historical filings use
    /// ISO. Returns <see cref="DateOnly.MinValue"/> when unparseable so the
    /// downstream pipeline filters the filing out rather than crashing.
    /// </summary>
    private static DateOnly ParseSecDate(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return DateOnly.MinValue;

        if (
            DateOnly.TryParseExact(
                raw.Trim(),
                "MM-dd-yyyy",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var exact
            )
        )
            return exact;

        return DateOnly.TryParse(
            raw.Trim(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var general
        )
            ? general
            : DateOnly.MinValue;
    }

    private static bool IsQuantity(XElement field) =>
        long.TryParse(
            Value(field)?.Replace(",", string.Empty),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out _
        );

    private static long ParseLong(string raw) =>
        long.TryParse(
            raw?.Replace(",", string.Empty),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var value
        )
            ? value
            : 0;
}
