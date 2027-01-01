using System.Text.RegularExpressions;
using System.Xml.Linq;
using Equibles.Core.Extensions;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories.Holdings;
using Equibles.Integrations.Sec.Models;

namespace Equibles.InsiderTrading.BusinessLogic;

/// <summary>
/// Pure parsing of SEC Form 3/4/5 ownership XML into <see cref="InsiderTransaction"/>
/// rows. The single source of truth for the parse, shared by the ingest pipeline
/// (which fetches the XML) and the reprocess pipeline (which replays a cached copy
/// when the parser version changes). Stateless — no I/O, no logging.
/// </summary>
public static class InsiderFilingParser
{
    internal const string NoSecuritiesTitle = "No Securities Owned";

    private const string XmlEnvelopeStart = "<XML>";
    private const string XmlEnvelopeEnd = "</XML>";

    // Both non-derivative and derivative XML tables share the same element names for the
    // fields we extract (securityTitle, transactionDate, transactionCoding, transactionAmounts,
    // postTransactionAmounts, ownershipNature). The SecurityTitle distinguishes the instrument
    // type (e.g., "Common Stock" vs "Stock Option (Right to Buy)"). For derivatives, Shares
    // and PricePerShare refer to the derivative instrument, not the underlying security.
    //
    // TransactionOrder is the source position, including rejected rows, so removing an
    // invalid date never changes the identity of a later row.
    // The XML's document order is the only natural identity Form 4 transactions have, and
    // the same order lets the reprocess pipeline map a re-parsed row back onto its stored row.
    public static List<InsiderTransaction> ParseTransactions(
        XElement root,
        InsiderOwner owner,
        Guid companyId,
        FilingData filing,
        bool isAmendment
    ) => ParseTransactionsCore(root, owner, companyId, filing, isAmendment, false);

    // Replay must retain rejected dates in its source map; dropping one shifts later rows.
    internal static List<InsiderTransaction> ParseTransactionsForReplay(
        XElement root,
        InsiderOwner owner,
        Guid companyId,
        FilingData filing,
        bool isAmendment
    ) => ParseTransactionsCore(root, owner, companyId, filing, isAmendment, true);

    private static List<InsiderTransaction> ParseTransactionsCore(
        XElement root,
        InsiderOwner owner,
        Guid companyId,
        FilingData filing,
        bool isAmendment,
        bool includeInvalidDates
    )
    {
        var transactions = new List<InsiderTransaction>();
        var footnotes = BuildFootnotes(root);

        // The Rule 10b5-1 affirmative-defense checkbox is a single document-level
        // element, so it applies to every row this filing contributes — stamp it
        // on each as they are added.
        var rule10b5One = ParseRule10b5One(root);
        var ownerRelationship = ParseOwnerRelationship(root);
        var originalFilingDate = isAmendment ? ParseDateOfOriginalSubmission(root) : null;

        var sourceOrder = 0;
        void AddParsed(InsiderTransaction tx)
        {
            var order = sourceOrder++;
            if (tx == null)
                return;
            // A Form 3/4/5 discloses an event that has already occurred, so a transaction date after
            // the filing date — or an absurd year from a source typo (e.g. 2035 or 0022) — is
            // impossible. Newest-first trade lists would otherwise sort such a row to the very top,
            // so drop it rather than store the bad date verbatim.
            if (
                !includeInvalidDates
                && !IsPlausibleTransactionDate(tx.TransactionDate, tx.FilingDate)
            )
                return;
            tx.TransactionOrder = order;
            tx.IsRule10b5One = rule10b5One;
            tx.OwnerRelationship = ownerRelationship;
            tx.OriginalFilingDate = originalFilingDate;
            tx.FilingForm = ParseOwnershipForm(filing.Form);
            transactions.Add(tx);
        }

        void WalkTable(
            string tableName,
            string txName,
            string holdingName,
            InsiderSecurityKind kind
        )
        {
            var table = root.Element(tableName);
            if (table == null)
                return;
            foreach (var txElement in table.Elements(txName))
                AddParsed(
                    ParseTransaction(
                        txElement,
                        owner,
                        companyId,
                        filing,
                        isAmendment,
                        kind,
                        footnotes
                    )
                );
            foreach (var holdingElement in table.Elements(holdingName))
                AddParsed(
                    ParseHolding(
                        holdingElement,
                        owner,
                        companyId,
                        filing,
                        isAmendment,
                        kind,
                        footnotes
                    )
                );
        }

        // The table a row lives in is the authoritative security classification —
        // nonDerivativeTable holds the issuer's actual shares, derivativeTable
        // holds options/warrants/convertibles/etc.
        WalkTable(
            "nonDerivativeTable",
            "nonDerivativeTransaction",
            "nonDerivativeHolding",
            InsiderSecurityKind.NonDerivative
        );
        WalkTable(
            "derivativeTable",
            "derivativeTransaction",
            "derivativeHolding",
            InsiderSecurityKind.Derivative
        );

        // A Form 3 with <noSecuritiesOwned>1</noSecuritiesOwned> reports that the owner
        // holds none of the issuer's securities — a legitimate filing whose tables are
        // empty by design. Emit a single 0-shares sentinel so this parse (the shared
        // source of truth) yields the same one row the ingest pipeline stores. Without
        // it the reprocess pipeline, which replays this parse, re-derives zero rows and
        // logs a phantom "stored 1 but re-parsed 0" divergence for every such filing.
        if (transactions.Count == 0 && DeclaresNoSecuritiesOwned(root))
            AddParsed(BuildNoSecuritiesOwnedSentinel(owner, companyId, filing, isAmendment));

        return transactions;
    }

    // Form 3 initial statements set <noSecuritiesOwned> to 1 when the reporting owner
    // holds none of the issuer's securities; both ownership tables are then empty.
    /// <summary>
    /// The filing date of the original report a Form 3/A, 4/A, or 5/A restates — the
    /// document-level <c>dateOfOriginalSubmission</c> element (a plain value, not
    /// wrapped like transaction fields). Null when absent or unparseable, which
    /// disables supersession for that amendment rather than guessing.
    /// </summary>
    public static DateOnly? ParseDateOfOriginalSubmission(XElement root)
    {
        var raw = root.Element("dateOfOriginalSubmission")?.Value?.Trim();
        if (string.IsNullOrEmpty(raw))
            return null;

        return TryParseTransactionDate(raw, out var date) ? date : null;
    }

    /// <summary>
    /// Maps the SEC's authoritative ownership form label to its base family.
    /// Unknown labels stay unknown rather than being inferred from row contents.
    /// </summary>
    public static InsiderOwnershipForm ParseOwnershipForm(string form) =>
        form?.Trim().ToUpperInvariant() switch
        {
            "3" or "3/A" => InsiderOwnershipForm.Form3,
            "4" or "4/A" => InsiderOwnershipForm.Form4,
            "5" or "5/A" => InsiderOwnershipForm.Form5,
            _ => InsiderOwnershipForm.Unknown,
        };

    /// <summary>
    /// The transaction-period anchor declared by the ownership document. Null when
    /// absent or unparseable, so callers can retain existing data rather than infer a
    /// financial date.
    /// </summary>
    internal static DateOnly? ParsePeriodOfReport(XElement root)
    {
        var raw = root.Element("periodOfReport")?.Value?.Trim();
        if (string.IsNullOrEmpty(raw))
            return null;

        return TryParseTransactionDate(raw, out var date) ? date : null;
    }

    /// <summary>
    /// The trades <see cref="ParseTransactions"/> left out of <paramref name="parsed"/> because
    /// neither their date nor the filing's period is usable: source position and the date as
    /// written. This parser cannot log, so its callers report them.
    /// </summary>
    public static List<(int Position, string Date)> DroppedTrades(
        XElement root,
        IEnumerable<InsiderTransaction> parsed
    )
    {
        var kept = parsed.Select(row => row.TransactionOrder).ToHashSet();
        return SourceTrades(root).Where(trade => !kept.Contains(trade.Position)).ToList();
    }

    /// <summary>Every trade of the document: its source position and its date as written.</summary>
    internal static IEnumerable<(int Position, string Date)> SourceTrades(XElement root)
    {
        var position = 0;
        foreach (var (table, row) in SourceTables)
        {
            var element = root.Element(table);
            foreach (var trade in element?.Elements(row + "Transaction") ?? [])
                yield return (position++, GetWrappedValue(trade, "transactionDate"));
            position += element?.Elements(row + "Holding").Count() ?? 0;
        }
    }

    private static readonly (string Table, string Row)[] SourceTables =
    [
        ("nonDerivativeTable", "nonDerivative"),
        ("derivativeTable", "derivative"),
    ];

    internal static bool DeclaresNoSecuritiesOwned(XElement root) =>
        ParseBool(root.Element("noSecuritiesOwned")?.Value);

    // The Rule 10b5-1(c) affirmative-defense checkbox (<aff10b5One>), added to the
    // ownership schema in EDGAR 23.1 (2023). A direct value element on the document
    // root — not wrapped in <value> like the transaction fields. Tri-state: absent
    // (pre-2023 schema) returns null so "unknown" stays distinct from an explicit
    // unchecked box (0 → false).
    internal static bool? ParseRule10b5One(XElement root)
    {
        var element = root.Element("aff10b5One");
        return element == null ? null : ParseBool(element.Value);
    }

    // Every joint filer holds an interest in the reported trade, so the rows carry the union of
    // their boxes; null when no reporting owner states a relationship.
    public static InsiderRelationship? ParseOwnerRelationship(XElement root)
    {
        InsiderRelationship? relationship = null;
        foreach (var owner in root.Elements("reportingOwner"))
        {
            var boxes = owner.Element("reportingOwnerRelationship");
            if (boxes == null)
                continue;
            relationship ??= InsiderRelationship.None;
            if (ParseBool(boxes.Element("isDirector")?.Value))
                relationship |= InsiderRelationship.Director;
            if (ParseBool(boxes.Element("isOfficer")?.Value))
                relationship |= InsiderRelationship.Officer;
            if (ParseBool(boxes.Element("isTenPercentOwner")?.Value))
                relationship |= InsiderRelationship.TenPercentOwner;
            if (ParseBool(boxes.Element("isOther")?.Value))
                relationship |= InsiderRelationship.Other;
        }
        return relationship;
    }

    // The 0-shares row recorded for a noSecuritiesOwned Form 3 — the owner's zero
    // baseline. No security exists to classify, so SecurityKind stays Unknown; the
    // 0 price is valid by design (nothing to validate or repair). Mirrors the row the
    // ingest pipeline persists so a re-parse reproduces it exactly.
    internal static InsiderTransaction BuildNoSecuritiesOwnedSentinel(
        InsiderOwner owner,
        Guid companyId,
        FilingData filing,
        bool isAmendment
    ) =>
        new()
        {
            InsiderOwnerId = owner.Id,
            EquityIssuerId = companyId,
            FilingDate = filing.FilingDate,
            TransactionDate = filing.ReportDate,
            TransactionCode = TransactionCode.Holding,
            AccessionNumber = filing.AccessionNumber,
            SecurityTitle = NoSecuritiesTitle,
            IsAmendment = isAmendment,
            FilingForm = ParseOwnershipForm(filing.Form),
            IsPriceValid = true,
            ParserVersion = InsiderTransaction.CurrentParserVersion,
        };

    /// <summary>
    /// Sanitize and parse an ownership filing payload into its <c>ownershipDocument</c>
    /// root, returning null for legacy non-XML or malformed filings. No logging — callers
    /// that need to report parse failures do so themselves.
    /// </summary>
    internal static XElement TryGetOwnershipRoot(string xmlContent)
    {
        if (string.IsNullOrWhiteSpace(xmlContent))
            return null;

        var sanitized = SanitizeXml(xmlContent);
        if (!sanitized.Contains("<ownershipDocument", StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            return XDocument.Parse(sanitized).Root;
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    /// <summary>
    /// The issuer CIK declared in the ownership document, with leading zeros stripped
    /// so it compares against the un-padded CIK stored on the company. Returns null for
    /// pre-XML-era filings that have no issuer block. A Form 4 surfaces in the EDGAR feed
    /// of every CIK it references — issuer and each reporting owner — so this lets callers
    /// confirm a filing actually belongs to the company being processed rather than to a
    /// public-company insider that merely reported a trade in another issuer.
    /// </summary>
    public static string GetIssuerCik(XElement root)
    {
        var cik = root?.Element("issuer")?.Element("issuerCik")?.Value?.Trim();
        return string.IsNullOrEmpty(cik) ? null : cik.TrimStart('0');
    }

    /// <summary>
    /// The CIKs of an ownership document's reporting owners, leading zeros dropped. A company
    /// among them reported its own holding in the issuer the document names.
    /// </summary>
    public static IReadOnlyList<string> GetReportingOwnerCiks(XElement root) =>
        (root?.Elements("reportingOwner") ?? [])
            .Select(owner =>
                owner
                    .Element("reportingOwnerId")
                    ?.Element("rptOwnerCik")
                    ?.Value?.Trim()
                    .TrimStart('0')
            )
            .Where(cik => !string.IsNullOrEmpty(cik))
            .ToList();

    /// <summary>
    /// Records on <paramref name="filing"/> who signed the document and the notes its actual-share
    /// rows cite on a holding, which readers need to tell one holding reported twice from two.
    /// </summary>
    public static void StampHoldingAttribution(InsiderFiling filing, XElement root)
    {
        filing.ReportingOwners = ParseReportingOwners(root);
        filing.HoldingNotes = ParseHoldingNotes(root);
    }

    internal static List<InsiderFilingOwner> ParseReportingOwners(XElement root) =>
        root.Elements("reportingOwner")
            .Select(owner => owner.Element("reportingOwnerId"))
            .Select(id => new InsiderFilingOwner
            {
                Cik = id?.Element("rptOwnerCik")?.Value?.Trim().TrimStart('0'),
                Name = id?.Element("rptOwnerName")?.Value?.Trim(),
            })
            .Where(owner => !string.IsNullOrEmpty(owner.Cik))
            .ToList();

    // The notes on the ownership nature and the balance: a note on a price or a trade date says
    // nothing about who holds the shares, and would double the stored text. One that defines a short
    // name those use ('held by the "2021 Trust"') is kept beside them, unless they give it the same
    // meaning: two definitions that disagree leave the name unresolved, so both must be seen.
    internal static Dictionary<string, string> ParseHoldingNotes(XElement root)
    {
        var footnotes = BuildFootnotes(root);
        var table = root.Element("nonDerivativeTable");
        var cited = (table?.Elements() ?? [])
            .SelectMany(row =>
                ParseOwnershipNatureFootnoteIds(row).Concat(ParseBalanceFootnoteIds(row))
            )
            .Distinct()
            .Where(footnotes.ContainsKey)
            .ToDictionary(id => id, id => footnotes[id]);
        var defined = InsiderVehicleNames.Definitions(cited.Values);
        var texts = cited.Values.ToList();
        foreach (var (id, text) in footnotes.Where(note => !cited.ContainsKey(note.Key)).ToList())
        {
            var adds = InsiderVehicleNames
                .Definitions([text])
                .Where(other =>
                    !defined.TryGetValue(other.Key, out var meaning)
                    || (!string.IsNullOrEmpty(other.Value) && other.Value != meaning)
                );
            if (adds.Any(name => texts.Exists(note => InsiderVehicleMoves.Names(note, name.Key))))
                cited[id] = text;
        }
        return cited;
    }

    /// <summary>
    /// The trading symbol an ownership filing states for <paramref name="issuerCik"/>, or null
    /// when the document is not that issuer's (a filing in a reporting owner's feed) or states none.
    /// </summary>
    public static string GetIssuerTradingSymbol(string submissionText, string issuerCik)
    {
        var root = TryGetOwnershipRoot(submissionText);
        var expectedCik = issuerCik?.Trim().TrimStart('0');
        if (root == null || string.IsNullOrEmpty(expectedCik) || GetIssuerCik(root) != expectedCik)
            return null;

        var symbol = root.Element("issuer")?.Element("issuerTradingSymbol")?.Value?.Trim();
        return string.IsNullOrEmpty(symbol) ? null : symbol;
    }

    internal static InsiderTransaction ParseTransaction(
        XElement txElement,
        InsiderOwner owner,
        Guid companyId,
        FilingData filing,
        bool isAmendment,
        InsiderSecurityKind kind,
        IReadOnlyDictionary<string, string> footnotes
    )
    {
        string Wrapped(params string[] path) => GetWrappedValue(txElement, path);

        var securityTitle = Wrapped("securityTitle")?.Trim();
        var transactionDateStr = Wrapped("transactionDate");
        var codeStr = txElement
            .Element("transactionCoding")
            ?.Element("transactionCode")
            ?.Value?.Trim();
        var sharesStr = Wrapped("transactionAmounts", "transactionShares");
        var priceStr = Wrapped("transactionAmounts", "transactionPricePerShare");
        var adCode = Wrapped("transactionAmounts", "transactionAcquiredDisposedCode")?.Trim();
        var sharesAfterStr = Wrapped("postTransactionAmounts", "sharesOwnedFollowingTransaction");
        if (!TryParseTransactionDate(transactionDateStr, out var transactionDate))
            return null;

        // A Form 4 reports an already-executed trade and must be filed within two business
        // days of it, so the transaction can never post-date its filing. Filer year typos (a
        // date keyed 2035 or 0022) otherwise pass through verbatim and sort to the top or
        // bottom of the insider history. Anchor an implausible date to the filing's period of
        // report — the date SEC requires to match the transaction, and the same anchor the
        // holding path already trusts.
        if (!IsPlausibleTransactionDate(transactionDate, filing.FilingDate))
            transactionDate = filing.ReportDate;

        // Derivative rows carry the 1:1 evidence the price validator needs to repair a total
        // typed into the per-unit field; a footnote-only or absent value stays null.
        var isDerivative = kind == InsiderSecurityKind.Derivative;
        var underlyingShares = isDerivative
            ? ParseNullableLong(Wrapped("underlyingSecurity", "underlyingSecurityShares"))
            : null;
        var exercisePrice = isDerivative
            ? ParseNullableDecimal(Wrapped("conversionOrExercisePrice"))
            : null;

        return new InsiderTransaction
        {
            InsiderOwnerId = owner.Id,
            EquityIssuerId = companyId,
            FilingDate = filing.FilingDate,
            TransactionDate = transactionDate,
            TransactionCode = ParseTransactionCode(codeStr),
            Shares = ParseLong(sharesStr),
            FiledShares = ParseNullableDecimal(sharesStr),
            PricePerShare = ParseDecimal(priceStr),
            AcquiredDisposed =
                adCode == "D" ? AcquiredDisposed.Disposed : AcquiredDisposed.Acquired,
            SharesOwnedAfter = ParseLong(sharesAfterStr),
            FiledSharesAfter = ParseNullableDecimal(sharesAfterStr),
            OwnershipNature = ParseOwnershipNature(txElement),
            NatureOfOwnership = ParseNatureOfOwnership(txElement),
            OwnershipNatureFootnoteIds = ParseOwnershipNatureFootnoteIds(txElement),
            BalanceFootnoteIds = ParseBalanceFootnoteIds(txElement),
            SecurityTitle = securityTitle,
            AccessionNumber = filing.AccessionNumber,
            IsAmendment = isAmendment,
            SecurityKind = kind,
            ParserVersion = InsiderTransaction.CurrentParserVersion,
            Notes = ExtractNotes(txElement, footnotes),
            UnderlyingShares = underlyingShares,
            ExercisePrice = exercisePrice,
            FiledTerms = ParseFiledTerms(txElement),
        };
    }

    // Two options can agree in every stored column and expire years apart.
    private static string ParseFiledTerms(XElement trade)
    {
        string Value(params string[] path) => GetWrappedValue(trade, path)?.Trim() ?? "";
        string Amount(params string[] path) =>
            ParseNullableDecimal(GetWrappedValue(trade, path)) is { } amount
                ? FormattableString.Invariant($"{amount:0.############################}")
                : "";
        return string.Join(
            '|',
            Amount("transactionAmounts", "transactionPricePerShare"),
            XmlCalendarDate.WithoutZone(Value("exerciseDate")),
            XmlCalendarDate.WithoutZone(Value("expirationDate")),
            InsiderHolderNames.Words(Value("underlyingSecurity", "underlyingSecurityTitle")),
            Amount("underlyingSecurity", "underlyingSecurityShares")
        );
    }

    internal static InsiderTransaction ParseHolding(
        XElement holdingElement,
        InsiderOwner owner,
        Guid companyId,
        FilingData filing,
        bool isAmendment,
        InsiderSecurityKind kind,
        IReadOnlyDictionary<string, string> footnotes
    )
    {
        var securityTitle = GetWrappedValue(holdingElement, "securityTitle")?.Trim();
        var sharesStr = GetWrappedValue(
            holdingElement,
            "postTransactionAmounts",
            "sharesOwnedFollowingTransaction"
        );

        return new InsiderTransaction
        {
            InsiderOwnerId = owner.Id,
            EquityIssuerId = companyId,
            FilingDate = filing.FilingDate,
            TransactionDate = filing.ReportDate,
            // A holding element reports a position, not a trade: tag it Holding so
            // transaction lists can drop it while ownership summaries keep it.
            TransactionCode = TransactionCode.Holding,
            Shares = ParseLong(sharesStr),
            PricePerShare = 0,
            AcquiredDisposed = AcquiredDisposed.Acquired,
            SharesOwnedAfter = ParseLong(sharesStr),
            FiledSharesAfter = ParseNullableDecimal(sharesStr),
            OwnershipNature = ParseOwnershipNature(holdingElement),
            NatureOfOwnership = ParseNatureOfOwnership(holdingElement),
            OwnershipNatureFootnoteIds = ParseOwnershipNatureFootnoteIds(holdingElement),
            BalanceFootnoteIds = ParseBalanceFootnoteIds(holdingElement),
            SecurityTitle = securityTitle,
            AccessionNumber = filing.AccessionNumber,
            IsAmendment = isAmendment,
            SecurityKind = kind,
            ParserVersion = InsiderTransaction.CurrentParserVersion,
            Notes = ExtractNotes(holdingElement, footnotes),
        };
    }

    // Build the filing's footnote table: id → text. The <footnotes> block sits at
    // the document root; transactions reference its entries by id. Returns an empty
    // map when the filing has no footnotes.
    private static Dictionary<string, string> BuildFootnotes(XElement root)
    {
        var footnotesElement = root.Element("footnotes");
        if (footnotesElement == null)
            return new Dictionary<string, string>();

        var result = new Dictionary<string, string>();
        foreach (var footnote in footnotesElement.Elements("footnote"))
        {
            var id = footnote.Attribute("id")?.Value;
            var text = footnote.Value?.Trim();
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(text))
                continue;
            // Last one wins on a duplicate id (shouldn't happen, but be deterministic).
            result[id] = text;
        }
        return result;
    }

    // Resolve every footnote referenced anywhere within a transaction/holding
    // element — Form 4 places <footnoteId id="Fx"/> on the row itself and on
    // individual fields (price, shares, ownership). Collect them in document
    // order, de-duplicated by id, and map to their text. Form 4 transactions are
    // flat (siblings under their table), so this subtree holds only this row's
    // references — never a sibling row's or the document-level <footnotes> block.
    internal static List<string> ExtractNotes(
        XElement element,
        IReadOnlyDictionary<string, string> footnotes
    )
    {
        var notes = new List<string>();
        var seen = new HashSet<string>();
        foreach (var reference in element.Descendants("footnoteId"))
        {
            var id = reference.Attribute("id")?.Value;
            if (string.IsNullOrEmpty(id) || !seen.Add(id))
                continue;
            if (footnotes.TryGetValue(id, out var text) && !string.IsNullOrEmpty(text))
                notes.Add(text);
        }
        return notes;
    }

    // "I" → Indirect, anything else (including "D" and absent) → Direct. The
    // ownershipNature element is required by the ownership XSD, but legacy
    // filings sometimes omit or misspell it; defaulting to Direct matches the
    // existing inline behavior across ParseTransaction / ParseHolding.
    internal static OwnershipNature ParseOwnershipNature(XElement element)
    {
        var value = GetWrappedValue(element, "ownershipNature", "directOrIndirectOwnership")
            ?.Trim();
        return value == "I" ? OwnershipNature.Indirect : OwnershipNature.Direct;
    }

    internal const int NatureOfOwnershipMaxLength = 256;

    // The filed natureOfOwnership text with whitespace runs collapsed; null when absent or blank.
    internal static string ParseNatureOfOwnership(XElement element)
    {
        var value = GetWrappedValue(element, "ownershipNature", "natureOfOwnership");
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var collapsed = string.Join(
            ' ',
            value.Split((char[])null, StringSplitOptions.RemoveEmptyEntries)
        );
        return collapsed.Length <= NatureOfOwnershipMaxLength
            ? collapsed
            : collapsed[..NatureOfOwnershipMaxLength];
    }

    // Footnote ids anywhere in the row's ownershipNature block: filers attach the footnote that
    // names a vehicle to natureOfOwnership or to directOrIndirectOwnership.
    internal static List<string> ParseOwnershipNatureFootnoteIds(XElement element) =>
        FootnoteIds(element.Element("ownershipNature"));

    // Footnote ids on the balance the row reports. Some filers name the vehicle there (Nelnet's
    // trusts and GRATs); others explain the balance, such as shares bought under an ESPP.
    internal static List<string> ParseBalanceFootnoteIds(XElement element) =>
        FootnoteIds(
            element.Element("postTransactionAmounts")?.Element("sharesOwnedFollowingTransaction")
        );

    private static List<string> FootnoteIds(XElement element) =>
        element
            ?.Descendants("footnoteId")
            .Select(reference => reference.Attribute("id")?.Value?.Trim())
            .Where(id => !string.IsNullOrEmpty(id))
            .Distinct()
            .ToList()
        ?? [];

    // SEC ownership XML wraps each field in <field><value>...</value></field>,
    // sometimes nested under a grouping element (transactionAmounts, etc.).
    // Walk the path then read the inner <value>.
    internal static string GetWrappedValue(XElement parent, params string[] path)
    {
        var element = parent;
        foreach (var name in path)
        {
            element = element?.Element(name);
        }
        return element?.Element("value")?.Value;
    }

    internal static string SanitizeXml(string xml)
    {
        // SEC filings wrap the actual XML inside an SGML envelope.
        var xmlStart = xml.IndexOf(XmlEnvelopeStart, StringComparison.OrdinalIgnoreCase);
        var xmlEnd = xml.IndexOf(XmlEnvelopeEnd, StringComparison.OrdinalIgnoreCase);
        if (xmlStart >= 0 && xmlEnd > xmlStart)
        {
            xml = xml[(xmlStart + XmlEnvelopeStart.Length)..xmlEnd].Trim();
        }

        // Fix unescaped ampersands in entity names
        return Regex.Replace(xml, @"&(?!(amp|lt|gt|quot|apos|#\d+|#x[\da-fA-F]+);)", "&amp;");
    }

    // SEC's electronic ownership filings describe modern trades; a year before this floor
    // (the earliest seen in production was 0022) is a keyed-wrong date, not a real trade.
    // Paired with the "never after the filing date" rule it brackets a plausible transaction
    // date in both directions.
    internal const int MinPlausibleTransactionYear = 1900;

    internal static bool IsPlausibleTransactionDate(
        DateOnly transactionDate,
        DateOnly filingDate
    ) => transactionDate.Year >= MinPlausibleTransactionYear && transactionDate <= filingDate;

    // Form 4 transactionDate is an XSD date: ISO yyyy-MM-dd, with an optional zone that some
    // filing software writes ("2026-09-08-05:00"); refusing it dropped the trade. Parse it
    // culture-independently — under a non-Gregorian host culture (e.g.
    // ar-SA Umm al-Qura) culture-sensitive TryParse fails and every insider
    // transaction would be silently dropped.
    internal static bool TryParseTransactionDate(
        string transactionDateStr,
        out DateOnly transactionDate
    ) =>
        DateOnly.TryParse(
            XmlCalendarDate.WithoutZone(transactionDateStr),
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None,
            out transactionDate
        );

    internal static TransactionCode ParseTransactionCode(string code)
    {
        return code?.Trim().ToUpperInvariant() switch
        {
            "P" => TransactionCode.Purchase,
            "S" => TransactionCode.Sale,
            "A" => TransactionCode.Award,
            "M" => TransactionCode.Conversion,
            "X" => TransactionCode.Exercise,
            "F" => TransactionCode.TaxPayment,
            "E" => TransactionCode.Expiration,
            "G" => TransactionCode.Gift,
            "I" => TransactionCode.Discretionary,
            "W" => TransactionCode.Inheritance,
            _ => TransactionCode.Other,
        };
    }

    internal static bool ParseBool(string value)
    {
        return value?.Trim() is "1" or "true" or "True" or "TRUE";
    }

    internal static long ParseLong(string value)
    {
        if (string.IsNullOrEmpty(value))
            return 0;
        if (long.TryParse(value, out var result))
            return result;
        var d = ParseDecimal(value);
        return d > long.MaxValue || d < long.MinValue ? 0 : (long)d;
    }

    // Null when the field is absent, blank, unparseable or out of range, so missing evidence
    // stays distinct from a filed zero; truncates like ParseLong.
    internal static long? ParseNullableLong(string value)
    {
        var parsed = ParseNullableDecimal(value);
        if (parsed == null || parsed > long.MaxValue || parsed < long.MinValue)
            return null;
        return (long)parsed.Value;
    }

    internal static decimal? ParseNullableDecimal(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        return decimal.TryParse(
            value,
            System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture,
            out var result
        )
            ? result
            : null;
    }

    internal static decimal ParseDecimal(string value) => ParseNullableDecimal(value) ?? 0;
}
