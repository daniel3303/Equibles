using System.Globalization;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;

namespace Equibles.UnitTests.Sec;

/// <summary>The share figures of one filed report, written down in a test.</summary>
internal sealed class RecordedShareReport
{
    internal const string ClassAxis = "us-gaap:StatementClassOfStockAxis";
    private static readonly Guid Issuer = Guid.NewGuid();

    private readonly DateOnly _sheet;
    private readonly DateOnly _cover;
    private readonly List<ReportFigure> _figures = [];

    private RecordedShareReport(DocumentType form, string filed, string sheet)
    {
        Report = new ShareReport(Issuer, Day(filed), form);
        _sheet = Day(sheet);
        _cover = Report.FiledDate.AddDays(-5);
    }

    public ShareReport Report { get; }

    public DateOnly Sheet => _sheet;

    public IReadOnlyList<ReportFigure> Figures => _figures;

    public static RecordedShareReport TenK(string filed, string sheet) =>
        new(DocumentType.TenK, filed, sheet);

    public static RecordedShareReport TenQ(string filed, string sheet) =>
        new(DocumentType.TenQ, filed, sheet);

    /// <summary>An amendment that repeats its report's cover page and nothing else.</summary>
    public static RecordedShareReport TenKa(string filed, string sheet) =>
        new(DocumentType.TenKa, filed, sheet);

    /// <summary>The day the cover page states its count for.</summary>
    public DateOnly CoverDate => _cover;

    public RecordedShareReport Cover(decimal shares, string shareClass = null) =>
        Add("EntityCommonStockSharesOutstanding", shares, _cover, _cover, OnClass(shareClass));

    public RecordedShareReport Issued(decimal shares, string shareClass = null) =>
        OnSheet("CommonStockSharesIssued", shares, OnClass(shareClass));

    public RecordedShareReport Outstanding(decimal shares, string shareClass = null) =>
        OnSheet("CommonStockSharesOutstanding", shares, OnClass(shareClass));

    public RecordedShareReport Own(decimal shares, string shareClass = null) =>
        OnSheet("TreasuryStockCommonShares", shares, OnClass(shareClass));

    public RecordedShareReport HeldBy(string groupCompany, decimal shares) =>
        OnSheet("TreasuryStockCommonShares", shares, [("dei:LegalEntityAxis", groupCompany)]);

    public RecordedShareReport OwnedBy(string holder, decimal shares) =>
        OnSheet("CommonStockSharesOutstanding", shares, [("srt:OwnershipAxis", holder)]);

    public RecordedShareReport Trust(decimal shares) =>
        OnSheet("CommonStockSharesHeldInEmployeeTrustShares", shares);

    public RecordedShareReport TrustAmount(decimal dollars) =>
        OnSheet("CommonStockSharesHeldInEmployeeTrust", dollars, unit: "USD");

    public RecordedShareReport Authorized(decimal shares, string shareClass) =>
        OnSheet("CommonStockSharesAuthorized", shares, OnClass(shareClass));

    public RecordedShareReport IssuedInTheEquityStatement(decimal shares) =>
        OnSheet(
            "CommonStockSharesIssued",
            shares,
            [("us-gaap:StatementEquityComponentsAxis", "us-gaap:CommonStockMember")]
        );

    public RecordedShareReport Average(decimal shares, string shareClass = null) =>
        Add(
            "WeightedAverageNumberOfSharesOutstandingBasic",
            shares,
            _sheet.AddDays(-91),
            _sheet,
            OnClass(shareClass)
        );

    public RecordedShareReport OnSheet(
        string tag,
        decimal value,
        (string Axis, string Member)[] pairs = null,
        string unit = "shares"
    ) => Add(tag, value, _sheet, _sheet, pairs ?? [], unit);

    private RecordedShareReport Add(
        string tag,
        decimal value,
        DateOnly start,
        DateOnly end,
        (string Axis, string Member)[] pairs,
        string unit = "shares"
    )
    {
        _figures.Add(
            new ReportFigure(tag, value, pairs)
            {
                Unit = unit,
                PeriodStart = start,
                PeriodEnd = end,
            }
        );
        return this;
    }

    private static (string Axis, string Member)[] OnClass(string shareClass) =>
        shareClass == null ? [] : [(ClassAxis, shareClass)];

    private static DateOnly Day(string day) =>
        DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture);
}
