using Equibles.CommonStocks.BusinessLogic.CusipHandover;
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
        var key = Validate(reading);
        var row = await evidence
            .GetAll()
            .FirstOrDefaultAsync(
                stored =>
                    stored.EquityIssuerId == reading.EquityIssuerId
                    && stored.Cusip == key.Cusip
                    && stored.AccessionNumber == key.Accession,
                cancellationToken
            );
        row = Write(row, reading, key);
        await evidence.SaveChanges();
        return row;
    }

    /// <summary>
    /// Makes the readings all that is stored of a pair of issuer and number: rows of other filings go,
    /// whatever registrant they are about. No readings remove every row of the pair. Either all of it
    /// is stored or nothing.
    /// </summary>
    public async Task ReplaceForPair(
        Guid equityIssuerId,
        string cusip,
        string predecessorCik,
        IReadOnlyCollection<CusipReorgExchangeEvidence> readings,
        CancellationToken cancellationToken = default
    )
    {
        cusip = NormalizeCusip(cusip);
        predecessorCik = NormalizeCik(predecessorCik);
        if (
            equityIssuerId == Guid.Empty
            || cusip is not { Length: 9 }
            || string.IsNullOrEmpty(predecessorCik)
        )
            throw new DomainValidationException(
                "A pair names an issuer, a CUSIP and the earlier registrant."
            );
        // Everything is checked before a row is touched, and one save writes the rest.
        var next = new Dictionary<string, (CusipReorgExchangeEvidence Reading, Key Key)>(
            StringComparer.Ordinal
        );
        foreach (var reading in readings)
        {
            var key = Validate(reading);
            if (
                reading.EquityIssuerId != equityIssuerId
                || key.Cusip != cusip
                || key.PredecessorCik != predecessorCik
            )
                throw new DomainValidationException(
                    "Every reading names the issuer, the CUSIP and the registrant of its pair."
                );
            if (
                next.Values.Any(other =>
                    other.Key.OldClass != key.OldClass
                    || other.Key.LastSettledOn != key.LastSettledOn
                )
            )
                throw new DomainValidationException(
                    "The readings of a pair are made for one class and one last day."
                );
            if (!next.TryAdd(key.Accession, (reading, key)))
                throw new DomainValidationException("A pair has one reading for each filing.");
        }

        var stored = await evidence
            .GetAll()
            .Where(row => row.EquityIssuerId == equityIssuerId && row.Cusip == cusip)
            .ToDictionaryAsync(row => row.AccessionNumber, cancellationToken);
        evidence.Delete(stored.Values.Where(row => !next.ContainsKey(row.AccessionNumber)));
        foreach (var (accession, (reading, key)) in next)
            Write(stored.GetValueOrDefault(accession), reading, key);
        await evidence.SaveChanges();
    }

    private static Key Validate(CusipReorgExchangeEvidence reading)
    {
        var cusip = NormalizeCusip(reading.Cusip);
        var cik = NormalizeCik(reading.PredecessorCik);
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
        // Asked of every status: without it a contrary or unreadable filing could never count against
        // an approval.
        if (!CusipClassKey.TryRead(reading.OldClassKey, out _) || reading.LastSettledOn == default)
            throw new DomainValidationException(
                "A reading names the class and the last day the number had when it was made."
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
        return new Key(cusip, cik, accession, reading.OldClassKey, reading.LastSettledOn);
    }

    private CusipReorgExchangeEvidence Write(
        CusipReorgExchangeEvidence row,
        CusipReorgExchangeEvidence reading,
        Key key
    )
    {
        if (row == null)
            evidence.Add(
                row = new CusipReorgExchangeEvidence
                {
                    EquityIssuerId = reading.EquityIssuerId,
                    Cusip = key.Cusip,
                    AccessionNumber = key.Accession,
                }
            );
        row.PredecessorCik = key.PredecessorCik;
        row.OldClassKey = key.OldClass;
        row.LastSettledOn = key.LastSettledOn;
        row.Form = reading.Form.Trim();
        row.FiledDate = reading.FiledDate;
        row.Excerpt = reading.Excerpt;
        row.Parties = reading.Parties;
        row.ShareClasses = reading.ShareClasses;
        row.EffectiveDate = reading.EffectiveDate;
        row.Status = reading.Status;
        row.ReaderVersion = reading.ReaderVersion;
        row.ValidatedAt = reading.ValidatedAt;
        return row;
    }

    private static string NormalizeCusip(string cusip) => cusip?.Trim().ToUpperInvariant();

    private static string NormalizeCik(string cik) => cik?.Trim().TrimStart('0');

    private sealed record Key(
        string Cusip,
        string PredecessorCik,
        string Accession,
        string OldClass,
        DateOnly LastSettledOn
    );
}
