using Equibles.Errors.BusinessLogic;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.HostedService.Services;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public class Form144FilingProcessorPrefixedSubmissionTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    [Theory]
    [InlineData("ns2")]
    [InlineData("own")]
    public async Task Process_PrefixedSubmission_StoresNoticeAndSkipsKnownAccession(string prefix)
    {
        var issuer = EquityIssuerSeed.Create(Ticker: "TST", Name: "Test Issuer", Cik: "9999999998");
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();

        var filing = new FilingData
        {
            AccessionNumber = "9999999998-26-000001",
            FilingDate = new DateOnly(2026, 8, 24),
            Cik = issuer.Cik,
            Form = "144",
        };
        var content = Submission
            .Replace("ns2:", $"{prefix}:")
            .Replace("xmlns:ns2=", $"xmlns:{prefix}=");
        var secClient = Substitute.For<ISecEdgarClient>();
        secClient.GetDocumentContent(filing).Returns(content);

        await using var runContext = Fixture.CreateDbContext();
        var scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(ISecEdgarClient), secClient),
            (typeof(Form144FilingRepository), new Form144FilingRepository(runContext)),
            (typeof(ErrorManager), ErrorManager)
        );
        var processor = new Form144FilingProcessor(
            scopeFactory,
            NullLogger<Form144FilingProcessor>(),
            new ErrorReporter(scopeFactory, NullLogger<ErrorReporter>())
        );

        (await processor.Process(filing, issuer)).Should().BeTrue();
        (await processor.FilterKnownAccessions([filing.AccessionNumber, "9999999998-26-000002"]))
            .Should()
            .BeEquivalentTo([filing.AccessionNumber]);
        (await processor.Process(filing, issuer)).Should().BeFalse();
        await secClient.Received(1).GetDocumentContent(Arg.Any<FilingData>());

        var stored = await DbContext
            .Set<Form144Filing>()
            .AsNoTracking()
            .Include(f => f.PriorSales)
            .SingleAsync();
        stored.EquityIssuerId.Should().Be(issuer.Id);
        stored.AccessionNumber.Should().Be(filing.AccessionNumber);
        stored.FilingDate.Should().Be(filing.FilingDate);
        stored.SellerName.Should().Be("Redacted Seller");
        stored.FilerCik.Should().Be("9999999999");
        stored.SecurityClassTitle.Should().Be("Common Stock");
        stored.SharesToBeSold.Should().Be(1250);
        stored.AggregateMarketValue.Should().Be(12345.67m);
        stored.ApproxSaleDate.Should().Be(new DateOnly(2026, 8, 25));
        stored.PriorSales.Should().ContainSingle().Which.AmountSold.Should().Be(500);
    }

    // Recorded namespace layout from accession 0001958244-26-000832, with sample field values substituted.
    private const string Submission = """
        <XML>
        <?xml version="1.0" encoding="UTF-8"?>
        <ns2:edgarSubmission xmlns:com="http://www.sec.gov/edgar/common" xmlns:ns2="http://www.sec.gov/edgar/ownership">
          <ns2:headerData>
            <ns2:submissionType>144</ns2:submissionType>
            <ns2:filerInfo>
              <ns2:filer><ns2:filerCredentials><ns2:cik>9999999999</ns2:cik></ns2:filerCredentials></ns2:filer>
            </ns2:filerInfo>
          </ns2:headerData>
          <ns2:formData>
            <ns2:issuerInfo>
              <ns2:nameOfPersonForWhoseAccountTheSecuritiesAreToBeSold>Redacted Seller</ns2:nameOfPersonForWhoseAccountTheSecuritiesAreToBeSold>
            </ns2:issuerInfo>
            <ns2:securitiesInformation>
              <ns2:securitiesClassTitle>Common Stock</ns2:securitiesClassTitle>
              <ns2:noOfUnitsSold>1250</ns2:noOfUnitsSold>
              <ns2:aggregateMarketValue>12345.67</ns2:aggregateMarketValue>
              <ns2:approxSaleDate>08/25/2026</ns2:approxSaleDate>
            </ns2:securitiesInformation>
            <ns2:securitiesSoldInPast3Months>
              <ns2:amountOfSecuritiesSold>500</ns2:amountOfSecuritiesSold>
            </ns2:securitiesSoldInPast3Months>
          </ns2:formData>
        </ns2:edgarSubmission>
        </XML>
        """;
}
