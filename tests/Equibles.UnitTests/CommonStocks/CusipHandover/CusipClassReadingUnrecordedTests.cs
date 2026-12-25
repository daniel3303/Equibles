using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.UnitTests.CommonStocks.CusipHandover;

public class CusipClassReadingUnrecordedTests
{
    private const string Main = "000009100";
    private const string Old = "000001100";

    private readonly Dictionary<string, RegisteredSecurity> _registrations = [];
    private readonly List<OwnershipClassTitle> _titles = [];

    [Fact]
    public void ReadUnrecorded_TwoOwnershipFilersAgree_ReadsTheirTitle()
    {
        Own("1", "Warrants", ListedSecurityType.Warrants);
        Read("OLD").IsRead.Should().BeFalse("one filer can misname a class");

        Own("2", "Warrants", ListedSecurityType.Warrants);

        Read("OLD").Describe().Should().Be("warrant (13D/G)");
    }

    [Fact]
    public void ReadUnrecorded_FilersContradictTheRegisteredTitle_IsDisputed()
    {
        Register("OLD", "Common Stock", ListedSecurityType.CommonShares);
        Own("1", "Warrants", ListedSecurityType.Warrants);
        Own("2", "Warrants", ListedSecurityType.Warrants);

        Read("OLD").Disputed.Should().BeTrue();
    }

    [Fact]
    public void ReadUnrecorded_RegisteredUnitWhoseFilersNameTheShareInIt_StaysAUnit()
    {
        Register(
            "OLD",
            "Units, each consisting of one share and one warrant",
            ListedSecurityType.Units
        );
        Own("1", "Common Stock", ListedSecurityType.CommonShares);
        Own("2", "Common Stock", ListedSecurityType.CommonShares);

        Read("OLD").Kind.Should().Be(ListedSecurityType.Units);
    }

    [Theory]
    [InlineData("CO", "common (12b)")]
    [InlineData("OLD", null)]
    public void ReadUnrecorded_NothingReadsIt_TakesTheMainReadingUnderTheMainSymbolOnly(
        string symbol,
        string expected
    )
    {
        // The number itself never traded under the registered symbol.
        Register("CO", "Common Stock", ListedSecurityType.CommonShares);

        CusipClassReading
            .ReadUnrecorded(Evidence(), "000007100", symbol, _titles)
            .Describe()
            .Should()
            .Be(expected);
    }

    private CusipClassReading Read(string symbol) =>
        CusipClassReading.ReadUnrecorded(Evidence(), Old, symbol, _titles);

    private CusipHandoverEvidence Evidence() =>
        new()
        {
            IssuerId = Guid.NewGuid(),
            MainTicker = "CO",
            MainCusip = Main,
            Archive = new CusipSpanArchive([
                new(Main, "CO", new(2021, 1, 4), new(2026, 11, 30)),
                new(Old, "OLD", new(2018, 1, 2), new(2020, 12, 31)),
            ]),
            Registrations = _registrations,
        };

    private void Register(string symbol, string title, ListedSecurityType kind) =>
        _registrations[symbol] = new(symbol, title, kind, false, "1");

    private void Own(string filer, string title, ListedSecurityType kind) =>
        _titles.Add(new(filer, title, kind));
}
