using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;

namespace Equibles.CorporateActions.BusinessLogic;

/// <summary>Writes the evidence of a refused payment, for the capture and for the review of stored payments.</summary>
internal static class CashDividendRefusals
{
    /// <summary>Keeps the source's latest statement of the day; false where it is the one already held.</summary>
    public static bool Keep(
        CashDividendRepository repository,
        List<CashDividendRefusal> held,
        Guid issuerId,
        Guid listingId,
        CapturedDividend dividend,
        (DateOnly Date, decimal Close) previousClose
    )
    {
        var refusal = held.SingleOrDefault(row =>
            row.ExDate == dividend.ExDate && row.Source == dividend.Source
        );
        if (
            refusal != null
            && refusal.AmountPerShare == dividend.AmountPerShare
            && refusal.Currency == dividend.Currency
            && refusal.RecordDate == dividend.RecordDate
            && refusal.PaymentDate == dividend.PaymentDate
        )
            return false;
        if (refusal == null)
        {
            refusal = new CashDividendRefusal
            {
                EquityIssuerId = issuerId,
                EquityListingId = listingId,
                ExDate = dividend.ExDate,
                Source = dividend.Source,
                Reason = CashDividendRefusalReason.NotBelowPreviousClose,
            };
            held.Add(refusal);
            repository.AddRefusal(refusal);
        }
        refusal.AmountPerShare = dividend.AmountPerShare;
        refusal.Currency = dividend.Currency;
        refusal.RecordDate = dividend.RecordDate;
        refusal.PaymentDate = dividend.PaymentDate;
        refusal.Kinds = dividend.Kinds;
        refusal.ReturnOfCapitalPerShare = dividend.ReturnOfCapitalPerShare;
        refusal.InKindPerShare = dividend.InKindPerShare;
        (refusal.PreviousCloseDate, refusal.PreviousClose) = previousClose;
        return true;
    }

    public static CapturedDividend AsCaptured(CashDividend row) =>
        new()
        {
            ExDate = row.ExDate,
            AmountPerShare = row.AmountPerShare,
            Currency = row.Currency,
            RecordDate = row.RecordDate,
            PaymentDate = row.PaymentDate,
            Source = row.Source,
            Kinds = row.Kinds,
            ReturnOfCapitalPerShare = row.ReturnOfCapitalPerShare,
            // A capture states the form of payment only with the kinds.
            InKindPerShare = row.Kinds == CashDividendKinds.None ? null : row.InKindPerShare,
        };

    public static CapturedDividend AsCaptured(CashDividendRefusal row) =>
        new()
        {
            ExDate = row.ExDate,
            AmountPerShare = row.AmountPerShare,
            Currency = row.Currency,
            RecordDate = row.RecordDate,
            PaymentDate = row.PaymentDate,
            Source = row.Source,
            Kinds = row.Kinds,
            ReturnOfCapitalPerShare = row.ReturnOfCapitalPerShare,
            InKindPerShare = row.InKindPerShare,
        };
}
