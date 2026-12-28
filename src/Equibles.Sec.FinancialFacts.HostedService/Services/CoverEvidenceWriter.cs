using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Extensions;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Stores what one filing's cover proves (<see cref="IssuerCoverEvidence"/>). Which rows a registrant's copy keeps is
/// read from the cover alone, never from SEC's current ticker directory as the latest-symbol rows are, so the same
/// filing always gives the same rows whatever was read before it.
/// </summary>
internal sealed class CoverEvidenceWriter(EquiblesFinancialDbContext dbContext)
{
    /// <summary>
    /// The version of what a cover reading stores. It is separate from
    /// <see cref="XbrlFactExtractionService.CurrentVersion"/>, so raising it re-reads covers without extracting facts
    /// again, and a new facts version re-reads no cover.
    /// </summary>
    public const int ReaderVersion = 1;

    private readonly IssuerCoverEvidenceRepository _repository = new(dbContext);

    /// <summary>
    /// Replaces the document's rows with this reading's. An unchanged reading writes nothing. A cover that states
    /// nothing leaves a row only where one is expected or an earlier reading left one.
    /// </summary>
    public async Task Write(
        Document document,
        InlineXbrlParseResult cover,
        CancellationToken cancellationToken
    )
    {
        var evidence = await Find(document, cancellationToken);
        if (
            evidence == null
            && cover.CoverListings.Count == 0
            && cover.CoverShareCounts.Count == 0
            && !CoverEvidenceReplay.Forms.Contains(document.DocumentType)
        )
            return;
        var issuer =
            await new EquityIssuerRepository(dbContext).Get(document.EquityIssuerId)
            ?? throw new InvalidOperationException("The filing's native issuer is missing.");
        var registrations = cover
            .CoverListings.Select((listing, index) => (listing.Context, Row: Build(listing, index)))
            .Where(row => IsIssuers(row.Context, issuer))
            .Select(row => row.Row)
            .ToList();
        var counts = cover
            .CoverShareCounts.Select((count, index) => (count.Context, Row: Build(count, index)))
            .Where(row => IsIssuers(row.Context, issuer))
            .Select(row => row.Row)
            .ToList();
        evidence ??= Add(document);

        // Sets land before the rows that name them, as they do for facts.
        await new FinancialDimensionSetWriter(
            new FinancialDimensionSetRepository(dbContext)
        ).AddMissing(StoredDimensions(cover), cancellationToken);

        evidence.EquityIssuerId = document.EquityIssuerId;
        evidence.AccessionNumber = document.AccessionNumber;
        evidence.Form = document.DocumentType;
        evidence.FiledDate = document.ReportingDate;
        evidence.ReaderVersion = ReaderVersion;
        evidence.AttemptVersion = ReaderVersion;
        evidence.Attempts = 0;
        Replace(evidence.Id, evidence.Registrations, registrations);
        Replace(evidence.Id, evidence.ShareCounts, counts);
        await _repository.SaveChanges();
    }

    /// <summary>Counts one failed reading; the rows an earlier reader stored stay.</summary>
    public async Task RecordFailure(Document document, CancellationToken cancellationToken)
    {
        var evidence = await Find(document, cancellationToken) ?? Add(document);
        if (evidence.AttemptVersion < ReaderVersion)
            evidence.Attempts = 0;
        evidence.AttemptVersion = ReaderVersion;
        evidence.Attempts++;
        await _repository.SaveChanges();
    }

    private Task<IssuerCoverEvidence> Find(
        Document document,
        CancellationToken cancellationToken
    ) =>
        _repository
            .GetByDocumentId(document.Id)
            .Include(row => row.Registrations)
            .Include(row => row.ShareCounts)
            .SingleOrDefaultAsync(cancellationToken);

    private IssuerCoverEvidence Add(Document document) =>
        _repository.Add(
            new IssuerCoverEvidence
            {
                EquityIssuerId = document.EquityIssuerId,
                DocumentId = document.Id,
                AccessionNumber = document.AccessionNumber,
                Form = document.DocumentType,
                FiledDate = document.ReportingDate,
            }
        );

    // Rows keep their identity by place on the cover, so a second reading of the same cover changes nothing.
    private void Replace<TRow>(Guid evidenceId, List<TRow> stored, List<TRow> read)
        where TRow : IssuerCoverStatementRow
    {
        var storedByNumber = stored.ToDictionary(row => row.RowNumber);
        var numbers = read.Select(row => row.RowNumber).ToHashSet();
        dbContext.RemoveRange(stored.Where(row => !numbers.Contains(row.RowNumber)).ToList());
        foreach (var row in read)
        {
            row.IssuerCoverEvidenceId = evidenceId;
            if (storedByNumber.TryGetValue(row.RowNumber, out var existing))
            {
                row.Id = existing.Id;
                dbContext.Entry(existing).CurrentValues.SetValues(row);
            }
            else
                dbContext.Add(row);
        }
    }

    // A row the cover gives to another registrant is that registrant's copy's. One it leaves open stays on every copy.
    private static bool IsIssuers(ParsedCoverContext context, EquityIssuer issuer) =>
        context.RegistrantEvidence switch
        {
            CoverRegistrantEvidence.Stated => XbrlFactExtractionService.FilesForIssuer(
                context.RegistrantCik,
                issuer
            ),
            CoverRegistrantEvidence.SoleCoRegistrant => !XbrlFactExtractionService.FilesForIssuer(
                context.FilerCik,
                issuer
            ),
            _ => true,
        };

    private static IssuerCoverRegistration Build(ParsedSecurityListing listing, int index) =>
        Describe(
            new IssuerCoverRegistration
            {
                Title = listing.Title.TruncateToFit(500),
                TradingSymbol = XbrlFactExtractionService.NormalizeTradingSymbol(
                    listing.TradingSymbol
                ),
                FiledTradingSymbol = listing.TradingSymbol.TruncateToFit(100),
                ExchangeName = listing.ExchangeName.TruncateToFit(100),
            },
            listing.Context,
            listing.Conflicts,
            index
        );

    private static IssuerCoverShareCount Build(ParsedCoverShareCount count, int index) =>
        Describe(
            new IssuerCoverShareCount
            {
                Value = count.Value,
                Unit = Fits(count.Unit, 32),
                Decimals = count.Decimals,
                AsOfDate = count.Context.IsInstant ? count.Context.PeriodEnd : null,
            },
            count.Context,
            count.Conflicts,
            index
        );

    private static TRow Describe<TRow>(
        TRow row,
        ParsedCoverContext context,
        CoverFieldConflict conflicts,
        int index
    )
        where TRow : IssuerCoverStatementRow
    {
        row.RowNumber = index + 1;
        row.ContextId = Fits(context.ContextId, IssuerCoverStatementRow.ContextIdMaxLength);
        row.PeriodStart = context.PeriodStart;
        row.PeriodEnd = context.PeriodEnd;
        row.DimensionsKey = AreStorable(context.Dimensions)
            ? XbrlDimensionsKey.Compute(context.Dimensions)
            : null;
        // A name too long for its column is no proof: cut short, it could name another class.
        var isStated =
            context.ClassEvidence == CoverClassEvidence.Stated && AreStorable(context.Dimensions);
        row.ClassEvidence =
            context.ClassEvidence == CoverClassEvidence.Stated && !isStated
                ? CoverClassEvidence.Unresolved
                : context.ClassEvidence;
        row.ClassAxis = isStated ? context.ClassAxis : null;
        row.ClassMember = isStated ? context.ClassMember : null;
        row.RegistrantEvidence = context.RegistrantEvidence;
        row.RegistrantCik = context.RegistrantCik;
        row.FilerCik = CikNormalizer.Canonicalize(context.FilerCik);
        row.LegalEntityMember = Fits(
            context.LegalEntityMember,
            IssuerCoverStatementRow.QNameMaxLength
        );
        row.Conflicts = conflicts;
        return row;
    }

    private static Dictionary<string, List<ParsedXbrlDimension>> StoredDimensions(
        InlineXbrlParseResult cover
    ) =>
        cover
            .CoverListings.Select(listing => listing.Context.Dimensions)
            .Concat(cover.CoverShareCounts.Select(count => count.Context.Dimensions))
            .Where(AreStorable)
            .DistinctBy(XbrlDimensionsKey.Compute)
            .ToDictionary(XbrlDimensionsKey.Compute);

    private static bool AreStorable(List<ParsedXbrlDimension> dimensions) =>
        dimensions != null
        && dimensions.All(dimension =>
            dimension.Axis.Length <= IssuerCoverStatementRow.QNameMaxLength
            && dimension.Member.Length <= IssuerCoverStatementRow.QNameMaxLength
        );

    private static string Fits(string value, int maxLength) =>
        value?.Length <= maxLength ? value : null;
}
