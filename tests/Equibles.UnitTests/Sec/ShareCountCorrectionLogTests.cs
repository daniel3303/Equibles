using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.TestSupport;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

public class ShareCountCorrectionLogTests
{
    private const long Cover = 31_012_335;
    private const long Corrected = 25_955_564;

    [Theory]
    [InlineData(Cover, Corrected, 1)]
    [InlineData(Corrected, Corrected, 0)] // the count was stored before
    [InlineData(Cover, 25_900_000, 0)] // another source's count was stored instead
    public async Task LogNewCorrection_LeavesALineOnlyForACorrectedCountThatWasStoredNow(
        long sharesBefore,
        long sharesAfter,
        int lines
    )
    {
        var provider = Substitute.For<ISharesOutstandingProvider>();
        provider
            .GetNewlyCorrectedShares(
                Arg.Any<EquityIssuer>(),
                Arg.Any<long>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new CurrentSharesOutstanding(
                    Corrected,
                    new DateOnly(2026, 11, 25),
                    new DateOnly(2026, 11, 30),
                    SharesOutstandingSourceKind.PeriodicCover
                )
                {
                    Correction = new(
                        ShareCountCorrectionReason.OwnShares,
                        CoverShares: Cover,
                        MovedShares: Cover - Corrected,
                        Shares: Corrected
                    ),
                }
            );
        var logger = Substitute.For<ILogger>();

        await provider.LogNewCorrection(
            logger,
            EquityIssuerSeed.Create(Ticker: "ESE"),
            sharesBefore,
            sharesAfter
        );

        logger
            .ReceivedCalls()
            .Count(call => call.GetArguments() is [LogLevel.Warning, ..])
            .Should()
            .Be(lines);
    }
}
