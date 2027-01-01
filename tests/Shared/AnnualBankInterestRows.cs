using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.TestSupport;

internal static class AnnualBankInterestRows
{
    internal const string NoteDate = "2013-02-25";
    private const string note = NoteDate;
    private const string annual = "2012-02-29";

    internal readonly record struct Row(
        string Filed,
        DocumentType Form,
        string Start,
        string End,
        SecFiscalPeriod Period,
        decimal NetTag,
        decimal Expense,
        decimal Other,
        decimal? Gross = null
    );

    // Recorded consolidated lines. Tests assign synthetic issuer, accession and document identifiers.
    internal static readonly Row[] Rows =
    [
        new(
            note,
            DocumentType.TenK,
            "2011-01-01",
            "2011-12-31",
            SecFiscalPeriod.FullYear,
            137_346,
            27_733,
            44_057,
            165_079
        ),
        new(
            annual,
            DocumentType.TenK,
            "2011-01-01",
            "2011-12-31",
            SecFiscalPeriod.FullYear,
            137_346,
            27_733,
            44_057,
            165_079
        ),
        new(
            note,
            DocumentType.TenK,
            "2011-01-01",
            "2011-03-31",
            SecFiscalPeriod.Q1,
            42_192,
            7_320,
            11_013
        ),
        new(
            note,
            DocumentType.TenK,
            "2011-04-01",
            "2011-06-30",
            SecFiscalPeriod.Q2,
            41_783,
            7_245,
            11_170
        ),
        new(
            note,
            DocumentType.TenK,
            "2011-07-01",
            "2011-09-30",
            SecFiscalPeriod.Q3,
            40_845,
            6_976,
            10_424
        ),
        new(
            note,
            DocumentType.TenK,
            "2011-10-01",
            "2011-12-31",
            SecFiscalPeriod.Q4,
            40_259,
            6_192,
            11_574
        ),
        new(
            "2012-05-10",
            DocumentType.TenQ,
            "2011-01-01",
            "2011-03-31",
            SecFiscalPeriod.Q1,
            34_872,
            7_320,
            11_026,
            42_192
        ),
        new(
            "2011-08-05",
            DocumentType.TenQ,
            "2011-04-01",
            "2011-06-30",
            SecFiscalPeriod.Q2,
            34_538,
            7_245,
            11_114,
            41_783
        ),
        new(
            "2011-11-04",
            DocumentType.TenQ,
            "2011-07-01",
            "2011-09-30",
            SecFiscalPeriod.Q3,
            33_869,
            6_976,
            10_343,
            40_845
        ),
        new(
            "2011-11-04",
            DocumentType.TenQ,
            "2011-01-01",
            "2011-09-30",
            SecFiscalPeriod.Q3,
            103_279,
            21_541,
            32_483,
            124_820
        ),
    ];
}
