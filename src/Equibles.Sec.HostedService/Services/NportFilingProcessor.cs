using System.Globalization;
using System.Xml.Linq;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Extensions;
using Equibles.Sec.HostedService.Helpers;
using Equibles.Sec.Repositories;
using static Equibles.Sec.HostedService.Helpers.EdgarXmlSubmissionParser;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Processes SEC Form NPORT-P filings — a registered investment company's monthly portfolio report
/// for one of its series — into a structured <see cref="NportFiling"/> record plus the series'
/// schedule of portfolio investments (<see cref="NportHolding"/>). NPORT-P appears in the
/// registrant's submissions feed, so each report is attributed to the registrant's stock. Both the
/// original report ("NPORT-P") and its amendments ("NPORT-P/A") are processed. The XML root is
/// <c>edgarSubmission</c> in the <c>http://www.sec.gov/edgar/nport</c> namespace, so elements are
/// navigated by local name. Booleans are reported as "Y"/"N"; amounts are decimal strings.
/// </summary>
public class NportFilingProcessor : IssuerFeedFilingProcessor<NportFiling, NportFilingRepository>
{
    // NPORT dates are ISO yyyy-MM-dd.
    private static readonly string[] DateFormats = ["yyyy-MM-dd"];

    public NportFilingProcessor(
        IServiceScopeFactory scopeFactory,
        ILogger<NportFilingProcessor> logger,
        ErrorReporter errorReporter
    )
        : base(scopeFactory, logger, errorReporter) { }

    public override bool CanProcess(DocumentType documentType)
    {
        return documentType == DocumentType.NportP || documentType == DocumentType.NportPa;
    }

    protected override string FormLabel => "NPORT-P";

    protected override string ParseContext => "Nport.ParseXml";

    protected override string RequiredSection => "genInfo";

    protected override IQueryable<NportFiling> GetByAccessionNumber(
        NportFilingRepository repository,
        string accessionNumber
    ) => repository.GetByAccessionNumber(accessionNumber);

    protected override void LogImported(NportFiling entity, string ticker, string accessionNumber)
    {
        Logger.LogInformation(
            "Imported NPORT-P for {Ticker} ({Series}, net assets {NetAssets}, {Holdings} holdings) from {AccessionNumber}",
            ticker,
            entity.SeriesName,
            entity.NetAssets,
            entity.Holdings.Count,
            accessionNumber
        );
    }

    protected override NportFiling ParseFiling(XElement root, Guid companyId, FilingData filing) =>
        ParseEntity(root, companyId, filing);

    /// <summary>
    /// Parses an NPORT-P submission root into a <see cref="NportFiling"/> with its schedule of
    /// holdings, stamped at <see cref="NportFiling.CurrentParserVersion"/>. Shared by the ingest
    /// pipeline (<see cref="ParseFiling"/>), the daily-index sweep and the version-driven reprocess
    /// pass, so all three derive holdings identically. <paramref name="companyId"/> is null for the
    /// sweep, whose registrant is not a tracked stock (the caller sets
    /// <see cref="NportFiling.RegistrantCik"/> instead). Returns null when the submission lacks the
    /// required genInfo section.
    /// </summary>
    internal static NportFiling ParseEntity(XElement root, Guid? companyId, FilingData filing)
    {
        var headerData = El(root, "headerData");
        var formData = El(root, "formData");
        var genInfo = El(formData, "genInfo");
        if (genInfo == null)
            return null;

        var fundInfo = El(formData, "fundInfo");

        var entity = new NportFiling
        {
            EquityIssuerId = companyId,
            AccessionNumber = filing.AccessionNumber,
            FilingDate = filing.FilingDate,
            IsAmendment = ParseIsAmendment(headerData, filing),
            RegistrantName = Truncate(Clean(Val(genInfo, "regName")), 512),
            SeriesName = Truncate(Clean(Val(genInfo, "seriesName")), 512),
            SeriesId = Truncate(Clean(Val(genInfo, "seriesId")), 32),
            SeriesLei = Truncate(Clean(Val(genInfo, "seriesLei")), 32),
            ReportPeriodDate = ParseDate(Val(genInfo, "repPdDate")) ?? filing.ReportDate,
            ReportPeriodEnd = ParseDate(Val(genInfo, "repPdEnd")) ?? filing.ReportDate,
            TotalAssets = ParseDecimal(Val(fundInfo, "totAssets")),
            TotalLiabilities = ParseDecimal(Val(fundInfo, "totLiabs")),
            NetAssets = ParseDecimal(Val(fundInfo, "netAssets")),
            IsFinalFiling = ParseYesNo(Val(genInfo, "isFinalFiling")),
            ParserVersion = NportFiling.CurrentParserVersion,
        };

        // invstOrSecs is a child of formData, a sibling of fundInfo — not nested inside fundInfo.
        var position = 0;
        foreach (var investment in Els(El(formData, "invstOrSecs"), "invstOrSec"))
        {
            position++;
            var holding = ParseHolding(investment, position);
            if (holding != null)
                entity.Holdings.Add(holding);
        }

        entity.ReportedHoldingCount = entity.Holdings.Count;

        return entity;
    }

    // Returns null when the line has neither a name, a value nor a derivative contract — NPORT pads
    // some sections with empty placeholder entries. A contract worth zero on the report date is
    // still held, and its name is often "N/A" because the contract section describes it.
    private static NportHolding ParseHolding(XElement element, int position)
    {
        var name = Clean(Val(element, "name"));
        var valueUsd = ParseDecimal(Val(element, "valUSD"));
        var derivatives = NportDerivativeParser.Parse(element, position);
        if (name == null && valueUsd == 0 && derivatives.Count == 0)
            return null;

        var identifiers = El(element, "identifiers");

        // Every bounded column is truncated to its MaxLength — a single malformed EDGAR line must
        // surface as clipped text, not as a deterministic 22001 that fails the filing's insert on
        // every reprocess attempt.
        return new NportHolding
        {
            Name = Truncate(name, 512),
            Title = Truncate(Clean(Val(element, "title")), 512),
            Cusip = Truncate(Clean(Val(element, "cusip")), 16),
            Isin = Truncate(Clean(Attr(El(identifiers, "isin"), "value")), 32),
            Lei = Truncate(Clean(Val(element, "lei")), 32),
            Balance = ParseDecimal(Val(element, "balance")),
            Units = Truncate(Clean(Val(element, "units")), 16),
            Currency = Truncate(Clean(Val(element, "curCd")), 8),
            ValueUsd = valueUsd,
            PercentValue = ParseDecimal(Val(element, "pctVal")),
            PayoffProfile = Truncate(Clean(Val(element, "payoffProfile")), 16),
            AssetCategory = Truncate(Clean(Val(element, "assetCat")), 16),
            IssuerCategory = Truncate(ParseIssuerCategory(element), 16),
            InvestmentCountry = Truncate(Clean(Val(element, "invCountry")), 8),
            LendingCashCollateralValue = ParseCashCollateral(element),
            Derivatives = derivatives,
        };
    }

    // A holding with no cash collateral carries <isCashCollateral>N</isCashCollateral>; one that has
    // some replaces it with <cashCollateralCondition isCashCollateral="Y" cashCollateralVal="..."/>.
    private static decimal? ParseCashCollateral(XElement element)
    {
        var condition = El(El(element, "securityLending"), "cashCollateralCondition");
        return ParseYesNo(Attr(condition, "isCashCollateral"))
            ? ParseDecimal(Attr(condition, "cashCollateralVal"))
            : null;
    }

    // NPORT reports the issuer category either as an <issuerCat> element or, for conditional
    // categories (e.g. swaps), as the issuerCat attribute on <issuerConditional>.
    private static string ParseIssuerCategory(XElement element)
    {
        var direct = Clean(Val(element, "issuerCat"));
        if (direct != null)
            return direct;

        return Clean(Attr(El(element, "issuerConditional"), "issuerCat"));
    }

    private static bool ParseIsAmendment(XElement headerData, FilingData filing)
    {
        var submissionType = Val(headerData, "submissionType");
        if (submissionType != null)
            return submissionType.IsAmendmentFormType();

        return filing.IsAmendmentForm();
    }

    // Pinned by processor-scoped tests; the implementation lives in the shared parser.
    internal static string SanitizeXml(string xml) => EdgarXmlSubmissionParser.SanitizeXml(xml);

    internal static bool ParseYesNo(string value)
    {
        return value != null && value.Trim().Equals("Y", StringComparison.OrdinalIgnoreCase);
    }

    internal static DateOnly? ParseDate(string value) =>
        EdgarXmlSubmissionParser.ParseDate(value, DateFormats);

    internal static decimal ParseDecimal(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return 0;
        return decimal.TryParse(
            value,
            NumberStyles.Any,
            CultureInfo.InvariantCulture,
            out var result
        )
            ? result
            : 0;
    }
}
