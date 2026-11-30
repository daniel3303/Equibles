using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Equibles.UnitTests.Sec;

public class AsFiledHtmlCaptureServiceImagesIncompleteTests
{
    private const string Cik = "1234567";
    private const string Accession = "0001234567-24-000001";

    private const string Envelope = """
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

    // EDGAR failing one image after its retries: the page keeps the others but is marked incomplete,
    // so it is stored pending and captured again.
    [Fact]
    public async Task Capture_AnImageDownloadFails_KeepsTheOthersAndMarksTheResultIncomplete()
    {
        var client = Client();
        client
            .GetDocumentFileBytes(Cik, Accession, "b.jpg", Arg.Any<CancellationToken>())
            .Returns<Task<byte[]>>(_ => throw new HttpRequestException("503 Service Unavailable"));

        var result = await Capture(client);

        result.ImagesIncomplete.Should().BeTrue();
        result.Images.Select(image => image.FileName).Should().Equal("a.jpg", "c.jpg");
    }

    // A 404 names an image EDGAR never published: retrying cannot fetch it, so the page is complete.
    [Fact]
    public async Task Capture_AnImageEdgarDoesNotServe_IsSkippedAndTheResultIsComplete()
    {
        var client = Client();
        client
            .GetDocumentFileBytes(Cik, Accession, "b.jpg", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<byte[]>([]));

        var result = await Capture(client);

        result.ImagesIncomplete.Should().BeFalse();
        result.Images.Select(image => image.FileName).Should().Equal("a.jpg", "c.jpg");
    }

    private static ISecEdgarClient Client()
    {
        var client = Substitute.For<ISecEdgarClient>();
        client
            .GetDocumentFileBytes(Cik, Accession, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<byte[]>([1, 2, 3]));
        return client;
    }

    private static Task<Equibles.Sec.HostedService.Models.AsFiledHtmlCaptureResult> Capture(
        ISecEdgarClient client
    ) =>
        new AsFiledHtmlCaptureService(
            Options.Create(new AsFiledHtmlCaptureOptions()),
            client,
            NullLogger<AsFiledHtmlCaptureService>.Instance
        ).Capture(
            Envelope,
            new FilingData
            {
                Cik = Cik,
                AccessionNumber = Accession,
                PrimaryDocument = "report.htm",
            }
        );
}
