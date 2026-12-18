using Equibles.Holdings.Data.Models;

namespace Equibles.Holdings.HostedService.Models;

/// <summary>
/// A single Schedule 13D/13G (or 13D/A / 13G/A) submission parsed from its raw
/// EDGAR <c>primary_doc.xml</c>. Schedule 13D and 13G could be filed as XML from
/// 2023-12-18 (mandatory from 2024-12-18), so only those filings can be parsed; the
/// two forms share a namespace family but use different element names, which the
/// parser reconciles. This is the beneficial-ownership equivalent of one 13F
/// filing and is projected into the same import pipeline by the realtime path.
/// </summary>
public class Parsed13DGFiling
{
    public string AccessionNumber { get; set; }
    public DateOnly FilingDate { get; set; }

    /// <summary>Raw SEC submission type, e.g. <c>SCHEDULE 13D</c> or <c>SCHEDULE 13G/A</c>.</summary>
    public string SubmissionType { get; set; }

    /// <summary><see cref="Data.Models.FilingType.Schedule13D"/> or <see cref="Data.Models.FilingType.Schedule13G"/>.</summary>
    public FilingType FilingType { get; set; }

    public bool IsAmendment { get; set; }

    /// <summary>CIK of the lead filer (the entity that submitted the schedule).</summary>
    public string FilerCik { get; set; }

    /// <summary>Date of the event that required the filing (the cover-page event date).</summary>
    public DateOnly DateOfEvent { get; set; }

    public string IssuerCik { get; set; }

    /// <summary>The CUSIP as filed; stored with the details even when it resolves to nothing.</summary>
    public string IssuerCusip { get; set; }

    /// <summary>
    /// The CUSIP the holdings row carries: the filed CUSIP, or the subject company's only listed
    /// common security's CUSIP when the filed one resolves to nothing. Null until resolved, when
    /// the filed CUSIP is used.
    /// </summary>
    public string PositionCusip { get; set; }

    /// <summary>The text reader's version for a pre-XML filing; null for an XML filing.</summary>
    public int? TextParserVersion { get; set; }

    /// <summary>The XML reader's version for a structured XML filing; null for a pre-XML filing.</summary>
    public int? XmlParserVersion { get; set; }

    /// <summary>Explicit issuer-supplied basic common shares outstanding verified against cover percents.</summary>
    public long? IssuerSuppliedSharesOutstanding { get; set; }

    /// <summary>As-of date of <see cref="IssuerSuppliedSharesOutstanding"/>.</summary>
    public DateOnly? IssuerSuppliedSharesOutstandingAsOf { get; set; }

    public string IssuerName { get; set; }
    public string SecuritiesClassTitle { get; set; }

    /// <summary>A 13G's <c>designateRulePursuantThisScheduleFiled</c> values, e.g. "Rule 13d-1(b)".</summary>
    public List<string> RuleDesignations { get; set; } = [];

    /// <summary>A 13G's Item 3 <c>typeOfPersonFiling</c> codes, e.g. <c>IA</c>.</summary>
    public List<string> FilingPersonTypeCodes { get; set; } = [];

    public List<Parsed13DGReportingPerson> ReportingPersons { get; set; } = [];
}
