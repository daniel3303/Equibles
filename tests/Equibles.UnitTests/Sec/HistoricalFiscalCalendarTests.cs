using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.UnitTests.Sec;

public class HistoricalFiscalCalendarTests
{
    [Theory]
    [InlineData(3, 31, SecFiscalPeriod.Q1)]
    [InlineData(6, 30, SecFiscalPeriod.Q2)]
    [InlineData(9, 30, SecFiscalPeriod.Q3)]
    public void HistoricalQuarterAndInstantUseReportedAnnualCalendar(
        int month,
        int day,
        SecFiscalPeriod expected
    )
    {
        var calendar = new HistoricalFiscalCalendar(
            [(new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31))],
            [],
            6,
            30
        );
        var end = new DateOnly(2025, month, day);
        calendar.Resolve(end, end).Should().Be((2025, expected));
        calendar.Resolve(new DateOnly(2025, 1, 1), end).Should().Be((2025, expected));
    }

    [Fact]
    public void OpenYearUsesItsOwnFilingCalendarWithoutReplacingCurrentCalendar()
    {
        var end = new DateOnly(2026, 3, 31);
        var calendar = new HistoricalFiscalCalendar(
            [],
            [new ParsedFiscalYearEnd("1274173", new DateOnly(2026, 1, 1), end, 12, 31)],
            6,
            30
        );
        calendar.Resolve(end, end).Should().Be((2026, SecFiscalPeriod.Q1));
        calendar.Resolve(new DateOnly(2026, 1, 1), end).Should().Be((2026, SecFiscalPeriod.Q1));
        calendar
            .Resolve(new DateOnly(2026, 9, 30), new DateOnly(2026, 9, 30))
            .Should()
            .Be((2027, SecFiscalPeriod.Q1));
    }

    [Fact]
    public void ConflictingSourceCalendarsDoNotChooseOne()
    {
        var end = new DateOnly(2026, 3, 31);
        var calendar = new HistoricalFiscalCalendar(
            [],
            [new("1274173", end, end, 12, 31), new("1274173", end, end, 6, 30)],
            6,
            30
        );
        calendar.Resolve(end, end).Should().BeNull();
    }

    [Fact]
    public void ChangedCalendarAbstainsUntilTheMeasuredPeriodHasEvidence()
    {
        var end = new DateOnly(2026, 3, 31);
        var calendar = new HistoricalFiscalCalendar([], [], 6, 30, true);
        calendar.Resolve(end, end).Should().BeNull();
        calendar.HasEvidence(end, end).Should().BeFalse();
    }

    [Fact]
    public void ChangedCalendarPlacesPeriodsAfterAnAnnualSpanThatAlreadyEndsOnIt()
    {
        // Ellington Credit: December 10-Ks, then a March fund year closed by its N-CSR, then only fund filings.
        var calendar = new HistoricalFiscalCalendar(
            [
                (new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31)),
                (new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31)),
            ],
            [],
            3,
            31,
            true
        );
        var later = new DateOnly(2026, 9, 30);

        calendar.RefusesCalendar(later, later).Should().BeFalse();
        calendar.Resolve(later, later).Should().Be((2027, SecFiscalPeriod.Q2));
        calendar.Resolve(new DateOnly(2026, 4, 1), later).Should().Be((2027, SecFiscalPeriod.Q2));
        var gap = new DateOnly(2025, 3, 31);
        calendar.RefusesCalendar(new DateOnly(2025, 1, 1), gap).Should().BeTrue();
        calendar.Resolve(new DateOnly(2025, 1, 1), gap).Should().BeNull();
    }

    [Fact]
    public void ChangedCalendarStillAbstainsAfterAnAnnualSpanOnTheOldCalendar()
    {
        var calendar = new HistoricalFiscalCalendar(
            [(new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31))],
            [],
            3,
            31,
            true
        );
        var later = new DateOnly(2026, 9, 30);

        calendar.RefusesCalendar(later, later).Should().BeTrue();
        calendar.Resolve(later, later).Should().BeNull();
    }

    [Fact]
    public void FingerprintTracksCalendarEvidenceButIgnoresOrderingAndDuplicateContexts()
    {
        var end = new DateOnly(2026, 3, 31);
        var first = new ParsedFiscalYearEnd("1274173", new DateOnly(2026, 1, 1), end, 12, 31);
        var duplicateContext = first with { Cik = "0001274173" };
        var annual = (new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31));
        var a = new HistoricalFiscalCalendar([annual], [first], 6, 30, true);
        var b = new HistoricalFiscalCalendar(
            [annual, annual],
            [duplicateContext, first],
            6,
            30,
            true
        );
        a.Fingerprint.Should().Be(b.Fingerprint);
        a.Fingerprint.Should()
            .NotBe(new HistoricalFiscalCalendar([annual], [], 6, 30, true).Fingerprint);
        a.Fingerprint.Should()
            .NotBe(new HistoricalFiscalCalendar([annual], [first], 12, 31, true).Fingerprint);
    }

    // A year end read from the annual reports labels quarters otherwise than the same one a source states, so
    // the source's word re-arms the import. The recorded one keeps the fingerprint stored for it before.
    [Fact]
    public void Fingerprint_YearEndFromReports_DiffersFromTheSameOneRecorded()
    {
        var annual = (new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31));
        var recorded = new HistoricalFiscalCalendar([annual], [], 12, 31).Fingerprint;

        new HistoricalFiscalCalendar([annual], [], 12, 31, yearEndFromReports: true)
            .Fingerprint.Should()
            .NotBe(recorded);
        recorded
            .Should()
            .Be(
                Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(
                        "12:31:False|A:2025-01-01:2025-12-31"u8
                    )
                )
            );
    }

    [Fact]
    public void OverlappingReportedAnnualCalendarsAbstain()
    {
        var end = new DateOnly(2025, 6, 30);
        var calendar = new HistoricalFiscalCalendar(
            [(new(2025, 1, 1), new(2025, 12, 31)), (new(2024, 7, 1), end)],
            [],
            6,
            30
        );
        calendar.Resolve(end, end).Should().BeNull();
    }

    [Fact]
    public void ShortSourceStampedPeriodIsNotAConflictingCalendar()
    {
        var start = new DateOnly(2025, 2, 1);
        var end = new DateOnly(2025, 3, 31);
        var calendar = new HistoricalFiscalCalendar(
            [(new(2025, 1, 1), new(2025, 12, 31))],
            [],
            6,
            30,
            true
        );
        calendar.Resolve(start, end).Should().BeNull();
        calendar.RefusesCalendar(start, end).Should().BeFalse();
    }

    [Fact]
    public void ContextCalendarAppliesWithinItsStatedWindowAndRefusesLaterDates()
    {
        var end = new DateOnly(2026, 3, 31);
        var calendar = new HistoricalFiscalCalendar(
            [],
            [new("1274173", new(2026, 1, 1), end, 12, 31)],
            6,
            30,
            true
        );
        calendar
            .Resolve(new(2026, 3, 24), new(2026, 3, 24))
            .Should()
            .Be((2026, SecFiscalPeriod.Q1));
        calendar.RefusesCalendar(new(2026, 4, 1), new(2026, 4, 1)).Should().BeTrue();
        calendar.RefusesCalendar(new(2025, 12, 31), new(2026, 3, 24)).Should().BeTrue();
    }

    // A year end read from the annual reports places full years and balances. A quarter or a six- or
    // nine-month span keeps the label it has without one, and is not refused.
    [Fact]
    public void YearEndFromReports_PlacesYearsAndBalancesOnly()
    {
        var fromReports = new HistoricalFiscalCalendar([], [], 6, 30, yearEndFromReports: true);
        var recorded = new HistoricalFiscalCalendar([], [], 6, 30);
        var start = new DateOnly(2015, 7, 1);
        DateOnly[] interimEnds = [new(2015, 9, 30), new(2015, 12, 31), new(2016, 3, 31)];

        fromReports.Resolve(start, new(2016, 6, 30)).Should().Be((2016, SecFiscalPeriod.FullYear));
        fromReports
            .Resolve(new(2015, 9, 30), new(2015, 9, 30))
            .Should()
            .Be((2016, SecFiscalPeriod.Q1));
        foreach (var end in interimEnds)
        {
            recorded.Resolve(start, end).Should().NotBeNull();
            fromReports.Resolve(start, end).Should().BeNull();
            fromReports.RefusesCalendar(start, end).Should().BeFalse();
        }
    }

    // The company's own annual report already places its quarters today, and still does.
    [Fact]
    public void YearEndFromReports_StoredAnnualReportStillPlacesItsQuarters()
    {
        var calendar = new HistoricalFiscalCalendar(
            [(new(2015, 7, 1), new(2016, 6, 30))],
            [],
            6,
            30,
            yearEndFromReports: true
        );

        calendar.Resolve(new(2015, 7, 1), new(2015, 9, 30)).Should().Be((2016, SecFiscalPeriod.Q1));
        calendar.Resolve(new(2016, 7, 1), new(2016, 9, 30)).Should().BeNull();
    }
}
