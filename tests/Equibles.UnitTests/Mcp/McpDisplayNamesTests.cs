using Equibles.Mcp.Contracts;
using Equibles.Mcp.Helpers;
using NSubstitute;

namespace Equibles.UnitTests.Mcp;

public class McpDisplayNamesTests
{
    [Fact]
    public async Task Resolve_NullSourceOrPage_KeepsTheFiledName()
    {
        var request = new DisplayNameRequest.Company(Guid.NewGuid(), "ACME INC");

        var withoutSource = await McpDisplayNames.Resolve(null, [request]);
        var withoutPage = await McpDisplayNames.Resolve(
            Substitute.For<IDisplayNameSource>(),
            null
        );

        withoutSource.Name(request).Should().Be("ACME INC");
        withoutPage.Name(request).Should().Be("ACME INC");
    }

    [Fact]
    public async Task Resolve_NullDictionaryFromSource_KeepsTheFiledName()
    {
        var request = new DisplayNameRequest.Company(Guid.NewGuid(), "ACME INC");
        var source = Substitute.For<IDisplayNameSource>();
        source
            .Resolve(
                Arg.Any<IReadOnlyCollection<DisplayNameRequest>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns((IReadOnlyDictionary<DisplayNameRequest, string>)null);

        var names = await McpDisplayNames.Resolve(source, [request]);

        names.Name(request).Should().Be("ACME INC");
    }

    [Fact]
    public async Task Resolve_BlankVerifiedName_KeepsTheFiledName()
    {
        var request = new DisplayNameRequest.Company(Guid.NewGuid(), "ACME INC");
        var source = Substitute.For<IDisplayNameSource>();
        source
            .Resolve(
                Arg.Any<IReadOnlyCollection<DisplayNameRequest>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new Dictionary<DisplayNameRequest, string> { [request] = "  " });

        var names = await McpDisplayNames.Resolve(source, [request]);

        names.Name(request).Should().Be("ACME INC");
    }

    [Theory]
    [InlineData("1234567", "0001234567")]
    [InlineData("0001234567", "0001234567")]
    [InlineData("0000000000", null)]
    [InlineData("12A4567", null)]
    [InlineData("12345678901", null)]
    [InlineData(null, null)]
    public void PaddedOwnerCik_ValidatesAndPadsToTenDigits(string cik, string expected)
    {
        McpDisplayNames.PaddedOwnerCik(cik).Should().Be(expected);
    }

    [Fact]
    public async Task Resolve_InvalidInsiderCik_DoesNotAskTheSource()
    {
        var source = Substitute.For<IDisplayNameSource>();
        var invalid = new DisplayNameRequest.InsiderOwner("1234567", "ARDEN, DR A");

        var names = await McpDisplayNames.Resolve(source, [invalid]);

        names.Name(invalid).Should().Be("ARDEN, DR A");
        await source
            .DidNotReceive()
            .Resolve(
                Arg.Any<IReadOnlyCollection<DisplayNameRequest>>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Resolve_PaddedInsiderCik_AsksTheSource()
    {
        var request = new DisplayNameRequest.InsiderOwner("0001234567", "ARDEN, DR A");
        var source = Substitute.For<IDisplayNameSource>();
        source
            .Resolve(
                Arg.Any<IReadOnlyCollection<DisplayNameRequest>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new Dictionary<DisplayNameRequest, string> { [request] = "Avery Arden" });

        var names = await McpDisplayNames.Resolve(source, [request]);

        names.Name(request).Should().Be("Avery Arden");
        await source
            .Received(1)
            .Resolve(
                Arg.Is<IReadOnlyCollection<DisplayNameRequest>>(items =>
                    items.Count == 1 && items.Contains(request)
                ),
                Arg.Any<CancellationToken>()
            );
    }
}
