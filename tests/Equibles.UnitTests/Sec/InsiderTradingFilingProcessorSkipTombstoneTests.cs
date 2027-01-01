using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.InsiderTrading.BusinessLogic;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Data;
using Equibles.Prices.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Pins which insider-processor skip outcomes tombstone the filing and which
/// never may. Deterministic content verdicts (legacy non-XML, malformed XML)
/// previously persisted nothing, so every
/// enumeration re-downloaded the multi-MB submission just to re-skip it — the
/// processor-path poison shape. Company-relative or transient outcomes
/// (issuer mismatch, empty content) must NEVER tombstone: the tombstone is
/// keyed by accession and consulted globally, so recording a mismatch would
/// suppress the real issuer's ingest of the same filing.
/// </summary>
public class InsiderTradingFilingProcessorSkipTombstoneTests
{
    private const string Accession = "0001185185-23-001302";
    private const string IssuerCik = "1236275";
    private const string OwnerCik = "0009999999";

    private sealed class SecTombstoneModuleConfiguration : IModuleConfiguration
    {
        public void ConfigureEntities(ModelBuilder builder)
        {
            builder.Entity<FailedFilingIngest>();
            builder.Entity<InsiderOwner>();
            builder.Entity<InsiderTransaction>();
            builder.Entity<InsiderFiling>();
        }
    }

    private static EquiblesFinancialDbContext CreateContext() =>
        new(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .EnableServiceProviderCaching(false)
                .Options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
                new MediaModuleConfiguration(),
                new SecTombstoneModuleConfiguration(),
            }
        );

    private static InsiderTradingFilingProcessor BuildProcessor(
        EquiblesFinancialDbContext ctx,
        string documentContent
    )
    {
        var secEdgar = Substitute.For<ISecEdgarClient>();
        secEdgar.GetDocumentContent(Arg.Any<FilingData>()).Returns(documentContent);

        var services = new ServiceCollection();
        services.AddSingleton(ctx);
        services.AddSingleton(secEdgar);
        services.AddSingleton(Substitute.For<IFileManager>());
        services.AddScoped<InsiderOwnerRepository>();
        services.AddScoped<InsiderTransactionRepository>();
        services.AddScoped<InsiderFilingRepository>();
        services.AddScoped<FailedFilingIngestRepository>();
        services.AddScoped<EquityDailyStockPriceRepository>();
        services.AddScoped<StockSplitRepository>();
        services.AddScoped<InsiderTransactionPriceValidator>();
        var scopeFactory = services
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();

        return new InsiderTradingFilingProcessor(
            scopeFactory,
            Substitute.For<ILogger<InsiderTradingFilingProcessor>>(),
            new Equibles.Errors.BusinessLogic.ErrorReporter(
                scopeFactory,
                Substitute.For<ILogger<Equibles.Errors.BusinessLogic.ErrorReporter>>()
            )
        );
    }

    private static EquityIssuer Issuer() =>
        Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "QXO",
            Cik: IssuerCik
        );

    private static FilingData Filing(string form = "4") =>
        new()
        {
            Cik = IssuerCik,
            AccessionNumber = Accession,
            FilingDate = new DateOnly(2023, 6, 1),
            ReportDate = new DateOnly(2023, 5, 30),
            Form = form,
        };

    private static string OwnershipXml(
        string issuerCik = IssuerCik,
        string documentType = "4",
        string dateOfOriginalSubmission = null,
        bool includeOwner = true,
        bool includeTransaction = false
    )
    {
        var original =
            dateOfOriginalSubmission == null
                ? ""
                : $"<dateOfOriginalSubmission>{dateOfOriginalSubmission}</dateOfOriginalSubmission>";
        var owner = includeOwner
            ? $"""
                <reportingOwner>
                    <reportingOwnerId>
                        <rptOwnerCik>{OwnerCik}</rptOwnerCik>
                        <rptOwnerName>Doe John</rptOwnerName>
                    </reportingOwnerId>
                </reportingOwner>
                """
            : "<reportingOwner></reportingOwner>";
        var transactionTable = includeTransaction
            ? """
                <nonDerivativeTable>
                    <nonDerivativeTransaction>
                        <securityTitle><value>Common Stock</value></securityTitle>
                        <transactionDate><value>2023-05-30</value></transactionDate>
                        <transactionCoding><transactionCode>P</transactionCode></transactionCoding>
                        <transactionAmounts>
                            <transactionShares><value>100</value></transactionShares>
                            <transactionPricePerShare><value>10</value></transactionPricePerShare>
                        </transactionAmounts>
                    </nonDerivativeTransaction>
                </nonDerivativeTable>
                """
            : string.Empty;
        return $"""
            <ownershipDocument>
                <schemaVersion>X0306</schemaVersion>
                <documentType>{documentType}</documentType>
                {original}
                <periodOfReport>2023-05-30</periodOfReport>
                <issuer>
                    <issuerCik>{issuerCik}</issuerCik>
                    <issuerName>QXO, Inc.</issuerName>
                    <issuerTradingSymbol>QXO</issuerTradingSymbol>
                </issuer>
                {owner}
                {transactionTable}
            </ownershipDocument>
            """;
    }

    [Fact]
    public async Task LegacyNonXmlFiling_IsTombstoned()
    {
        await using var ctx = CreateContext();
        var processor = BuildProcessor(ctx, "PEM plain-text paper filing, no XML here");

        var processed = await processor.Process(Filing(), Issuer());

        processed.Should().BeFalse();
        var tombstone = await ctx.Set<FailedFilingIngest>().SingleAsync();
        tombstone.AccessionNumber.Should().Be(Accession);
        tombstone.LastError.Should().Contain("legacy non-XML");
    }

    [Fact]
    public async Task MalformedOwnershipXml_IsTombstoned()
    {
        await using var ctx = CreateContext();
        var processor = BuildProcessor(ctx, "<ownershipDocument><unclosed></ownershipDocument");

        var processed = await processor.Process(Filing(), Issuer());

        processed.Should().BeFalse();
        var tombstone = await ctx.Set<FailedFilingIngest>().SingleAsync();
        tombstone.LastError.Should().Contain("malformed ownership XML");
    }

    [Fact]
    public async Task StaleAmendment_NewerAmendmentAlreadyIngested_KeepsItsXmlAndAMarker()
    {
        await using var ctx = CreateContext();
        EquityIssuer issuer = Issuer();
        var owner = new InsiderOwner { OwnerCik = OwnerCik, Name = "Doe John" };
        ctx.Set<InsiderOwner>().Add(owner);
        await ctx.SaveChangesAsync();
        // A NEWER amendment of the same original is already ingested.
        ctx.Set<InsiderTransaction>()
            .Add(
                new InsiderTransaction
                {
                    InsiderOwnerId = owner.Id,
                    EquityIssuerId = issuer.Id,
                    FilingDate = new DateOnly(2023, 7, 1),
                    TransactionDate = new DateOnly(2023, 5, 30),
                    TransactionCode = TransactionCode.Purchase,
                    Shares = 120,
                    AcquiredDisposed = AcquiredDisposed.Acquired,
                    OwnershipNature = OwnershipNature.Direct,
                    SecurityKind = InsiderSecurityKind.NonDerivative,
                    AccessionNumber = "0001185185-23-009999",
                    SecurityTitle = "Common Stock",
                    TransactionOrder = 1,
                    IsAmendment = true,
                    FilingForm = InsiderOwnershipForm.Form4,
                    OriginalFilingDate = new DateOnly(2023, 5, 25),
                    IsPriceValid = true,
                    Notes = [],
                    ParserVersion = InsiderTransaction.CurrentParserVersion,
                }
            );
        await ctx.SaveChangesAsync();

        var processor = BuildProcessor(
            ctx,
            OwnershipXml(
                documentType: "4/A",
                dateOfOriginalSubmission: "2023-05-25",
                includeTransaction: true
            )
        );

        var processed = await processor.Process(Filing(form: "4/A"), issuer);

        processed.Should().BeFalse("the newer amendment restates its one trade");
        (await ctx.Set<FailedFilingIngest>().CountAsync()).Should().Be(0);
        (await ctx.Set<InsiderFiling>().SingleAsync()).AccessionNumber.Should().Be(Accession);
        (await ctx.Set<InsiderTransaction>().SingleAsync(row => row.AccessionNumber == Accession))
            .TransactionCode.Should()
            .Be(TransactionCode.IngestMarker, "the filing stays known without a download");
    }

    [Fact]
    public async Task IssuerMismatch_IsNeverTombstoned()
    {
        await using var ctx = CreateContext();
        // The filing surfaced via a reporting-owner feed: its issuer is another
        // company. Tombstoning it would suppress the real issuer's ingest.
        var processor = BuildProcessor(ctx, OwnershipXml(issuerCik: "7777777"));

        var processed = await processor.Process(Filing(), Issuer());

        processed.Should().BeFalse();
        (await ctx.Set<FailedFilingIngest>().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task EmptyContent_IsNeverTombstoned()
    {
        await using var ctx = CreateContext();
        var processor = BuildProcessor(ctx, "");

        var processed = await processor.Process(Filing(), Issuer());

        processed.Should().BeFalse();
        (await ctx.Set<FailedFilingIngest>().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task SuccessfulIngest_ClearsExistingTombstone()
    {
        await using var ctx = CreateContext();
        // A previously-failing filing (e.g. tombstoned before a parser fix)
        // whose backoff elapsed: the retry succeeds and must delete the row so
        // the table stays meaningful as "currently failing".
        ctx.Set<FailedFilingIngest>()
            .Add(
                new FailedFilingIngest
                {
                    AccessionNumber = Accession,
                    Cik = IssuerCik,
                    FormType = "4",
                    FilingDate = new DateOnly(2023, 6, 1),
                    AttemptCount = 2,
                    LastAttemptAt = DateTime.UtcNow.AddDays(-3),
                    NextRetryAt = DateTime.UtcNow.AddDays(-1),
                    LastError = "malformed ownership XML",
                }
            );
        await ctx.SaveChangesAsync();

        // Valid ownership XML with no transaction tables → the non-section
        // marker path, which is a successful ingest (returns true).
        var processor = BuildProcessor(ctx, OwnershipXml());

        var processed = await processor.Process(Filing(), Issuer());

        processed.Should().BeTrue();
        (await ctx.Set<FailedFilingIngest>().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task MissingReportingOwnerIdentity_IsTombstoned()
    {
        await using var ctx = CreateContext();
        var processor = BuildProcessor(ctx, OwnershipXml(includeOwner: false));

        var processed = await processor.Process(Filing(), Issuer());

        processed.Should().BeFalse();
        var tombstone = await ctx.Set<FailedFilingIngest>().SingleAsync();
        tombstone.LastError.Should().Contain("reporting-owner identity");
    }
}
