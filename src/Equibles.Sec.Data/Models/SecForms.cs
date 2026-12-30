using Equibles.CommonStocks.Data.Models;

namespace Equibles.Sec.Data.Models;

/// <summary>The kind of SEC form, for surfaces that group or describe forms.</summary>
public enum SecFormFamily
{
    Periodic,
    Current,
    Proxy,
    Registration,
    TenderOffer,
    BusinessCombination,
    LateFilingNotice,
    AnnualReportToHolders,
    Ownership,
    Offering,
    Fund,
    Transition,

    /// <summary>An issuer withdraws a class from its exchange or ends its registration or reporting.</summary>
    Deregistration,
}

/// <summary>An SEC form the platform recognizes. Its EDGAR form string is the type's display name.</summary>
public sealed record SecForm(
    DocumentType Type,
    SecFormFamily Family,
    DocumentType AmendmentOf = null,
    bool SyncedByDefault = true
)
{
    public string EdgarForm => Type.DisplayName;

    /// <summary>Ownership, offering and fund forms are parsed into their own datasets, never stored as documents.</summary>
    public bool IsDocument =>
        Family is not (SecFormFamily.Ownership or SecFormFamily.Offering or SecFormFamily.Fund);

    /// <summary>
    /// A filer with no listing yet (an IPO registrant) is followed for its registration statements only, so
    /// the lanes that read periodic, current and ownership filings never meet a company without a listing.
    /// </summary>
    public bool SyncsFor(EquityIssuer issuer) =>
        issuer.Presentation != null || Family == SecFormFamily.Registration;
}

/// <summary>
/// The one catalog of SEC forms: which document types are EDGAR forms, their family and amendment
/// lineage, and which ones the filing scraper syncs unless configured otherwise.
/// </summary>
public static class SecForms
{
    public static readonly IReadOnlyList<SecForm> All =
    [
        new(DocumentType.TenK, SecFormFamily.Periodic),
        new(DocumentType.TenKa, SecFormFamily.Periodic, DocumentType.TenK),
        new(DocumentType.TenQ, SecFormFamily.Periodic),
        new(DocumentType.TenQa, SecFormFamily.Periodic, DocumentType.TenQ),
        // A transition report names the source of a fact without establishing a regular
        // year or quarter. Company Facts carries it even when no document is requested.
        new(DocumentType.TenKT, SecFormFamily.Transition, SyncedByDefault: false),
        new(
            DocumentType.TenKTa,
            SecFormFamily.Transition,
            DocumentType.TenKT,
            SyncedByDefault: false
        ),
        new(DocumentType.TenQT, SecFormFamily.Transition, SyncedByDefault: false),
        new(
            DocumentType.TenQTa,
            SecFormFamily.Transition,
            DocumentType.TenQT,
            SyncedByDefault: false
        ),
        // Retired report forms, for a caller that asks for old filings by form. No filer makes them any more, so
        // syncing them would only add requests that find nothing.
        new(DocumentType.TenK405, SecFormFamily.Periodic, SyncedByDefault: false),
        new(
            DocumentType.TenK405a,
            SecFormFamily.Periodic,
            DocumentType.TenK405,
            SyncedByDefault: false
        ),
        new(DocumentType.TenKsb, SecFormFamily.Periodic, SyncedByDefault: false),
        new(
            DocumentType.TenKsba,
            SecFormFamily.Periodic,
            DocumentType.TenKsb,
            SyncedByDefault: false
        ),
        new(DocumentType.TenQsb, SecFormFamily.Periodic, SyncedByDefault: false),
        new(
            DocumentType.TenQsba,
            SecFormFamily.Periodic,
            DocumentType.TenQsb,
            SyncedByDefault: false
        ),
        new(DocumentType.TwentyF, SecFormFamily.Periodic),
        new(DocumentType.TwentyFa, SecFormFamily.Periodic, DocumentType.TwentyF),
        new(DocumentType.FortyF, SecFormFamily.Periodic),
        new(DocumentType.FortyFa, SecFormFamily.Periodic, DocumentType.FortyF),
        // A registered fund reports to its shareholders on N-CSR and N-CSRS where a company files 10-K and 10-Q.
        new(DocumentType.NCsr, SecFormFamily.Periodic),
        new(DocumentType.NCsrA, SecFormFamily.Periodic, DocumentType.NCsr),
        new(DocumentType.NCsrs, SecFormFamily.Periodic),
        new(DocumentType.NCsrsA, SecFormFamily.Periodic, DocumentType.NCsrs),
        new(DocumentType.EightK, SecFormFamily.Current),
        new(DocumentType.EightKa, SecFormFamily.Current, DocumentType.EightK),
        new(DocumentType.SixK, SecFormFamily.Current),
        new(DocumentType.SixKa, SecFormFamily.Current, DocumentType.SixK),
        new(DocumentType.Def14A, SecFormFamily.Proxy),
        new(DocumentType.Defa14A, SecFormFamily.Proxy),
        new(DocumentType.Defm14A, SecFormFamily.Proxy),
        new(DocumentType.Defr14A, SecFormFamily.Proxy),
        new(DocumentType.Pre14A, SecFormFamily.Proxy),
        new(DocumentType.Prem14A, SecFormFamily.Proxy),
        new(DocumentType.SOne, SecFormFamily.Registration),
        new(DocumentType.SOneA, SecFormFamily.Registration, DocumentType.SOne),
        new(DocumentType.SThree, SecFormFamily.Registration),
        new(DocumentType.SThreeA, SecFormFamily.Registration, DocumentType.SThree),
        // A well-known seasoned issuer's automatic shelf, effective on filing; its amendments are POSASR.
        new(DocumentType.SThreeAsr, SecFormFamily.Registration),
        new(DocumentType.SFour, SecFormFamily.Registration),
        new(DocumentType.SFourA, SecFormFamily.Registration, DocumentType.SFour),
        new(DocumentType.FOne, SecFormFamily.Registration),
        new(DocumentType.FOneA, SecFormFamily.Registration, DocumentType.FOne),
        new(DocumentType.FThree, SecFormFamily.Registration),
        new(DocumentType.FThreeA, SecFormFamily.Registration, DocumentType.FThree),
        new(DocumentType.FThreeAsr, SecFormFamily.Registration),
        new(DocumentType.FFour, SecFormFamily.Registration),
        new(DocumentType.FFourA, SecFormFamily.Registration, DocumentType.FFour),
        // The final prospectus of a priced offering (Rule 424(b)(4)): an IPO's price, share count and underwriters.
        new(DocumentType.FinalProspectus, SecFormFamily.Registration),
        new(DocumentType.TenderOfferThirdParty, SecFormFamily.TenderOffer),
        new(
            DocumentType.TenderOfferThirdPartyA,
            SecFormFamily.TenderOffer,
            DocumentType.TenderOfferThirdParty
        ),
        new(DocumentType.TenderOfferIssuer, SecFormFamily.TenderOffer),
        new(
            DocumentType.TenderOfferIssuerA,
            SecFormFamily.TenderOffer,
            DocumentType.TenderOfferIssuer
        ),
        new(DocumentType.TenderOfferCommunication, SecFormFamily.TenderOffer),
        new(DocumentType.TenderOfferResponse, SecFormFamily.TenderOffer),
        new(
            DocumentType.TenderOfferResponseA,
            SecFormFamily.TenderOffer,
            DocumentType.TenderOfferResponse
        ),
        new(DocumentType.BusinessCombinationCommunication, SecFormFamily.BusinessCombination),
        new(DocumentType.LateTenK, SecFormFamily.LateFilingNotice),
        new(DocumentType.LateTenQ, SecFormFamily.LateFilingNotice),
        new(DocumentType.LateTwentyF, SecFormFamily.LateFilingNotice),
        // An ARS is a PDF; the scraper stores it as the reader's original beside its extracted text.
        new(DocumentType.AnnualReportToHolders, SecFormFamily.AnnualReportToHolders),
        // Read only where configuration asks for them, to complete a departed company's history.
        new(DocumentType.Form25, SecFormFamily.Deregistration, SyncedByDefault: false),
        new(
            DocumentType.Form25A,
            SecFormFamily.Deregistration,
            DocumentType.Form25,
            SyncedByDefault: false
        ),
        new(DocumentType.Form15Section12B, SecFormFamily.Deregistration, SyncedByDefault: false),
        new(
            DocumentType.Form15Section12Ba,
            SecFormFamily.Deregistration,
            DocumentType.Form15Section12B,
            SyncedByDefault: false
        ),
        new(DocumentType.Form15Section12G, SecFormFamily.Deregistration, SyncedByDefault: false),
        new(
            DocumentType.Form15Section12Ga,
            SecFormFamily.Deregistration,
            DocumentType.Form15Section12G,
            SyncedByDefault: false
        ),
        new(DocumentType.Form15Section15D, SecFormFamily.Deregistration, SyncedByDefault: false),
        new(
            DocumentType.Form15Section15Da,
            SecFormFamily.Deregistration,
            DocumentType.Form15Section15D,
            SyncedByDefault: false
        ),
        new(DocumentType.FormThree, SecFormFamily.Ownership),
        new(DocumentType.FormThreeA, SecFormFamily.Ownership, DocumentType.FormThree),
        new(DocumentType.FormFour, SecFormFamily.Ownership),
        new(DocumentType.FormFourA, SecFormFamily.Ownership, DocumentType.FormFour),
        new(DocumentType.FormFive, SecFormFamily.Ownership),
        new(DocumentType.FormFiveA, SecFormFamily.Ownership, DocumentType.FormFive),
        new(DocumentType.Form144, SecFormFamily.Ownership),
        new(DocumentType.FormD, SecFormFamily.Offering),
        new(DocumentType.FormDa, SecFormFamily.Offering, DocumentType.FormD),
        // Read market-wide from the daily index into crowdfunding notices, never through an issuer's feed.
        new(DocumentType.FormC, SecFormFamily.Offering, SyncedByDefault: false),
        new(
            DocumentType.FormCa,
            SecFormFamily.Offering,
            DocumentType.FormC,
            SyncedByDefault: false
        ),
        new(DocumentType.FormCu, SecFormFamily.Offering, SyncedByDefault: false),
        new(
            DocumentType.FormCuA,
            SecFormFamily.Offering,
            DocumentType.FormCu,
            SyncedByDefault: false
        ),
        new(DocumentType.FormCar, SecFormFamily.Offering, SyncedByDefault: false),
        new(
            DocumentType.FormCarA,
            SecFormFamily.Offering,
            DocumentType.FormCar,
            SyncedByDefault: false
        ),
        new(DocumentType.FormCtr, SecFormFamily.Offering, SyncedByDefault: false),
        new(DocumentType.FormCw, SecFormFamily.Offering, SyncedByDefault: false),
        new(DocumentType.NCen, SecFormFamily.Fund),
        new(DocumentType.NCenA, SecFormFamily.Fund, DocumentType.NCen),
        new(DocumentType.NportP, SecFormFamily.Fund),
        new(DocumentType.NportPa, SecFormFamily.Fund, DocumentType.NportP),
    ];

    private static readonly Dictionary<DocumentType, SecForm> ByType = All.ToDictionary(f =>
        f.Type
    );

    /// <summary>The catalog entry for a document type, or null when the type is not an SEC form.</summary>
    public static SecForm Find(DocumentType type) =>
        type == null ? null : ByType.GetValueOrDefault(type);

    public static bool IsEdgar(DocumentType type) => Find(type) != null;

    /// <summary>The catalog entry for an EDGAR form string, or null for a form the platform does not recognize.</summary>
    public static SecForm ForEdgarForm(string edgarForm) =>
        Find(DocumentType.FromDisplayName(edgarForm));

    /// <summary>The document types the filing scraper syncs unless configuration overrides the list.</summary>
    public static IEnumerable<DocumentType> SyncedByDefault =>
        All.Where(f => f.SyncedByDefault).Select(f => f.Type);
}
