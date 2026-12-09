using System.Globalization;
using System.Xml.Linq;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using static Equibles.Sec.HostedService.Helpers.EdgarXmlSubmissionParser;

namespace Equibles.Sec.HostedService.Helpers;

/// <summary>
/// Reads a Form C family primary document (<c>primary_doc.xml</c>, root <c>edgarSubmission</c> in the
/// <c>formc</c> namespace) into a <see cref="CrowdfundingOffering"/>. Elements are navigated by local
/// name. The file number comes from the submission header, because an original C states none: EDGAR
/// assigns it on filing.
/// </summary>
internal static class CrowdfundingNoticeParser
{
    // Form C writes dates as MM-dd-yyyy; ISO is accepted defensively.
    private static readonly string[] DateFormats = ["MM-dd-yyyy", "M-d-yyyy", "yyyy-MM-dd"];

    /// <summary>
    /// The notice <paramref name="root"/> states, or null when it is no Form C submission or names a
    /// form outside the family. <paramref name="indexForm"/> is the daily index's form string, used
    /// only when the document omits its submission type.
    /// </summary>
    internal static CrowdfundingOffering Parse(
        XElement root,
        SecSubmissionFilers header,
        string accessionNumber,
        string indexCik,
        string indexForm,
        DateOnly indexDate
    )
    {
        if (root == null || root.Name.LocalName != "edgarSubmission")
            return null;

        var headerData = El(root, "headerData");
        var formType = DocumentType.FromDisplayName(Val(headerData, "submissionType") ?? indexForm);
        if (formType == null || !CrowdfundingOfferingRepository.AllForms.Contains(formType))
            return null;

        var filerInfo = El(headerData, "filerInfo");
        var filerCik =
            CrowdfundingOfferingRepository.PaddedCik(
                Val(El(El(filerInfo, "filer"), "filerCredentials"), "filerCik")
            ) ?? CrowdfundingOfferingRepository.PaddedCik(indexCik);

        var formData = El(root, "formData");
        var issuerInformation = El(formData, "issuerInformation");
        var issuerInfo = El(issuerInformation, "issuerInfo");
        var legalStatus = El(issuerInfo, "legalStatus");
        var address = El(issuerInfo, "issuerAddress");
        var offering = El(formData, "offeringInformation");
        var financials = El(formData, "annualReportDisclosureRequirements");

        var legalForm = Clean(Val(legalStatus, "legalStatusForm"));
        if (
            string.Equals(legalForm, "Other", StringComparison.OrdinalIgnoreCase)
            && Clean(Val(legalStatus, "legalStatusOtherDesc")) is { } otherForm
        )
            legalForm = otherForm;

        return new CrowdfundingOffering
        {
            AccessionNumber = accessionNumber,
            FormType = formType,
            FilingDate = header?.FilingDate ?? indexDate,
            FilerCik = filerCik,
            FileNumber = Truncate(
                header?.FileNumberOf(filerCik)
                    ?? Clean(Val(El(filerInfo, "filer"), "fileNumber"))
                    ?? (header is { Filers.Count: 1 } single ? single.Filers[0].FileNumber : null),
                32
            ),
            IssuerName = Truncate(Clean(Val(issuerInfo, "nameOfIssuer")), 512),
            LegalForm = Truncate(legalForm, 256),
            Jurisdiction = Truncate(Clean(Val(legalStatus, "jurisdictionOrganization")), 64),
            DateOrganized = ParseDate(Val(legalStatus, "dateIncorporation"), DateFormats),
            City = Truncate(Clean(Val(address, "city")), 128),
            StateOrCountry = Truncate(Clean(Val(address, "stateOrCountry")), 64),
            Website = Truncate(Clean(Val(issuerInfo, "issuerWebsite")), 512),
            IntermediaryName = Truncate(Clean(Val(issuerInformation, "companyName")), 256),
            IntermediaryCik = CrowdfundingOfferingRepository.PaddedCik(
                Val(issuerInformation, "commissionCik")
            ),
            IntermediaryCompensation = Truncate(Clean(Val(offering, "compensationAmount")), 2000),
            SecurityType = Truncate(Clean(Val(offering, "securityOfferedType")), 64),
            SecurityDescription = Truncate(Clean(Val(offering, "securityOfferedOtherDesc")), 512),
            SecurityCount = Amount(offering, "noOfSecurityOffered"),
            Price = Amount(offering, "price"),
            TargetAmount = Amount(offering, "offeringAmount"),
            MaximumAmount = Amount(offering, "maximumOfferingAmount"),
            OversubscriptionAccepted = YesNo(Val(offering, "overSubscriptionAccepted")),
            OversubscriptionAllocation = Truncate(
                Clean(Val(offering, "overSubscriptionAllocationType")),
                128
            ),
            OversubscriptionDescription = Truncate(
                Clean(Val(offering, "descOverSubscription")),
                1000
            ),
            Deadline = ParseDate(Val(offering, "deadlineDate"), DateFormats),
            EmployeeCount = EmployeeCount(Val(financials, "currentEmployees")),
            ReportPeriod = ParseDate(Val(filerInfo, "period"), DateFormats),
            ProgressUpdate = Truncate(Clean(Val(issuerInformation, "progressUpdate")), 4000),
            AmendmentDescription = Truncate(
                Clean(Val(issuerInformation, "natureOfAmendment")),
                4000
            ),
            TotalAssets = Amount(financials, "totalAssetMostRecentFiscalYear"),
            TotalAssetsPriorYear = Amount(financials, "totalAssetPriorFiscalYear"),
            Cash = Amount(financials, "cashEquiMostRecentFiscalYear"),
            CashPriorYear = Amount(financials, "cashEquiPriorFiscalYear"),
            AccountsReceivable = Amount(financials, "actReceivedMostRecentFiscalYear"),
            AccountsReceivablePriorYear = Amount(financials, "actReceivedPriorFiscalYear"),
            ShortTermDebt = Amount(financials, "shortTermDebtMostRecentFiscalYear"),
            ShortTermDebtPriorYear = Amount(financials, "shortTermDebtPriorFiscalYear"),
            LongTermDebt = Amount(financials, "longTermDebtMostRecentFiscalYear"),
            LongTermDebtPriorYear = Amount(financials, "longTermDebtPriorFiscalYear"),
            Revenue = Amount(financials, "revenueMostRecentFiscalYear"),
            RevenuePriorYear = Amount(financials, "revenuePriorFiscalYear"),
            CostOfGoodsSold = Amount(financials, "costGoodsSoldMostRecentFiscalYear"),
            CostOfGoodsSoldPriorYear = Amount(financials, "costGoodsSoldPriorFiscalYear"),
            TaxesPaid = Amount(financials, "taxPaidMostRecentFiscalYear"),
            TaxesPaidPriorYear = Amount(financials, "taxPaidPriorFiscalYear"),
            NetIncome = Amount(financials, "netIncomeMostRecentFiscalYear"),
            NetIncomePriorYear = Amount(financials, "netIncomePriorFiscalYear"),
        };
    }

    // A blank or unreadable figure is unknown, never zero; the issuer's own "0.00" stays zero.
    internal static decimal? Amount(XElement parent, string name)
    {
        var value = Clean(Val(parent, name));
        if (value == null)
            return null;
        return decimal.TryParse(
            value.Replace("$", string.Empty),
            NumberStyles.Number,
            CultureInfo.InvariantCulture,
            out var parsed
        )
            ? parsed
            : null;
    }

    private static bool? YesNo(string value) =>
        value?.Trim().ToUpperInvariant() switch
        {
            "Y" or "YES" or "TRUE" => true,
            "N" or "NO" or "FALSE" => false,
            _ => null,
        };

    // Form C writes the head count as a decimal ("2.00").
    private static int? EmployeeCount(string value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
        && parsed >= 0
        && parsed <= int.MaxValue
            ? (int)Math.Round(parsed)
            : null;
}
