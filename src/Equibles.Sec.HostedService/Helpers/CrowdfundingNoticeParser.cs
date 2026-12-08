using System.Globalization;
using System.Xml.Linq;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.Data.Models;
using static Equibles.Sec.HostedService.Helpers.EdgarXmlSubmissionParser;

namespace Equibles.Sec.HostedService.Helpers;

/// <summary>
/// Reads a Regulation Crowdfunding notice's primary XML (Form C and its follow-ups, root
/// <c>edgarSubmission</c> in the <c>formc</c> namespace) into a <see cref="CrowdfundingOffering"/>.
/// Every form shares one schema and leaves out the sections it does not report: a C-AR has no
/// offering terms, a C-TR no financials, a C-W little beyond the issuer's name.
/// </summary>
internal static class CrowdfundingNoticeParser
{
    // Form C writes dates as MM-dd-yyyy; accept the ISO and slash spellings defensively.
    private static readonly string[] DateFormats =
    [
        "MM-dd-yyyy",
        "M-d-yyyy",
        "yyyy-MM-dd",
        "MM/dd/yyyy",
        "M/d/yyyy",
    ];

    private const string OtherCategory = "Other";

    /// <summary>Every Regulation Crowdfunding form the platform reads.</summary>
    internal static readonly IReadOnlySet<DocumentType> Forms = new HashSet<DocumentType>
    {
        DocumentType.FormC,
        DocumentType.FormCa,
        DocumentType.FormCu,
        DocumentType.FormCar,
        DocumentType.FormCarA,
        DocumentType.FormCtr,
        DocumentType.FormCw,
    };

    /// <summary>
    /// The notice, or null when the XML has no form data. <paramref name="headerFileNumber"/> is the
    /// SEC header's file number, which an original Form C states nowhere in its XML.
    /// </summary>
    internal static CrowdfundingOffering Parse(
        XElement root,
        DocumentType formType,
        FilingData filing,
        string headerFileNumber
    )
    {
        var formData = El(root, "formData");
        if (formData == null)
            return null;

        var filerInfo = El(El(root, "headerData"), "filerInfo");
        var filer = El(filerInfo, "filer");
        var issuerInformation = El(formData, "issuerInformation");
        var issuerInfo = El(issuerInformation, "issuerInfo");
        var legalStatus = El(issuerInfo, "legalStatus");
        var address = El(issuerInfo, "issuerAddress");
        var offering = El(formData, "offeringInformation");
        var disclosures = El(formData, "annualReportDisclosureRequirements");

        var securityType = Clean(Val(offering, "securityOfferedType"));
        var notice = new CrowdfundingOffering
        {
            AccessionNumber = filing.AccessionNumber,
            FormType = formType,
            FilingDate = filing.FilingDate,
            FileNumber = headerFileNumber ?? FileNumberOrNull(Val(filer, "fileNumber")),
            FilerCik =
                CikNormalizer.Canonicalize(Val(El(filer, "filerCredentials"), "filerCik"))
                ?? CikNormalizer.Canonicalize(filing.Cik),
            IssuerName = Truncate(Clean(Val(issuerInfo, "nameOfIssuer")), 512),
            LegalForm = Truncate(
                OtherOrCategory(
                    Clean(Val(legalStatus, "legalStatusForm")),
                    Clean(Val(legalStatus, "legalStatusOtherDesc"))
                ),
                256
            ),
            Jurisdiction = Truncate(Clean(Val(legalStatus, "jurisdictionOrganization")), 64),
            DateOrganized = ParseDate(Val(legalStatus, "dateIncorporation")),
            City = Truncate(Clean(Val(address, "city")), 128),
            StateOrCountry = Truncate(Clean(Val(address, "stateOrCountry")), 64),
            Website = Truncate(Clean(Val(issuerInfo, "issuerWebsite")), 512),
            IntermediaryName = Truncate(Clean(Val(issuerInformation, "companyName")), 512),
            IntermediaryCik = CikNormalizer.Canonicalize(Val(issuerInformation, "commissionCik")),
            SecurityType = Truncate(securityType, 128),
            SecurityDescription = Truncate(Clean(Val(offering, "securityOfferedOtherDesc")), 512),
            SecuritiesOffered = ParseDecimal(Val(offering, "noOfSecurityOffered")),
            Price = ParseDecimal(Val(offering, "price")),
            TargetAmount = ParseDecimal(Val(offering, "offeringAmount")),
            MaximumAmount = ParseDecimal(Val(offering, "maximumOfferingAmount")),
            OversubscriptionAccepted = ParseYesNo(Val(offering, "overSubscriptionAccepted")),
            OversubscriptionAllocation = Truncate(
                OtherOrCategory(
                    Clean(Val(offering, "overSubscriptionAllocationType")),
                    Clean(Val(offering, "descOverSubscription"))
                ),
                512
            ),
            Deadline = ParseDate(Val(offering, "deadlineDate")),
            EmployeeCount = ParseCount(Val(disclosures, "currentEmployees")),
            ProgressUpdate = Truncate(Clean(Val(issuerInformation, "progressUpdate")), 4000),
            ReportPeriodEnd = ParseDate(Val(filerInfo, "period")),
            MostRecentFiscalYear = ParseFinancials(disclosures, "MostRecentFiscalYear"),
            PriorFiscalYear = ParseFinancials(disclosures, "PriorFiscalYear"),
        };

        // A notice with no file number has no chain to join, so it stands as its own latest notice.
        notice.IsLatestNotice = notice.FileNumber == null && StatesOfferingTerms(formType);
        return notice;
    }

    /// <summary>The forms whose notice states the offering's terms; the rest only report on it.</summary>
    internal static bool StatesOfferingTerms(DocumentType formType) =>
        formType == DocumentType.FormC
        || formType == DocumentType.FormCa
        || formType == DocumentType.FormCu;

    private static CrowdfundingFinancials ParseFinancials(
        XElement disclosures,
        string yearSuffix
    ) =>
        new()
        {
            TotalAssets = ParseDecimal(Val(disclosures, "totalAsset" + yearSuffix)),
            Cash = ParseDecimal(Val(disclosures, "cashEqui" + yearSuffix)),
            AccountsReceivable = ParseDecimal(Val(disclosures, "actReceived" + yearSuffix)),
            ShortTermDebt = ParseDecimal(Val(disclosures, "shortTermDebt" + yearSuffix)),
            LongTermDebt = ParseDecimal(Val(disclosures, "longTermDebt" + yearSuffix)),
            Revenue = ParseDecimal(Val(disclosures, "revenue" + yearSuffix)),
            CostOfGoodsSold = ParseDecimal(Val(disclosures, "costGoodsSold" + yearSuffix)),
            TaxesPaid = ParseDecimal(Val(disclosures, "taxPaid" + yearSuffix)),
            NetIncome = ParseDecimal(Val(disclosures, "netIncome" + yearSuffix)),
        };

    // A filer picking "Other" describes the choice in a companion field; that description is the value.
    private static string OtherOrCategory(string category, string otherDescription) =>
        string.Equals(category, OtherCategory, StringComparison.OrdinalIgnoreCase)
        && otherDescription != null
            ? otherDescription
            : category;

    internal static DateOnly? ParseDate(string value) =>
        EdgarXmlSubmissionParser.ParseDate(value, DateFormats);

    internal static decimal? ParseDecimal(string value)
    {
        var cleaned = Clean(value)?.Replace("$", string.Empty).Replace(",", string.Empty).Trim();
        return decimal.TryParse(
            cleaned,
            NumberStyles.Number,
            CultureInfo.InvariantCulture,
            out var parsed
        )
            ? parsed
            : null;
    }

    // Employee counts arrive as decimals ("4.00"); a value outside an int's range is a typo.
    internal static int? ParseCount(string value) =>
        ParseDecimal(value) is { } count && count >= 0 && count <= int.MaxValue
            ? (int)Math.Round(count)
            : null;

    private static bool? ParseYesNo(string value) =>
        Clean(value)?.ToUpperInvariant() switch
        {
            "Y" or "YES" or "TRUE" => true,
            "N" or "NO" or "FALSE" => false,
            _ => null,
        };

    private static string FileNumberOrNull(string value) =>
        value is { Length: > 0 and <= 20 } ? value : null;
}
