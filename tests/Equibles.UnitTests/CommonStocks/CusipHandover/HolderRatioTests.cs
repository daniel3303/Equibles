using Equibles.CommonStocks.BusinessLogic.CusipHandover;

namespace Equibles.UnitTests.CommonStocks.CusipHandover;

public class HolderRatioTests
{
    [Theory]
    [InlineData("American Depositary Shares, each representing two ordinary shares", "2")]
    [InlineData("American Depositary Shares, each representing 0.5 ordinary share", "1/2")]
    [InlineData(
        "American Depositary Shares, each representing one-half of one Ordinary Share",
        "1/2"
    )]
    [InlineData("American Depositary Shares each representing one tenth of a share", "1/10")]
    [InlineData("ADSs, each of which represents 1/20th of an ordinary share", "1/20")]
    [InlineData("American Depositary Shares, each representing one ordinary share", "1")]
    public void SharesPerReceipt_TitleStatesARatio_ReadsIt(string title, string ratio)
    {
        HolderRatio.Is(ratio, HolderRatio.SharesPerReceipt(title).Value).Should().BeTrue();
    }

    [Theory]
    [InlineData("American Depositary Shares")]
    [InlineData("Class A Common Stock, one vote per share")]
    [InlineData(null)]
    public void SharesPerReceipt_TitleStatesNone_IsNull(string title)
    {
        HolderRatio.SharesPerReceipt(title).Should().BeNull();
    }

    [Theory]
    [InlineData("1/10", 0.1, true)]
    [InlineData("333/10000", 0.0333333, true)]
    [InlineData("1/10", 0.0909, false)]
    [InlineData(null, 1, false)]
    public void Is_RatioOfWholeShares_AllowsARounding(string ratio, double stated, bool same)
    {
        HolderRatio.Is(ratio, (decimal)stated).Should().Be(same);
    }
}
