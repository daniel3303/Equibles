using System.Xml;
using System.Xml.Linq;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.HostedService.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

public class EdgarXmlSubmissionParserTryParseSubmissionTests
{
    [Theory]
    [InlineData("<edgarSubmission/>", "")]
    [InlineData("<edgarSubmission xmlns=\"urn:example\"></edgarSubmission>", "urn:example")]
    [InlineData("<fund-data:edgarSubmission\nxmlns:fund-data=\"urn:example\"/>", "urn:example")]
    public async Task TryParseSubmission_ExactRoot_ReturnsRoot(string xml, string namespaceName)
    {
        var root = await Parse(xml, NullLogger.Instance, Substitute.For<IServiceScopeFactory>());

        root.Should().NotBeNull();
        root.Name.Should().Be(XName.Get("edgarSubmission", namespaceName));
    }

    [Theory]
    [InlineData("<SEC-DOCUMENT>legacy text</SEC-DOCUMENT>")]
    [InlineData("<edgarSubmissionBackup><formData>")]
    [InlineData("<own:edgarSubmissionBackup xmlns:own=\"urn:example\"/>")]
    [InlineData("<edgarSubmission:other xmlns:edgarSubmission=\"urn:example\"/>")]
    [InlineData("<wrapper xmlns:own=\"urn:example\"><own:edgarSubmission/></wrapper>")]
    [InlineData("<wrapper><!-- <edgarSubmission> --></wrapper>")]
    [InlineData("<EdgarSubmission/>")]
    public async Task TryParseSubmission_ContentWithoutEdgarRoot_SkipsWithoutReporting(string xml)
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();

        var root = await Parse(xml, NullLogger.Instance, scopeFactory);

        root.Should().BeNull();
        scopeFactory.DidNotReceive().CreateScope();
    }

    [Theory]
    [InlineData("<edgarSubmission><formData></edgarSubmission>")]
    [InlineData(
        "<own:edgarSubmission xmlns:own=\"urn:example\"><own:formData></own:edgarSubmission>"
    )]
    [InlineData("<edgarSubmission")]
    public async Task TryParseSubmission_MalformedXmlWithEdgarRoot_LogsAndReports(string xml)
    {
        var logger = Substitute.For<ILogger>();
        var scopeFactory = Substitute.For<IServiceScopeFactory>();

        var root = await Parse(xml, logger, scopeFactory);

        root.Should().BeNull();
        logger
            .ReceivedCalls()
            .Should()
            .ContainSingle(call => call.GetArguments()[0].Equals(LogLevel.Warning))
            .Which.GetArguments()
            .Should()
            .Contain(argument => argument is XmlException);
        scopeFactory.Received().CreateScope();
    }

    private static Task<XElement> Parse(
        string xml,
        ILogger logger,
        IServiceScopeFactory scopeFactory
    )
    {
        var filing = new FilingData
        {
            Cik = "0000320193",
            AccessionNumber = "0000320193-24-000001",
        };
        return EdgarXmlSubmissionParser.TryParseSubmission(
            $"<XML>{xml}</XML>",
            filing,
            "AAPL",
            "Form 144",
            "Form144.ParseXml",
            logger,
            new ErrorReporter(scopeFactory, NullLogger<ErrorReporter>.Instance)
        );
    }
}
