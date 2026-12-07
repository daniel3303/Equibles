using System.Reflection;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Models;
using Equibles.Integrations.Sec.Models.Responses;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// A company in its first year of reporting, read from its EDGAR record and Company Facts as
/// served on 2026-12-07: the record states a January year end (the day it listed), its one annual
/// report closes December 31, and its first annual report carried no structured data.
/// </summary>
public class FirstYearFilerFiscalCalendarTests
{
    private static readonly DateOnly Today = new(2026, 12, 7);

    [Fact]
    public void EveryQuarter_IsStampedOnTheYearEndTheFilersOwnReportsState()
    {
        var submissions = JObject.Parse(Fixture("submissions-bitgo-periodic-reports.json"));
        var recent = submissions["filings"]!["recent"]!;
        var filings = recent["form"]!
            .Select(
                (form, index) =>
                    new FilingData
                    {
                        Form = (string)form,
                        ReportDate = DateOnly.Parse((string)recent["reportDate"]![index]!),
                        FilingDate = DateOnly.Parse((string)recent["filingDate"]![index]!),
                    }
            )
            .ToList();
        var record = (string)submissions["fiscalYearEnd"]!;
        var recordMonth = int.Parse(record[..2]);
        var recordDay = int.Parse(record[2..]);

        // What is stored so far came from the company record.
        var yearEnd = ReportedFiscalYearEnd.Choose(
            recordMonth,
            recordDay,
            SecRegistrantFilings.AnnualReportPeriodEnds(filings),
            SecRegistrantFilings.QuarterlyReportPeriodEnds(filings),
            SecRegistrantFilings.TransitionQuarterlyReportPeriodEnds(filings),
            recordMonth,
            recordDay,
            filesAnnualReportsNow: true,
            Today
        );

        yearEnd.Should().Be(((int, int?))(12, 31));

        var stamps = Stamps(yearEnd!.Value.Month, yearEnd.Value.Day);
        stamps.Should().HaveCountGreaterThan(100);
        stamps.Should().OnlyContain(stamp => stamp.Year == stamp.End.Year);
        stamps
            .Where(stamp => stamp.End.Month != 12)
            .Should()
            .OnlyContain(stamp =>
                stamp.Period
                == (
                    stamp.End.Month == 3 ? SecFiscalPeriod.Q1
                    : stamp.End.Month == 6 ? SecFiscalPeriod.Q2
                    : SecFiscalPeriod.Q3
                )
            );
        // The record's own calendar names the same quarters a fiscal year ahead.
        Stamps(recordMonth, recordDay)
            .Where(stamp => stamp.End == new DateOnly(2026, 9, 30))
            .Should()
            .OnlyContain(stamp => stamp.Year == 2027);
    }

    // Every value of the payload as the importer stamps it for an issuer stored with a year end
    // whose annual report states no span to place the calendar.
    private static List<(DateOnly End, int Year, SecFiscalPeriod Period)> Stamps(
        int yearEndMonth,
        int? yearEndDay
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            FiscalYearEndMonth: yearEndMonth,
            FiscalYearEndDay: yearEndDay
        );
        var calendar = new HistoricalFiscalCalendar(
            [],
            [],
            issuer.FiscalYearEndMonth,
            issuer.FiscalYearEndDay
        );
        var build = typeof(FinancialFactsImportService).GetMethod(
            "TryBuildParsedFactWithCalendar",
            BindingFlags.Static | BindingFlags.NonPublic
        )!;
        var response = JsonConvert.DeserializeObject<CompanyFactsResponse>(
            Fixture("companyfacts-bitgo-first-year-quarters.json")
        )!;
        return response
            .Facts["us-gaap"]
            .SelectMany(concept =>
                concept.Value.Units.SelectMany(unit =>
                    unit.Value.Select(value =>
                        build.Invoke(
                            null,
                            [
                                FactTaxonomy.UsGaap,
                                concept.Key,
                                concept.Value.Label,
                                "",
                                unit.Key,
                                value,
                                issuer,
                                calendar,
                            ]
                        )
                    )
                )
            )
            .Where(parsed => parsed != null)
            .Select(parsed =>
                (
                    End: (DateOnly)parsed.GetType().GetProperty("PeriodEnd")!.GetValue(parsed)!,
                    Year: (int)parsed.GetType().GetProperty("FiscalYear")!.GetValue(parsed)!,
                    Period: (SecFiscalPeriod)
                        parsed.GetType().GetProperty("FiscalPeriod")!.GetValue(parsed)!
                )
            )
            .ToList();
    }

    private static string Fixture(string name) =>
        System.IO.File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Sec", "Fixtures", name));
}
