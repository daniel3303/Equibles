using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;

namespace Equibles.CorporateActions.BusinessLogic;

/// <summary>Writes the evidence of a refused payment, for the capture and for the review of stored payments.</summary>
internal static class CashDividendRefusals
{
    /// <summary>Keeps the source's latest statement of the day; false where it is the one already held. A repeated amount
    /// without its kinds, or a statement without a date, takes back nothing the source stated before.</summary>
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
        var repeated =
            refusal != null
            && refusal.AmountPerShare == dividend.AmountPerShare
            && refusal.Currency == dividend.Currency;
        var stated = CashDividendParts.Of(dividend);
        var parts = repeated
            ? CashDividendParts.Of(refusal).RestatedBy(stated, amountChanged: false)
            : stated;
        var recordDate = dividend.RecordDate ?? refusal?.RecordDate;
        var paymentDate = dividend.PaymentDate ?? refusal?.PaymentDate;
        if (
            repeated
            && refusal.RecordDate == recordDate
            && refusal.PaymentDate == paymentDate
            && CashDividendParts.Of(refusal) == parts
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
        refusal.RecordDate = recordDate;
        refusal.PaymentDate = paymentDate;
        (refusal.Kinds, refusal.ReturnOfCapitalPerShare, refusal.InKindPerShare) = parts;
        (refusal.PreviousCloseDate, refusal.PreviousClose) = previousClose;
        return true;
    }

    /// <summary>Keeps what a stored payment states as it leaves its row. A refusal its source already has that day is the
    /// later statement, so it stays.</summary>
    public static bool KeepStored(
        CashDividendRepository repository,
        List<CashDividendRefusal> held,
        Guid issuerId,
        Guid listingId,
        CashDividend row,
        (DateOnly Date, decimal Close) previousClose
    ) =>
        !held.Any(refusal => refusal.ExDate == row.ExDate && refusal.Source == row.Source)
        && Keep(repository, held, issuerId, listingId, AsCaptured(row), previousClose);

    /// <summary>What the other judged source stated of the row's payment: only the price feed and an external reference
    /// are judged, so the second amount of a row from one is the other's.</summary>
    public static CapturedDividend SecondStatement(CashDividend row, decimal second)
    {
        var stated = new CapturedDividend
        {
            ExDate = row.ExDate,
            AmountPerShare = second,
            Currency = row.Currency,
            Source =
                row.Source == CashDividendSource.ChartFeed
                    ? CashDividendSource.External
                    : CashDividendSource.ChartFeed,
        };
        if (DividendEvents.IsSameAmount(second, row.AmountPerShare))
            CashDividendCaptureManager.CompleteFrom(stated, AsCaptured(row));
        return stated;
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
            InKindPerShare = row.InKindPerShare,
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
