using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Equibles.UnitTests.Sec;

public class AsFiledHtmlCaptureServiceHostStopTests
{
    // A deploy stopped the host after the first image: the capture must fail, not return a page
    // missing the rest, which the caller would store as current.
    [Fact]
    public async Task Capture_HostStopsDuringImageDownloads_ThrowsInsteadOfSkippingTheRest()
    {
        using var stopping = new CancellationTokenSource();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(stopping.Token);
        var client = Substitute.For<ISecEdgarClient>();
        client
            .GetDocumentFileBytes(
                "1234567",
                "0001234567-24-000001",
                "a.jpg",
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
            {
                stopping.Cancel();
                return Task.FromResult<byte[]>([1, 2, 3]);
            });
        client
            .GetDocumentFileBytes(
                "1234567",
                "0001234567-24-000001",
                Arg.Is<string>(name => name != "a.jpg"),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ => Task.FromCanceled<byte[]>(stopping.Token));
        var service = new AsFiledHtmlCaptureService(
            Options.Create(new AsFiledHtmlCaptureOptions()),
            client,
            NullLogger<AsFiledHtmlCaptureService>.Instance,
            lifetime
        );
        var envelope = """
            <SEC-DOCUMENT>
            <DOCUMENT>
            <TYPE>10-K
            <SEQUENCE>1
            <FILENAME>report.htm
            <TEXT>
            <html><body><img src="a.jpg"><img src="b.jpg"><img src="c.jpg"></body></html>
            </TEXT>
            </DOCUMENT>
            </SEC-DOCUMENT>
            """;

        var act = async () =>
            await service.Capture(
                envelope,
                new FilingData
                {
                    Cik = "1234567",
                    AccessionNumber = "0001234567-24-000001",
                    PrimaryDocument = "report.htm",
                }
            );

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
