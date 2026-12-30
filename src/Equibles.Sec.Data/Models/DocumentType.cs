using System.Collections.Concurrent;
using System.ComponentModel;

namespace Equibles.Sec.Data.Models;

[TypeConverter(typeof(DocumentTypeConverter))]
public sealed class DocumentType
{
    public string Value { get; }
    public string DisplayName { get; }

    /// <summary>
    /// When true, documents of this type are excluded from unfiltered document listings
    /// (filings lists and filing-type pickers) — they still surface through search and can
    /// be listed by requesting the type explicitly. Meant for registered types that are not
    /// SEC filings (e.g. investor-relations news), which would otherwise crowd real filings
    /// out of "recent documents" lists. Defaults to false, so registering a type without
    /// setting it changes nothing.
    /// </summary>
    public bool HiddenFromFilingLists { get; }

    /// <summary>
    /// When true, the source states no publication date, and <see cref="Document.ReportingDate"/> holds
    /// the day the file was first stored instead. Such a document is never dated "filed" or "published",
    /// and it is no new filing on that day. A host that registers such a type hides it from every query
    /// with the <see cref="Document.FirstSeenFilter"/> query filter, so only a reader that asks for these
    /// documents by name, and therefore labels them, receives one.
    /// </summary>
    public bool DatedByFirstSeen { get; }

    public DocumentType(
        string value,
        string displayName = null,
        bool hiddenFromFilingLists = false,
        bool datedByFirstSeen = false
    )
    {
        Value = value;
        DisplayName = displayName ?? value;
        HiddenFromFilingLists = hiddenFromFilingLists;
        DatedByFirstSeen = datedByFirstSeen;
    }

    public static readonly DocumentType TenK = new("TenK", "10-K");
    public static readonly DocumentType TenQ = new("TenQ", "10-Q");
    public static readonly DocumentType EightK = new("EightK", "8-K");
    public static readonly DocumentType TenKa = new("TenKa", "10-K/A");
    public static readonly DocumentType TenQa = new("TenQa", "10-Q/A");
    public static readonly DocumentType TenKT = new("TenKT", "10-KT");
    public static readonly DocumentType TenKTa = new("TenKTa", "10-KT/A");
    public static readonly DocumentType TenQT = new("TenQT", "10-QT");
    public static readonly DocumentType TenQTa = new("TenQTa", "10-QT/A");

    // Report forms EDGAR no longer accepts: the annual report whose cover ticked the Item 405 box (until 2003)
    // and the small business issuer's annual and quarterly reports (until 2009).
    public static readonly DocumentType TenK405 = new("TenK405", "10-K405");
    public static readonly DocumentType TenK405a = new("TenK405a", "10-K405/A");
    public static readonly DocumentType TenKsb = new("TenKsb", "10-KSB");
    public static readonly DocumentType TenKsba = new("TenKsba", "10-KSB/A");
    public static readonly DocumentType TenQsb = new("TenQsb", "10-QSB");
    public static readonly DocumentType TenQsba = new("TenQsba", "10-QSB/A");

    public static readonly DocumentType EightKa = new("EightKa", "8-K/A");
    public static readonly DocumentType TwentyF = new("TwentyF", "20-F");
    public static readonly DocumentType SixK = new("SixK", "6-K");
    public static readonly DocumentType FortyF = new("FortyF", "40-F");
    public static readonly DocumentType TwentyFa = new("TwentyFa", "20-F/A");
    public static readonly DocumentType SixKa = new("SixKa", "6-K/A");
    public static readonly DocumentType FortyFa = new("FortyFa", "40-F/A");
    public static readonly DocumentType FormFour = new("FormFour", "4");
    public static readonly DocumentType FormThree = new("FormThree", "3");
    public static readonly DocumentType FormFive = new("FormFive", "5");
    public static readonly DocumentType FormFourA = new("FormFourA", "4/A");
    public static readonly DocumentType FormThreeA = new("FormThreeA", "3/A");
    public static readonly DocumentType FormFiveA = new("FormFiveA", "5/A");
    public static readonly DocumentType Form144 = new("Form144", "144");
    public static readonly DocumentType FormD = new("FormD", "D");
    public static readonly DocumentType FormDa = new("FormDa", "D/A");

    // Regulation Crowdfunding notices: the offering statement (C), its progress updates (C-U), the
    // issuer's annual reports (C-AR), its termination of reporting (C-TR) and a withdrawal (C-W).
    public static readonly DocumentType FormC = new("FormC", "C");
    public static readonly DocumentType FormCa = new("FormCa", "C/A");
    public static readonly DocumentType FormCu = new("FormCu", "C-U");
    public static readonly DocumentType FormCuA = new("FormCuA", "C-U/A");
    public static readonly DocumentType FormCar = new("FormCar", "C-AR");
    public static readonly DocumentType FormCarA = new("FormCarA", "C-AR/A");
    public static readonly DocumentType FormCtr = new("FormCtr", "C-TR");
    public static readonly DocumentType FormCw = new("FormCw", "C-W");
    public static readonly DocumentType NCen = new("NCen", "N-CEN");
    public static readonly DocumentType NCenA = new("NCenA", "N-CEN/A");
    public static readonly DocumentType NportP = new("NportP", "NPORT-P");
    public static readonly DocumentType NportPa = new("NportPa", "NPORT-P/A");

    // A registered fund's certified shareholder report: annual (N-CSR) and semi-annual (N-CSRS).
    public static readonly DocumentType NCsr = new("NCsr", "N-CSR");
    public static readonly DocumentType NCsrA = new("NCsrA", "N-CSR/A");
    public static readonly DocumentType NCsrs = new("NCsrs", "N-CSRS");
    public static readonly DocumentType NCsrsA = new("NCsrsA", "N-CSRS/A");
    public static readonly DocumentType Def14A = new("Def14A", "DEF 14A");
    public static readonly DocumentType Defa14A = new("Defa14A", "DEFA14A");
    public static readonly DocumentType Defm14A = new("Defm14A", "DEFM14A");
    public static readonly DocumentType Defr14A = new("Defr14A", "DEFR14A");
    public static readonly DocumentType Pre14A = new("Pre14A", "PRE 14A");
    public static readonly DocumentType Prem14A = new("Prem14A", "PREM14A");
    public static readonly DocumentType SOne = new("SOne", "S-1");
    public static readonly DocumentType SOneA = new("SOneA", "S-1/A");
    public static readonly DocumentType SThree = new("SThree", "S-3");
    public static readonly DocumentType SThreeA = new("SThreeA", "S-3/A");
    public static readonly DocumentType SThreeAsr = new("SThreeAsr", "S-3ASR");
    public static readonly DocumentType SFour = new("SFour", "S-4");
    public static readonly DocumentType SFourA = new("SFourA", "S-4/A");
    public static readonly DocumentType FOne = new("FOne", "F-1");
    public static readonly DocumentType FOneA = new("FOneA", "F-1/A");
    public static readonly DocumentType FThree = new("FThree", "F-3");
    public static readonly DocumentType FThreeA = new("FThreeA", "F-3/A");
    public static readonly DocumentType FThreeAsr = new("FThreeAsr", "F-3ASR");
    public static readonly DocumentType FFour = new("FFour", "F-4");
    public static readonly DocumentType FFourA = new("FFourA", "F-4/A");
    public static readonly DocumentType FinalProspectus = new("FinalProspectus", "424B4");
    public static readonly DocumentType TenderOfferThirdParty = new(
        "TenderOfferThirdParty",
        "SC TO-T"
    );
    public static readonly DocumentType TenderOfferThirdPartyA = new(
        "TenderOfferThirdPartyA",
        "SC TO-T/A"
    );
    public static readonly DocumentType TenderOfferIssuer = new("TenderOfferIssuer", "SC TO-I");
    public static readonly DocumentType TenderOfferIssuerA = new("TenderOfferIssuerA", "SC TO-I/A");
    public static readonly DocumentType TenderOfferCommunication = new(
        "TenderOfferCommunication",
        "SC TO-C"
    );
    public static readonly DocumentType TenderOfferResponse = new("TenderOfferResponse", "SC 14D9");
    public static readonly DocumentType TenderOfferResponseA = new(
        "TenderOfferResponseA",
        "SC 14D9/A"
    );

    // A Rule 425 communication about a business combination: a merger party's announcement, presentation, call
    // transcript or letter filed while the deal is pending.
    public static readonly DocumentType BusinessCombinationCommunication = new(
        "BusinessCombinationCommunication",
        "425"
    );
    public static readonly DocumentType LateTenK = new("LateTenK", "NT 10-K");
    public static readonly DocumentType LateTenQ = new("LateTenQ", "NT 10-Q");
    public static readonly DocumentType LateTwentyF = new("LateTwentyF", "NT 20-F");
    public static readonly DocumentType AnnualReportToHolders = new("AnnualReportToHolders", "ARS");

    // An issuer's own notice that it withdraws a class of securities from an exchange (25) or ends its
    // registration under Section 12(b) or 12(g) or its reporting duty under Section 15(d) (Form 15). An
    // exchange's removal is another form, 25-NSE, filed by the exchange about the issuer: it is no type
    // here, so it is never stored as a filing of the issuer.
    public static readonly DocumentType Form25 = new("Form25", "25");
    public static readonly DocumentType Form25A = new("Form25A", "25/A");
    public static readonly DocumentType Form15Section12B = new("Form15Section12B", "15-12B");
    public static readonly DocumentType Form15Section12Ba = new("Form15Section12Ba", "15-12B/A");
    public static readonly DocumentType Form15Section12G = new("Form15Section12G", "15-12G");
    public static readonly DocumentType Form15Section12Ga = new("Form15Section12Ga", "15-12G/A");
    public static readonly DocumentType Form15Section15D = new("Form15Section15D", "15-15D");
    public static readonly DocumentType Form15Section15Da = new("Form15Section15Da", "15-15D/A");

    // The annual financial report a European issuer files under the ESEF regulation. It is not an SEC filing,
    // so it stays out of unfiltered filing lists the way registered non-filing types do.
    public static readonly DocumentType EsefAnnualReport = new(
        "EsefAnnualReport",
        "ESEF Annual Report",
        hiddenFromFilingLists: true
    );

    // ESEF identifies a reporting format, not an annual reporting period.
    public static readonly DocumentType EsefReport = new(
        "EsefReport",
        "ESEF Report",
        hiddenFromFilingLists: true
    );

    /// <summary>Every type <see cref="IsEsef"/> accepts, for a query to name.</summary>
    public static readonly IReadOnlyList<DocumentType> Esef = [EsefAnnualReport, EsefReport];

    public bool IsEsef() => Esef.Contains(this);

    public static readonly DocumentType Other = new("Other", "Other");

    // Every built-in type; commercial modules add theirs through Register.
    private static readonly DocumentType[] BuiltIn =
    [
        TenK,
        TenQ,
        EightK,
        TenKa,
        TenQa,
        TenKT,
        TenKTa,
        TenQT,
        TenQTa,
        TenK405,
        TenK405a,
        TenKsb,
        TenKsba,
        TenQsb,
        TenQsba,
        EightKa,
        TwentyF,
        SixK,
        FortyF,
        TwentyFa,
        SixKa,
        FortyFa,
        FormFour,
        FormThree,
        FormFive,
        FormFourA,
        FormThreeA,
        FormFiveA,
        Form144,
        FormD,
        FormDa,
        FormC,
        FormCa,
        FormCu,
        FormCuA,
        FormCar,
        FormCarA,
        FormCtr,
        FormCw,
        NCen,
        NCenA,
        NportP,
        NportPa,
        NCsr,
        NCsrA,
        NCsrs,
        NCsrsA,
        Def14A,
        Defa14A,
        Defm14A,
        Defr14A,
        Pre14A,
        Prem14A,
        SOne,
        SOneA,
        SThree,
        SThreeA,
        SThreeAsr,
        SFour,
        SFourA,
        FOne,
        FOneA,
        FThree,
        FThreeA,
        FThreeAsr,
        FFour,
        FFourA,
        FinalProspectus,
        TenderOfferThirdParty,
        TenderOfferThirdPartyA,
        TenderOfferIssuer,
        TenderOfferIssuerA,
        TenderOfferCommunication,
        TenderOfferResponse,
        TenderOfferResponseA,
        BusinessCombinationCommunication,
        LateTenK,
        LateTenQ,
        LateTwentyF,
        AnnualReportToHolders,
        Form25,
        Form25A,
        Form15Section12B,
        Form15Section12Ba,
        Form15Section12G,
        Form15Section12Ga,
        Form15Section15D,
        Form15Section15Da,
        EsefAnnualReport,
        EsefReport,
        Other,
    ];

    private static readonly ConcurrentDictionary<string, DocumentType> AllByValue = new(
        BuiltIn.Select(t => KeyValuePair.Create(t.Value, t)),
        StringComparer.OrdinalIgnoreCase
    );

    private static readonly ConcurrentDictionary<string, DocumentType> AllByDisplayName = new(
        BuiltIn.Select(t => KeyValuePair.Create(t.DisplayName, t)),
        StringComparer.OrdinalIgnoreCase
    );

    public static DocumentType FromValue(string value)
    {
        // The OrdinalIgnoreCase comparer's GetHashCode throws on null, so a
        // null lookup key must short-circuit. FromValue is a lookup that
        // returns null on no match — the EF value converter relies on this
        // for NULL columns (DocumentType.FromValue(v) ?? new DocumentType(v)).
        if (value == null)
        {
            return null;
        }

        return AllByValue.GetValueOrDefault(value);
    }

    public static DocumentType FromDisplayName(string displayName)
    {
        if (displayName == null)
        {
            return null;
        }

        return AllByDisplayName.GetValueOrDefault(displayName);
    }

    public static IEnumerable<DocumentType> GetAll() => AllByValue.Values;

    public static void Register(DocumentType type)
    {
        AllByValue.TryAdd(type.Value, type);
        AllByDisplayName.TryAdd(type.DisplayName, type);
    }

    public override string ToString() => DisplayName;

    public override bool Equals(object obj) => obj is DocumentType other && Value == other.Value;

    public override int GetHashCode() => Value.GetHashCode();

    public static bool operator ==(DocumentType left, DocumentType right) => Equals(left, right);

    public static bool operator !=(DocumentType left, DocumentType right) => !Equals(left, right);
}
