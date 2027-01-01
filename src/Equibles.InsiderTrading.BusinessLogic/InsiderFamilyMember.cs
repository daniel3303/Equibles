using System.Xml.Linq;
using Equibles.InsiderTrading.Data.Models;
using Equibles.Integrations.Sec.Models;
using Microsoft.Extensions.Logging;

namespace Equibles.InsiderTrading.BusinessLogic;

/// <summary>
/// One filing of a family as stored, beside the rows its ownership XML reports and which stored row
/// each of those is.
/// </summary>
internal sealed class InsiderFamilyMember
{
    public string AccessionNumber { get; private init; }
    public DateOnly FilingDate { get; private init; }

    /// <summary>The filing's period of report, which dates its holdings and its marker.</summary>
    public DateOnly ReportDate { get; private init; }

    public Guid OwnerId { get; private init; }
    public Guid IssuerId { get; private set; }
    public InsiderOwnershipForm Form { get; private init; }
    public bool IsAmendment { get; private init; }
    public DateOnly? OriginalFilingDate { get; private init; }

    /// <summary>Every stored row of the filing, ingest markers included.</summary>
    public List<InsiderTransaction> Stored { get; private init; }

    /// <summary>The stored rows as they were read, before anything changed them.</summary>
    public List<InsiderStoredRow> Before { get; private init; }

    /// <summary>The ownership document, null when none is stored or it cannot be read.</summary>
    public XElement Root { get; private init; }

    /// <summary>
    /// The rows that take part in the reconciliation: those the document reports, or the stored rows
    /// themselves when the document cannot account for every one of them. Only a filing read from
    /// its document gets rows added.
    /// </summary>
    public IReadOnlyList<InsiderTransaction> Source { get; private init; }

    public bool FromDocument { get; private init; }

    /// <summary>The stored row of each document row that is stored.</summary>
    public Dictionary<InsiderTransaction, InsiderTransaction> StoredBySource
    {
        get;
        private init;
    } = [];

    /// <summary>
    /// Stored rows whose date and filing period are both impossible: kept for audit and hidden from
    /// every read, so they take no part in the reconciliation.
    /// </summary>
    public List<InsiderTransaction> Retained { get; private init; } = [];

    /// <summary>Trades of the document that carry no usable date: position and date as written.</summary>
    public List<(int Position, string Date)> Dropped { get; private init; } = [];

    /// <summary>False for a stored row no document row could be told for.</summary>
    public bool HasSource(InsiderTransaction row) => StoredBySource.ContainsValue(row);

    public bool IsStale =>
        Stored.Any(row => row.ParserVersion < InsiderTransaction.CurrentParserVersion);

    public InsiderFamilyFiling ToFiling() =>
        new(
            AccessionNumber,
            FilingDate,
            IsAmendment,
            Root != null
                ? InsiderFilingParser.DeclaresNoSecuritiesOwned(Root)
                : Source.Any(row =>
                    row.TransactionCode == TransactionCode.Holding
                    && row.SecurityTitle == InsiderFilingParser.NoSecuritiesTitle
                ),
            Source
        );

    /// <summary>A filing being ingested: nothing of it is stored but markers of an older version.</summary>
    public static InsiderFamilyMember Incoming(
        XElement root,
        InsiderOwner owner,
        Guid issuerId,
        FilingData filing,
        List<InsiderTransaction> staleMarkers
    )
    {
        var isAmendment = IsAmendmentForm(filing.Form);
        var rows = InsiderFilingParser.ParseTransactions(
            root,
            owner,
            issuerId,
            filing,
            isAmendment
        );
        KeepFiledPrices(rows);
        return new InsiderFamilyMember
        {
            AccessionNumber = filing.AccessionNumber,
            FilingDate = filing.FilingDate,
            ReportDate = filing.ReportDate,
            OwnerId = owner.Id,
            IssuerId = issuerId,
            Form = InsiderFilingParser.ParseOwnershipForm(filing.Form),
            IsAmendment = isAmendment,
            OriginalFilingDate = isAmendment
                ? InsiderFilingParser.ParseDateOfOriginalSubmission(root)
                : null,
            Stored = staleMarkers,
            Before = staleMarkers.Select(InsiderStoredRow.Of).ToList(),
            Root = root,
            Source = rows,
            FromDocument = true,
            Dropped = InsiderFilingParser.DroppedTrades(root, rows),
        };
    }

    /// <summary>
    /// A stored filing. <paramref name="renumber"/> lets rows stored before their source position was
    /// kept be read against the document; without it such a filing takes part as it is stored.
    /// </summary>
    public static InsiderFamilyMember FromStored(
        List<InsiderTransaction> stored,
        XElement root,
        bool renumber,
        ILogger logger
    )
    {
        var before = stored.Select(InsiderStoredRow.Of).ToList();
        var first = stored[0];
        var form = root?.Element("documentType")?.Value?.Trim();
        var isAmendment = root != null ? IsAmendmentForm(form) : first.IsAmendment;
        var rows = stored
            .Where(row => row.TransactionCode != TransactionCode.IngestMarker)
            .ToList();
        var legacy =
            !renumber
            && rows.Any(row => row.ParserVersion < InsiderFilingRowMatches.SourcePositionVersion);
        var filing = new FilingData
        {
            AccessionNumber = first.AccessionNumber,
            FilingDate = first.FilingDate,
            Form = form,
            // periodOfReport is the authoritative fallback used by the parser when a filer keyed an
            // impossible transaction date. Falling back to the stored date preserves legacy behavior
            // only for malformed documents that omit it.
            ReportDate =
                (root == null ? null : InsiderFilingParser.ParsePeriodOfReport(root))
                ?? first.TransactionDate,
        };
        // Rejected source rows stay in the parse, so each keeps the position it was stored under.
        var parsed =
            root == null || legacy
                ? []
                : InsiderFilingParser.ParseTransactionsForReplay(
                    root,
                    new InsiderOwner { Id = first.InsiderOwnerId },
                    first.EquityIssuerId,
                    filing,
                    isAmendment
                );
        KeepFiledPrices(parsed);
        var matches = InsiderFilingRowMatches.MatchAll(rows, parsed);
        // Early ingest code stored a made-up "No Securities Owned" row for a filing that reports none.
        var emptyParse = parsed.Count == 0 && rows.All(IsLegacyEmptyParseMarker);
        var fromDocument = root != null && !legacy && (matches.Count == rows.Count || emptyParse);
        if (!fromDocument && root != null && !legacy)
            logger.LogWarning(
                "Insider filing {AccessionNumber}: matched {MatchedCount} of {StoredCount} stored rows against {ParsedCount} source rows; unmatched rows keep prior data and none is added",
                first.AccessionNumber,
                matches.Count,
                rows.Count,
                parsed.Count
            );

        var usable = parsed
            .Where(row =>
                InsiderFilingParser.IsPlausibleTransactionDate(row.TransactionDate, row.FilingDate)
            )
            .ToList();
        var retained = rows.Where(row =>
                !InsiderFilingParser.IsPlausibleTransactionDate(
                    matches.GetValueOrDefault(row.Id, row).TransactionDate,
                    row.FilingDate
                )
            )
            .ToList();
        // Values no column holds alone: a filing read only as another's possible relative is tracked
        // too, and nothing of it may be saved that its own re-read did not show.
        foreach (var row in rows)
            if (matches.TryGetValue(row.Id, out var source))
            {
                row.FiledTerms = source.FiledTerms;
                row.UnderlyingShares = source.UnderlyingShares;
                row.ExercisePrice = source.ExercisePrice;
            }
        return new InsiderFamilyMember
        {
            AccessionNumber = first.AccessionNumber,
            FilingDate = first.FilingDate,
            ReportDate = filing.ReportDate,
            OwnerId = first.InsiderOwnerId,
            IssuerId = first.EquityIssuerId,
            Form = root != null ? InsiderFilingParser.ParseOwnershipForm(form) : first.FilingForm,
            IsAmendment = isAmendment,
            OriginalFilingDate =
                !isAmendment ? null
                : root != null ? InsiderFilingParser.ParseDateOfOriginalSubmission(root)
                : first.OriginalFilingDate,
            Stored = stored,
            Before = before,
            Root = root,
            Source = fromDocument ? usable : rows.Except(retained).ToList(),
            FromDocument = fromDocument,
            StoredBySource = rows.Where(row => matches.ContainsKey(row.Id))
                .ToDictionary(row => matches[row.Id]),
            Retained = retained,
            Dropped = root == null || legacy ? [] : InsiderFilingParser.DroppedTrades(root, usable),
        };
    }

    /// <summary>Puts every row, those still to be added too, under another issuer.</summary>
    public void MoveTo(Guid issuerId)
    {
        IssuerId = issuerId;
        foreach (var row in Stored.Concat(Source))
            row.EquityIssuerId = issuerId;
    }

    public static bool IsLegacyEmptyParseMarker(InsiderTransaction row) =>
        row.TransactionCode == TransactionCode.Other
        && row.SecurityTitle == InsiderFilingParser.NoSecuritiesTitle
        && row.Shares == 0;

    private static bool IsAmendmentForm(string form) =>
        form?.Contains("/A", StringComparison.OrdinalIgnoreCase) == true;

    // The parser leaves the filed price in the effective field; a later repair overwrites only that.
    private static void KeepFiledPrices(List<InsiderTransaction> rows)
    {
        foreach (var row in rows)
            row.ReportedPricePerShare = row.PricePerShare;
    }
}
