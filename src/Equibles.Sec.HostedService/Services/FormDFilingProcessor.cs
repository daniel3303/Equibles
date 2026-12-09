using System.Globalization;
using System.Xml.Linq;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Extensions;
using Equibles.Sec.HostedService.Helpers;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using static Equibles.Sec.HostedService.Helpers.EdgarXmlSubmissionParser;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Processes SEC Form D filings — an issuer's notice of an exempt (Regulation D) securities
/// offering, i.e. a private placement — into structured <see cref="FormDFiling"/> records (plus
/// the executives, directors and promoters named on the filing). This processor reads a held
/// issuer's submissions feed and attributes each notice to that issuer; the market-wide daily-index
/// reader stores every other filer's notices through the same parse. Both the original
/// notice ("D") and its amendments ("D/A") are processed. The XML root is
/// <c>edgarSubmission</c> with no default namespace, so elements are navigated by local name.
/// </summary>
public class FormDFilingProcessor : IssuerFeedFilingProcessor<FormDFiling, FormDFilingRepository>
{
    // Form D dates are ISO yyyy-MM-dd; accept the US MM/dd/yyyy fallback defensively.
    private static readonly string[] DateFormats = ["yyyy-MM-dd", "MM/dd/yyyy", "M/d/yyyy"];

    private const string IndefiniteValue = "Indefinite";

    public FormDFilingProcessor(
        IServiceScopeFactory scopeFactory,
        ILogger<FormDFilingProcessor> logger,
        ErrorReporter errorReporter
    )
        : base(scopeFactory, logger, errorReporter) { }

    public override bool CanProcess(DocumentType documentType)
    {
        return documentType == DocumentType.FormD || documentType == DocumentType.FormDa;
    }

    protected override string FormLabel => "Form D";

    protected override string ParseContext => "FormD.ParseXml";

    protected override string RequiredSection => "offeringData";

    protected override IQueryable<FormDFiling> GetByAccessionNumber(
        FormDFilingRepository repository,
        string accessionNumber
    ) => repository.GetByAccessionNumber(accessionNumber);

    protected override void LogImported(FormDFiling entity, string ticker, string accessionNumber)
    {
        Logger.LogInformation(
            "Imported Form D for {Ticker} ({EntityName}, sold {Sold}, {Persons} related persons) from {AccessionNumber}",
            ticker,
            entity.EntityName,
            entity.TotalAmountSold,
            entity.RelatedPersons.Count,
            accessionNumber
        );
    }

    protected override FormDFiling ParseFiling(XElement root, Guid companyId, FilingData filing) =>
        ParseEntity(root, companyId, filing);

    // The issuer feed fetches the full submission, whose SEC header carries the offering's file number.
    protected override void ReadSubmissionHeader(FormDFiling entity, string submission) =>
        SetFileNumber(entity, SecSubmissionHeader.FileNumber(submission));

    // The market-wide reader links a notice only through its primary issuer's CIK; a held co-issuer's
    // feed still lists the notice, and claims it when no issuer holds it, as before that reader.
    protected override IQueryable<FormDFiling> Imported(FormDFilingRepository repository) =>
        repository.GetAll().Where(f => f.EquityIssuerId != null);

    protected override async Task<bool> IsStored(
        FormDFilingRepository repository,
        string accessionNumber,
        Guid companyId
    )
    {
        var stored = await repository.GetByAccessionNumber(accessionNumber).FirstOrDefaultAsync();
        if (stored == null)
            return false;

        if (stored.EquityIssuerId == null)
        {
            stored.EquityIssuerId = companyId;
            await repository.SaveChanges();
        }
        return true;
    }

    protected override Task OnSaved(FormDFilingRepository repository, FormDFiling entity) =>
        entity.FileNumber == null
            ? Task.CompletedTask
            : OfferingNoticeChains.RecomputeFormD(repository, [entity.FileNumber], default);

    /// <summary>
    /// A notice joins the chain of its file number; one without a number stands as its own latest
    /// notice until a writer that reads the header names its chain.
    /// </summary>
    internal static void SetFileNumber(FormDFiling entity, string fileNumber)
    {
        entity.FileNumber = fileNumber;
        entity.IsLatestNotice = fileNumber == null;
    }

    /// <summary>
    /// Parses the notice shared by the issuer feed and the market-wide daily-index reader, or null
    /// when the XML has no offering data. <paramref name="companyId"/> is null for a filer the
    /// platform does not hold.
    /// </summary>
    internal static FormDFiling ParseEntity(XElement root, Guid? companyId, FilingData filing)
    {
        var offeringData = El(root, "offeringData");
        if (offeringData == null)
            return null;

        var issuer = El(root, "primaryIssuer");
        var typeOfFiling = El(offeringData, "typeOfFiling");
        var salesAmounts = El(offeringData, "offeringSalesAmounts");
        var investors = El(offeringData, "investors");

        var (offeringAmount, offeringIndefinite) = ParseAmount(
            Val(salesAmounts, "totalOfferingAmount")
        );
        var (remaining, remainingIndefinite) = ParseAmount(Val(salesAmounts, "totalRemaining"));

        var exemptions = string.Join(
            ", ",
            Els(El(offeringData, "federalExemptionsExclusions"), "item")
                .Select(e => e.Value.Trim())
                .Where(v => !string.IsNullOrEmpty(v))
        );

        var entity = new FormDFiling
        {
            EquityIssuerId = companyId,
            AccessionNumber = filing.AccessionNumber,
            FilingDate = filing.FilingDate,
            FilerCik =
                CikNormalizer.Canonicalize(Val(issuer, "cik"))
                ?? CikNormalizer.Canonicalize(filing.Cik),
            IsLatestNotice = true,
            IsAmendment = ParseIsAmendment(typeOfFiling, filing),
            EntityName = Truncate(Val(issuer, "entityName"), 512),
            EntityType = Truncate(Val(issuer, "entityType"), 128),
            JurisdictionOfInc = Truncate(Val(issuer, "jurisdictionOfInc"), 128),
            YearOfIncorporation = ParseNullableInt(Val(El(issuer, "yearOfInc"), "value")),
            IndustryGroup = Truncate(
                Val(El(offeringData, "industryGroup"), "industryGroupType"),
                128
            ),
            FederalExemptions = Truncate(string.IsNullOrEmpty(exemptions) ? null : exemptions, 256),
            DateOfFirstSale = ParseDate(Val(El(typeOfFiling, "dateOfFirstSale"), "value")),
            TotalOfferingAmount = offeringAmount,
            IsOfferingAmountIndefinite = offeringIndefinite,
            TotalAmountSold = ParseLong(Val(salesAmounts, "totalAmountSold")),
            TotalRemaining = remaining,
            IsRemainingIndefinite = remainingIndefinite,
            MinimumInvestmentAccepted = ParseLong(Val(offeringData, "minimumInvestmentAccepted")),
            HasNonAccreditedInvestors = ParseBool(Val(investors, "hasNonAccreditedInvestors")),
            // The XML is filer-entered, so an out-of-range count (a typo, or a figure pasted
            // into the wrong field) must not wrap negative when narrowed to the int column.
            // Clamp to a non-negative, representable value before casting.
            TotalNumberAlreadyInvested = (int)
                Math.Clamp(
                    ParseLong(Val(investors, "totalNumberAlreadyInvested")),
                    0,
                    int.MaxValue
                ),
        };

        foreach (var personElement in Els(El(root, "relatedPersonsList"), "relatedPersonInfo"))
        {
            var person = ParseRelatedPerson(personElement);
            if (person != null)
                entity.RelatedPersons.Add(person);
        }

        return entity;
    }

    private static FormDRelatedPerson ParseRelatedPerson(XElement element)
    {
        var name = El(element, "relatedPersonName");
        var fullName = string.Join(
            " ",
            new[] { Val(name, "firstName"), Val(name, "middleName"), Val(name, "lastName") }.Where(
                v => !string.IsNullOrEmpty(v)
            )
        );

        var relationships = string.Join(
            ", ",
            Els(El(element, "relatedPersonRelationshipList"), "relationship")
                .Select(e => e.Value.Trim())
                .Where(v => !string.IsNullOrEmpty(v))
        );

        if (string.IsNullOrEmpty(fullName) && string.IsNullOrEmpty(relationships))
            return null;

        return new FormDRelatedPerson
        {
            Name = Truncate(string.IsNullOrEmpty(fullName) ? null : fullName, 512),
            Relationships = Truncate(
                string.IsNullOrEmpty(relationships) ? null : relationships,
                256
            ),
        };
    }

    private static bool ParseIsAmendment(XElement typeOfFiling, FilingData filing)
    {
        var flag = Val(El(typeOfFiling, "newOrAmendment"), "isAmendment");
        if (flag != null)
            return ParseBool(flag);

        // Fall back to the submission form string ("D/A") when the flag is absent.
        return filing.IsAmendmentForm();
    }

    // Pinned by processor-scoped tests; the implementation lives in the shared parser.
    internal static string SanitizeXml(string xml) => EdgarXmlSubmissionParser.SanitizeXml(xml);

    // Returns (amount, isIndefinite). Form D reports offering amounts either as a dollar figure
    // or the literal "Indefinite"; the latter is stored as null and flagged.
    internal static (long?, bool) ParseAmount(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return (null, false);
        if (value.Trim().Equals(IndefiniteValue, StringComparison.OrdinalIgnoreCase))
            return (null, true);
        return (ParseLong(value), false);
    }

    internal static DateOnly? ParseDate(string value) =>
        EdgarXmlSubmissionParser.ParseDate(value, DateFormats);

    internal static bool ParseBool(string value)
    {
        return bool.TryParse(value, out var result) && result;
    }

    internal static int? ParseNullableInt(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var r)
            ? r
            : null;
    }

    internal static long ParseLong(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return 0;
        if (long.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out var result))
            return result;
        return 0;
    }
}
