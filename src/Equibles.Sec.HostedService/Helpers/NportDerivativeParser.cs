using System.Globalization;
using System.Xml.Linq;
using Equibles.Sec.Data.Models;
using static Equibles.Sec.HostedService.Helpers.EdgarXmlSubmissionParser;

namespace Equibles.Sec.HostedService.Helpers;

/// <summary>
/// Reads a Form NPORT-P holding's <c>derivativeInfo</c> into <see cref="NportDerivative"/> rows.
/// The form's five contract layouts share their element names, so one reader serves them all and
/// a layout that omits an element leaves its column null.
/// </summary>
internal static class NportDerivativeParser
{
    private static readonly string[] DateFormats = ["yyyy-MM-dd"];

    /// <summary>
    /// The holding's rows in filing order, the contract first; empty when the holding is not a
    /// derivative.
    /// </summary>
    public static List<NportDerivative> Parse(XElement holding, int schedulePosition)
    {
        var rows = new List<NportDerivative>();
        var contract = El(holding, "derivativeInfo")?.Elements().FirstOrDefault();
        if (contract != null)
            AddDerivative(rows, contract, NportDerivativePart.Contract);

        for (var ordinal = 0; ordinal < rows.Count; ordinal++)
        {
            rows[ordinal].Ordinal = ordinal;
            rows[ordinal].SchedulePosition = schedulePosition;
        }

        return rows;
    }

    private static void AddDerivative(
        List<NportDerivative> rows,
        XElement contract,
        NportDerivativePart part
    )
    {
        var row = ReadContract(contract, part);
        rows.Add(row);

        var counterparties = Els(contract, "counterparties").ToList();
        ReadCounterparty(row, counterparties.FirstOrDefault());
        foreach (var counterparty in counterparties.Skip(1))
        {
            var further = new NportDerivative { Part = NportDerivativePart.Counterparty };
            ReadCounterparty(further, counterparty);
            rows.Add(further);
        }

        // Only an "OTH" contract lists its notionals, as attributes; every other kind states one.
        var notionals = Els(El(contract, "notionalAmts"), "notionalAmt").ToList();
        if (notionals.Count > 0)
            ReadListedNotional(row, notionals[0]);
        foreach (var notional in notionals.Skip(1))
        {
            var further = new NportDerivative { Part = NportDerivativePart.Notional };
            ReadListedNotional(further, notional);
            rows.Add(further);
        }

        ReadReference(rows, row, El(contract, "descRefInstrmnt"));
    }

    private static NportDerivative ReadContract(XElement contract, NportDerivativePart part)
    {
        var principal = Amount(Val(contract, "principalAmt"));
        var notional = Amount(Val(contract, "notionalAmt"));
        var currency = Text(Val(contract, "curCd"), 8);
        var receive = SwapLeg(contract, "RecDesc");
        var pay = SwapLeg(contract, "PmntDesc");
        var upfrontPayment = Amount(Val(contract, "upfrontPmnt"));
        var upfrontReceipt = Amount(Val(contract, "upfrontRcpt"));

        return new NportDerivative
        {
            Part = part,
            Category = Text(Attr(contract, "derivCat"), 8),
            Description = Text(Attr(contract, "othDesc"), 512),
            Title = Text(Val(El(contract, "derivAddlInfo"), "title"), 512),
            NotionalAmount = notional,
            NotionalCurrency = notional == null ? null : currency,
            PrincipalAmount = principal,
            PrincipalCurrency = principal == null ? null : currency,
            ShareCount = Amount(Val(contract, "shareNo")),
            PurchasedAmount = Amount(Val(contract, "amtCurPur")),
            PurchasedCurrency = Text(Val(contract, "curPur"), 8),
            SoldAmount = Amount(Val(contract, "amtCurSold")),
            SoldCurrency = Text(Val(contract, "curSold"), 8),
            ExpirationDate = ParseDate(
                Val(contract, "expDate")
                    ?? Val(contract, "expDt")
                    ?? Val(contract, "terminationDt")
                    ?? Val(contract, "settlementDt"),
                DateFormats
            ),
            StrikePrice = Amount(Val(contract, "exercisePrice")),
            StrikeCurrency = Text(Val(contract, "exercisePriceCurCd"), 8),
            PutOrCall = Text(Val(contract, "putOrCall"), 8),
            WrittenOrPurchased = Text(Val(contract, "writtenOrPur"), 16),
            PayoffProfile = Text(Val(contract, "payOffProf"), 16),
            ReceiveType = Text(Attr(receive, "fixedOrFloating"), 16),
            ReceiveFixedRate = Amount(Attr(receive, "fixedRt")),
            ReceiveFloatingIndex = Text(Attr(receive, "floatingRtIndex"), 256),
            ReceiveFloatingSpread = Amount(Attr(receive, "floatingRtSpread")),
            ReceiveAmount = LegAmount(receive),
            ReceiveCurrency = Text(Attr(receive, "curCd"), 8),
            ReceiveDescription = LegDescription(receive),
            PayType = Text(Attr(pay, "fixedOrFloating"), 16),
            PayFixedRate = Amount(Attr(pay, "fixedRt")),
            PayFloatingIndex = Text(Attr(pay, "floatingRtIndex"), 256),
            PayFloatingSpread = Amount(Attr(pay, "floatingRtSpread")),
            PayAmount = LegAmount(pay),
            PayCurrency = Text(Attr(pay, "curCd"), 8),
            PayDescription = LegDescription(pay),
            UpfrontPaymentAmount = upfrontPayment,
            UpfrontPaymentCurrency =
                upfrontPayment == null ? null : Text(Val(contract, "pmntCurCd"), 8),
            UpfrontReceiptAmount = upfrontReceipt,
            UpfrontReceiptCurrency =
                upfrontReceipt == null ? null : Text(Val(contract, "rcptCurCd"), 8),
            UnrealizedAppreciation = Amount(Val(contract, "unrealizedAppr")),
        };
    }

    private static void ReadCounterparty(NportDerivative row, XElement counterparty)
    {
        row.CounterpartyName = Text(Val(counterparty, "counterpartyName"), 512);
        row.CounterpartyLei = Text(Val(counterparty, "counterpartyLei"), 32);
    }

    private static void ReadListedNotional(NportDerivative row, XElement notional)
    {
        row.NotionalAmount = Amount(Attr(notional, "amt"));
        row.NotionalCurrency = Text(Attr(notional, "curCd"), 8);
    }

    // The form lets a contract refer to one of three things: an index or basket, another
    // instrument, or a derivative with a reference of its own.
    private static void ReadReference(
        List<NportDerivative> rows,
        NportDerivative row,
        XElement reference
    )
    {
        var basket = El(reference, "indexBasketInfo");
        if (basket != null)
        {
            row.ReferenceName = Text(Val(basket, "indexName"), 512);
            row.IndexIdentifier = Text(Val(basket, "indexIdentifier"), 256);
            row.ReferenceDescription = Text(Val(basket, "narrativeDesc"), 512);
            foreach (var component in Els(El(basket, "components"), "component"))
                AddComponent(rows, component);
        }

        var instrument = El(reference, "otherRefInst");
        if (instrument != null)
        {
            row.ReferenceName = Text(Val(instrument, "issuerName"), 512);
            row.ReferenceTitle = Text(Val(instrument, "issueTitle"), 512);
            ReadIdentifiers(rows, row, El(instrument, "identifiers"));
        }

        var nested = El(reference, "nestedDerivInfo")?.Elements().FirstOrDefault();
        if (nested != null)
            AddDerivative(rows, nested, NportDerivativePart.Underlying);
    }

    private static void AddComponent(List<NportDerivative> rows, XElement component)
    {
        var row = new NportDerivative
        {
            Part = NportDerivativePart.Component,
            ReferenceName = Text(Val(component, "othIndName"), 512),
            NotionalAmount = Amount(Val(component, "othIndNotAmt")),
            NotionalCurrency = Text(Val(component, "othIndCurCd"), 8),
            ComponentValue = Amount(Val(component, "othIndValue")),
            ComponentCurrency = Text(Val(component, "othIndIssCurCd"), 8),
        };
        rows.Add(row);
        ReadIdentifiers(rows, row, El(component, "identifiers"));
    }

    private static void ReadIdentifiers(
        List<NportDerivative> rows,
        NportDerivative row,
        XElement identifiers
    )
    {
        row.ReferenceCusip = Text(Attr(El(identifiers, "cusip"), "value"), 16);
        row.ReferenceIsin = Text(Attr(El(identifiers, "isin"), "value"), 32);
        row.ReferenceTicker = Text(Attr(El(identifiers, "ticker"), "value"), 64);

        var others = Els(identifiers, "other")
            .Select(other =>
                (
                    Value: Text(Attr(other, "value"), 256),
                    Description: Text(Attr(other, "otherDesc"), 256)
                )
            )
            .Where(other => other.Value != null)
            .ToList();
        if (others.Count > 0)
            ReadOtherIdentifier(row, others[0]);
        foreach (var other in others.Skip(1))
        {
            var further = new NportDerivative { Part = NportDerivativePart.Identifier };
            ReadOtherIdentifier(further, other);
            rows.Add(further);
        }
    }

    private static void ReadOtherIdentifier(
        NportDerivative row,
        (string Value, string Description) other
    )
    {
        row.ReferenceOtherIdentifier = other.Value;
        row.ReferenceOtherIdentifierDescription = other.Description;
    }

    private static XElement SwapLeg(XElement contract, string suffix) =>
        El(contract, "fixed" + suffix)
        ?? El(contract, "floating" + suffix)
        ?? El(contract, "other" + suffix);

    // Fixed legs attribute the payment as "amount"; floating legs, even received ones, as "pmntAmt".
    private static decimal? LegAmount(XElement leg) =>
        Amount(Attr(leg, "amount") ?? Attr(leg, "pmntAmt"));

    // A fixed or floating leg states its terms as attributes; only an "Other" leg is prose.
    private static string LegDescription(XElement leg) =>
        leg is { HasElements: false } ? Text(leg.Value, 512) : null;

    private static string Text(string value, int maxLength) => Truncate(Clean(value), maxLength);

    // "N/A" and the "XXXX" of a non-public item read as null, never as a zero amount.
    private static decimal? Amount(string value) =>
        decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var amount)
            ? amount
            : null;
}
