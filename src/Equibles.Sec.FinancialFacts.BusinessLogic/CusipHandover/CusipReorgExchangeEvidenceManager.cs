using Equibles.CommonStocks.Data.Models;
using Equibles.Core.AutoWiring;
using Equibles.Core.Exceptions;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.CusipHandover;

/// <summary>Stores what a reader of filings found about an exchange of one registrant's shares for another's.</summary>
[Service]
public class CusipReorgExchangeEvidenceManager(CusipReorgExchangeEvidenceRepository evidence)
{
    /// <summary>
    /// Stores one reading. A filing has one row for each number: reading it again replaces what the
    /// row says and keeps when it was made.
    /// </summary>
    public async Task<CusipReorgExchangeEvidence> Store(
        CusipReorgExchangeEvidence reading,
        CancellationToken cancellationToken = default
    )
    {
        var cusip = reading.Cusip?.Trim().ToUpperInvariant();
        var cik = reading.PredecessorCik?.Trim().TrimStart('0');
        var accession = reading.AccessionNumber?.Trim();
        if (reading.EquityIssuerId == Guid.Empty || cusip is not { Length: 9 })
            throw new DomainValidationException("A reading names an issuer and a CUSIP.");
        if (string.IsNullOrEmpty(accession))
            throw new DomainValidationException("A reading names its filing's accession number.");
        if (
            string.IsNullOrEmpty(cik)
            || string.IsNullOrWhiteSpace(reading.Form)
            || reading.FiledDate == default
        )
            throw new DomainValidationException(
                "A reading names the earlier registrant and its filing's form and date."
            );
        if (!Enum.IsDefined(reading.Status))
            throw new DomainValidationException("The status of a reading is not known.");
        // Cut short, a quotation could lose the words that decide.
        if (reading.Excerpt?.Length > CusipReorgExchangeEvidence.ExcerptLength)
            throw new DomainValidationException(
                $"An excerpt has at most {CusipReorgExchangeEvidence.ExcerptLength} characters."
            );
        if (
            reading.Status == ReorgExchangeStatus.VerifiedOneForOne
            && (
                string.IsNullOrWhiteSpace(reading.Excerpt)
                || reading.EffectiveDate == null
                || reading.ValidatedAt == null
            )
        )
            throw new DomainValidationException(
                "A verified exchange needs its excerpt, its effective date and the time it was validated."
            );

        var row = await evidence
            .GetAll()
            .FirstOrDefaultAsync(
                stored =>
                    stored.EquityIssuerId == reading.EquityIssuerId
                    && stored.Cusip == cusip
                    && stored.AccessionNumber == accession,
                cancellationToken
            );
        if (row == null)
            evidence.Add(
                row = new CusipReorgExchangeEvidence
                {
                    EquityIssuerId = reading.EquityIssuerId,
                    Cusip = cusip,
                    AccessionNumber = accession,
                }
            );
        row.PredecessorCik = cik;
        row.Form = reading.Form.Trim();
        row.FiledDate = reading.FiledDate;
        row.Excerpt = reading.Excerpt;
        row.Parties = reading.Parties;
        row.ShareClasses = reading.ShareClasses;
        row.EffectiveDate = reading.EffectiveDate;
        row.Status = reading.Status;
        row.ReaderVersion = reading.ReaderVersion;
        row.ValidatedAt = reading.ValidatedAt;
        await evidence.SaveChanges();
        return row;
    }
}
