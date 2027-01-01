using System.IO.Compression;
using Equibles.Fred.HostedService.UsSchedules;

namespace Equibles.UnitTests.Fred;

public sealed class BeaGdpReleaseScheduleTests
{
    [Theory]
    [InlineData(2025, 1, 30, "fourth quarter 2024", "advance")]
    [InlineData(2025, 2, 27, "fourth quarter 2024", "second")]
    [InlineData(2025, 3, 27, "fourth quarter 2024", "third")]
    [InlineData(2025, 4, 30, "first quarter 2025", "advance")]
    [InlineData(2025, 5, 29, "first quarter 2025", "second")]
    [InlineData(2025, 6, 26, "first quarter 2025", "third")]
    [InlineData(2025, 7, 30, "second quarter 2025", "advance")]
    [InlineData(2025, 8, 28, "second quarter 2025", "second")]
    [InlineData(2025, 9, 25, "second quarter 2025", "third")]
    [InlineData(2025, 12, 23, "third quarter 2025", "advance")]
    [InlineData(2026, 1, 22, "third quarter 2025", "updated")]
    [InlineData(2026, 9, 30, "second quarter 2026", "third")]
    [InlineData(2027, 1, 28, "fourth quarter 2026", "advance")]
    [InlineData(2027, 9, 30, "second quarter 2027", "third")]
    public void Parse_PublisherSubscription_StatesQuarterAndEstimate(
        int year,
        int month,
        int day,
        string period,
        string stage
    )
    {
        var result = BeaGdpReleaseSchedule.Parse(Fixture());
        result
            .Estimates[new DateOnly(year, month, day)]
            .Should()
            .Be(new BeaGdpRelease(period, stage));
    }

    [Fact]
    public void Parse_TitleWithoutAnEstimate_LeavesItsDateUnstaged()
    {
        var changed = Fixture()
            .Replace(
                @"GDP (Advance Estimate)\, 4th Quarter and Year 2026",
                @"GDP\, 4th Quarter and Year 2026"
            );

        var reading = BeaGdpReleaseSchedule.Parse(changed);
        reading.EarliestEvent.Should().Be(new DateOnly(2025, 1, 7));
        reading.Estimates.Should().NotContainKey(new DateOnly(2027, 1, 28));
    }

    private static string Fixture()
    {
        using var file = File.OpenRead(
            Path.Combine(AppContext.BaseDirectory, "Fred", "Fixtures", "us-schedule-bea.ics.gz")
        );
        using var reader = new StreamReader(new GZipStream(file, CompressionMode.Decompress));
        return reader.ReadToEnd();
    }
}
