using Equibles.Sec.HostedService.Helpers;

namespace Equibles.UnitTests.Sec;

/// <summary>The spellings filers use for the end of a fee waiver, and the wordings that are no date.</summary>
public class WaiverEndDateTests
{
    [Theory]
    [InlineData("2027-02-28")]
    [InlineData("February 28, 2027")]
    [InlineData("February28, 2027")]
    [InlineData("February 28,2027")]
    [InlineData("Feb. 28, 2027")]
    [InlineData("February 28, 2027.")]
    [InlineData("28 February 2027")]
    [InlineData("2/28/2027")]
    [InlineData("02/28/27")]
    [InlineData("February 28, 2027 February 28, 2027")]
    public void Parse_OneDate_IsRead(string value)
    {
        WaiverEndDate.Parse(value).Should().Be(new DateOnly(2027, 2, 28));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(".")]
    [InlineData("February 28, 2027 April 30, 2027")]
    [InlineData("February 31, 2027")]
    [InlineData("for at least one year from the date of this Prospectus.")]
    [InlineData("February 28, 2027 or through the time of the closing of the Conversion")]
    [InlineData("The agreement has no fixed termination date and continues indefinitely")]
    public void Parse_AnythingElse_IsNoDate(string value)
    {
        WaiverEndDate.Parse(value).Should().BeNull();
    }
}
